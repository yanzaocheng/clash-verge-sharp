using ClashVerge.Core.Native;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace ClashVerge.Core.Services;

/// <summary>当前系统代理状态。</summary>
public readonly record struct SystemProxyState(bool Enabled, string Server, string Bypass);

/// <summary>
/// Windows 系统代理开关。写 HKCU 的 Internet Settings 后必须广播通知，
/// 否则已运行的进程不会感知变更。对应上游 core/sysopt.rs + sysproxy-rs。
///
/// 注意：只影响遵循 WinINet 代理设置的程序（浏览器、多数桌面软件）。
/// 不遵循的程序需要 TUN 模式接管，那部分需要管理员权限的服务，MVP 未实现。
/// </summary>
public sealed class SystemProxyService(ILogger<SystemProxyService> logger)
{
    private const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string ProxyEnableKey = "ProxyEnable";
    private const string ProxyServerKey = "ProxyServer";
    private const string ProxyOverrideKey = "ProxyOverride";

    /// <summary>读取当前系统代理设置。</summary>
    public SystemProxyState Get()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegPath);
        if (key is null)
        {
            return new SystemProxyState(false, string.Empty, string.Empty);
        }

        var enabled = key.GetValue(ProxyEnableKey) is int v && v != 0;
        var server = key.GetValue(ProxyServerKey) as string ?? string.Empty;
        var bypass = key.GetValue(ProxyOverrideKey) as string ?? string.Empty;
        return new SystemProxyState(enabled, server, bypass);
    }

    /// <summary>开启系统代理，指向本机的混合端口。</summary>
    public void Enable(int port, string bypass)
    {
        var server = $"127.0.0.1:{port}";
        Apply(enabled: true, server, bypass);
        logger.LogInformation("系统代理已开启 -> {Server}", server);
    }

    /// <summary>关闭系统代理。保留 ProxyServer 的值，方便用户下次手动开启。</summary>
    public void Disable()
    {
        var current = Get();
        Apply(enabled: false, current.Server, current.Bypass);
        logger.LogInformation("系统代理已关闭");
    }

    private void Apply(bool enabled, string server, string bypass)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegPath, writable: true)
            ?? throw new InvalidOperationException($"无法打开注册表项 HKCU\\{RegPath}");

        key.SetValue(ProxyEnableKey, enabled ? 1 : 0, RegistryValueKind.DWord);
        if (!string.IsNullOrEmpty(server))
        {
            key.SetValue(ProxyServerKey, server, RegistryValueKind.String);
        }

        if (!string.IsNullOrEmpty(bypass))
        {
            key.SetValue(ProxyOverrideKey, bypass, RegistryValueKind.String);
        }

        WinInet.NotifyProxyChanged();
    }
}
