using System.Runtime.InteropServices;

namespace ClashVerge.Core.Native;

/// <summary>
/// WinINet P/Invoke。改完注册表必须调 InternetSetOption 通知系统，
/// 否则已在运行的进程（尤其是 Edge/Chrome）不会重新读取代理设置。
/// 对应上游依赖的 sysproxy-rs。
/// </summary>
internal static partial class WinInet
{
    /// <summary>通知：代理设置已变更。</summary>
    internal const int INTERNET_OPTION_SETTINGS_CHANGED = 39;

    /// <summary>通知：从注册表重新加载设置。</summary>
    internal const int INTERNET_OPTION_REFRESH = 37;

    [LibraryImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool InternetSetOptionW(
        IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    /// <summary>广播代理变更，让所有正在运行的进程重新读取设置。</summary>
    internal static void NotifyProxyChanged()
    {
        InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
        InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
    }
}
