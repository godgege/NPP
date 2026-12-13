using System.Runtime.InteropServices;

namespace NPP.Routing.Interop;

// Values are the ABI exported by the native Redirector project.
internal enum RedirectorOption
{
    FilterLoopback = 0, FilterLan = 1, IncludeChildren = 2, FilterIcmp = 3,
    FilterTcp = 4, FilterUdp = 5, FilterDns = 6, IcmpDelay = 7,
    ProcessIsolation = 8, ProxyDns = 9, DnsHost = 10, DnsPort = 11,
    ProxyHost = 12, ProxyPort = 13, Username = 14, Password = 15,
    ClearRules = 16, AddProcessRule = 17, AddBypassRule = 18
}

internal interface IRedirectorApi
{
    bool Set(RedirectorOption option, string value);
    bool Initialize();
    bool AppendRules(string[] patterns);
    bool RemoveRules(nuint[] indexes);
    bool SetPathRules(string[] paths, string[] owners, bool live);
    void Shutdown();
    TrafficSnapshot ReadTraffic();
    bool TryReadRuleDownloads(ulong[] values) => false;
}

internal sealed class RedirectorApi(string applicationDirectory) : IRedirectorApi
{
    private const string Library = "Redirector.bin";
    private bool _hasRuleDownloads = true;
    private WindowsRoutingPlatform.DriverLease? _driverLease;
    private Task _pendingCleanup = Task.CompletedTask;
    public bool Set(RedirectorOption option, string value) => Configure(option, value);
    public bool SetPathRules(string[] paths, string[] owners, bool live) =>
        paths.Length == owners.Length && SetNativePathRules(paths, owners, (nuint)paths.Length, live);
    public bool Initialize()
    {
        _pendingCleanup.GetAwaiter().GetResult();
        var lease = WindowsRoutingPlatform.OpenDriver(applicationDirectory);
        try
        {
            if (!InitializeNative(WindowsRoutingPlatform.DriverName)) return false;
            _driverLease = lease;
            return true;
        }
        finally
        {
            if (_driverLease is null)
            {
                lease.Dispose();
                _pendingCleanup = lease.Cleanup;
            }
        }
    }
    public bool AppendRules(string[] patterns)
    {
        try { return AppendNativeRules(patterns, (nuint)patterns.Length); }
        catch (EntryPointNotFoundException exception)
        {
            throw new NotSupportedException("当前分流组件不支持运行中添加应用。", exception);
        }
    }

    public bool RemoveRules(nuint[] indexes)
    {
        try { return RemoveNativeRules(indexes, (nuint)indexes.Length); }
        catch (EntryPointNotFoundException exception)
        {
            throw new NotSupportedException("当前分流组件不支持运行中移除应用。", exception);
        }
    }

    public void Shutdown()
    {
        if (_driverLease is not { } lease) return;
        ShutdownNative();
        _driverLease = null;
        lease.Dispose();
        _pendingCleanup = lease.Cleanup;
    }
    public TrafficSnapshot ReadTraffic() => new(GetUpload(), GetDownload());

    public bool TryReadRuleDownloads(ulong[] values)
    {
        if (!_hasRuleDownloads) return false;
        try { return GetRuleDownloads(values, (nuint)values.Length) == (nuint)values.Length; }
        catch (EntryPointNotFoundException)
        {
            _hasRuleDownloads = false;
            Serilog.Log.Warning("当前分流组件不支持按应用统计入站流量");
            return false;
        }
    }

    [DllImport(Library, EntryPoint = "aio_dial", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Configure(RedirectorOption option, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [DllImport(Library, EntryPoint = "aio_initSession", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeNative([MarshalAs(UnmanagedType.LPStr)] string driverName);
    [DllImport(Library, EntryPoint = "aio_appendRules", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendNativeRules(
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] patterns, nuint count);
    [DllImport(Library, EntryPoint = "aio_removeRules", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveNativeRules([In] nuint[] indexes, nuint count);
    [DllImport(Library, EntryPoint = "aio_setPathRules", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetNativePathRules(
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] paths,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] owners,
        nuint count, [MarshalAs(UnmanagedType.Bool)] bool live);
    [DllImport(Library, EntryPoint = "aio_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ShutdownNative();
    [DllImport(Library, EntryPoint = "aio_getUP", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong GetUpload();
    [DllImport(Library, EntryPoint = "aio_getDL", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong GetDownload();
    [DllImport(Library, EntryPoint = "aio_getRuleDownloads", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint GetRuleDownloads([Out] ulong[] values, nuint capacity);
}
