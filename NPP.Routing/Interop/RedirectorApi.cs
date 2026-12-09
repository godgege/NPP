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
    void Shutdown();
    TrafficSnapshot ReadTraffic();
    bool TryReadRuleDownloads(ulong[] values) => false;
}

internal sealed class RedirectorApi : IRedirectorApi
{
    private const string Library = "Redirector.bin";
    private bool _hasRuleDownloads = true;
    public bool Set(RedirectorOption option, string value) => Configure(option, value);
    public bool Initialize() => InitializeNative();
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

    public void Shutdown() => ShutdownNative();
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

    [DllImport(Library, EntryPoint = "aio_register", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterDriver([MarshalAs(UnmanagedType.LPWStr)] string name);
    [DllImport(Library, EntryPoint = "aio_unregister", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterDriver([MarshalAs(UnmanagedType.LPWStr)] string name);
    [DllImport(Library, EntryPoint = "aio_dial", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Configure(RedirectorOption option, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [DllImport(Library, EntryPoint = "aio_init", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeNative();
    [DllImport(Library, EntryPoint = "aio_appendRules", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendNativeRules(
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] patterns, nuint count);
    [DllImport(Library, EntryPoint = "aio_removeRules", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveNativeRules([In] nuint[] indexes, nuint count);
    [DllImport(Library, EntryPoint = "aio_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ShutdownNative();
    [DllImport(Library, EntryPoint = "aio_getUP", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong GetUpload();
    [DllImport(Library, EntryPoint = "aio_getDL", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong GetDownload();
    [DllImport(Library, EntryPoint = "aio_getRuleDownloads", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint GetRuleDownloads([Out] ulong[] values, nuint capacity);
}
