using System.ComponentModel;
using System.Runtime.InteropServices;
using NPP.Nodes.V2rayN;

namespace NPP.InteractionChecks;

internal static class NativeClientWindowChecks
{
    internal static void Run(Action<bool, string> check)
    {
        // Every HWND belongs to this test process; the owner stays hidden throughout.
        var owner = CreateWindowEx(0, "Static", "NPP hidden window test", 0, 0, 0, 900, 700, 0, 0, 0, 0);
        if (owner == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        nint child = 0;
        try
        {
            CheckBackgroundStartup(owner, check);

            using var embedded = new EmbeddedWindow();
            embedded.SetBounds(30, 70, 500, 300);
            embedded.Create(owner);
            child = CreateWindowEx(0, "Static", "NPP fixture client", 0, 0, 0, 500, 300, 0, 0, 0, 0);
            if (child == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            embedded.Attach(child);
            var host = GetParent(child);
            check(host != 0 && GetClientRect(host, out var initial) && initial.Right == 500 && initial.Bottom == 300,
                "native client bounds set before host creation are applied to its actual HWND");
            embedded.SetVisible(true);
            var overlay = CreateWindowEx(0, "Static", "NPP fixture XAML surface", 0x50000000,
                0, 0, 900, 700, owner, 0, 0, 0);
            if (overlay == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            SetWindowPos(overlay, 0, 0, 0, 0, 0, 0x0013);
            check(GetTopWindow(owner) == overlay, "the fixture can reproduce an opaque XAML sibling covering the client");
            embedded.SetBounds(30, 70, 500, 300);
            embedded.SetVisible(true);
            check(GetTopWindow(owner) == host,
                "showing an already-running client restores its layer above XAML even when bounds are unchanged");
            embedded.SetBounds(50, 110, 620, 280);
            check(GetClientRect(host, out var resized) && resized.Right == 620 && resized.Bottom == 280,
                "resizing a native client updates its clipped content viewport");
            embedded.SetVisible(false);
            check((GetWindowLongPtr(host, -16).ToInt64() & 0x10000000) == 0,
                "hiding the native client still lets XAML dialogs and other pages remain unobstructed");
        }
        finally
        {
            if (child != 0) DestroyWindow(child);
            DestroyWindow(owner);
        }
    }

    private static void CheckBackgroundStartup(nint owner, Action<bool, string> check)
    {
        // v2rayN can restore a title-bar-only window from a previous background start.
        var main = CreateWindowEx(0, "Static", "v2rayN - V8.0.1 - X64", 0, 0, 0, 600, 32, 0, 0, 0, 0);
        var dialog = CreateWindowEx(0, "Static", "NPP fixture dialog", 0, 0, 0, 500, 300, 0, 0, 0, 0);
        try
        {
            if (main == 0 || dialog == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            check(EmbeddedWindow.FindMainWindow(Environment.ProcessId) == main,
                "a title-bar-only v2rayN window is found ahead of unrelated full-size windows");

            if (!GetWindowRect(main, out var original))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            using var embedded = new EmbeddedWindow();
            embedded.Create(owner);
            embedded.Attach(main);
            check(GetWindowRect(main, out var beforeLayout) &&
                  beforeLayout.Right - beforeLayout.Left == original.Right - original.Left &&
                  beforeLayout.Bottom - beforeLayout.Top == original.Bottom - original.Top,
                "attaching before the node page is laid out preserves the client size");
            embedded.SetBounds(30, 70, 500, 300);
            check(GetClientRect(main, out var afterLayout) && afterLayout.Right == 500 && afterLayout.Bottom == 300,
                "the first node page layout restores a title-bar-only client to the viewport size");
        }
        finally
        {
            if (main != 0) DestroyWindow(main);
            if (dialog != 0) DestroyWindow(dialog);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int extendedStyle, string className, string title,
        long style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern nint GetParent(nint window);
    [DllImport("user32.dll")] private static extern nint GetTopWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
}
