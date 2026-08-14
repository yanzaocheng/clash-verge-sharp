using ClashVerge.Core;
using ClashVerge.Core.Models;
using ClashVerge.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClashVerge.App.ViewModels;

/// <summary>设置页：端口、局域网、日志级别、系统代理绕过等。</summary>
public sealed partial class SettingsPageViewModel(
    ConfigStore store,
    CoreManager core,
    ProfileManager profiles,
    SystemProxyService systemProxy,
    ServiceClient serviceClient,
    ServiceInstaller serviceInstaller) : ObservableObject
{
    public string[] LogLevels { get; } = ["silent", "error", "warning", "info", "debug"];

    public string[] TunStacks { get; } = ["gvisor", "system", "mixed"];

    [ObservableProperty]
    private int _mixedPort = 7897;

    [ObservableProperty]
    private int _controllerPort = 9097;

    [ObservableProperty]
    private bool _allowLan;

    [ObservableProperty]
    private bool _enableIpv6;

    [ObservableProperty]
    private string _logLevel = "info";

    [ObservableProperty]
    private string _systemProxyBypass = string.Empty;

    [ObservableProperty]
    private string _latencyTestUrl = string.Empty;

    /// <summary>自动组健康检查间隔（秒），0 = 沿用订阅自带值。</summary>
    [ObservableProperty]
    private int _healthCheckInterval;

    // ── 内存 ──────────────────────────────────────────

    [ObservableProperty]
    private int _coreMemoryLimitMb;

    [ObservableProperty]
    private bool _coreGcAggressive;

    [ObservableProperty]
    private bool _geodataMemConservative;

    [ObservableProperty]
    private bool _disableProcessMatch;

    [ObservableProperty]
    private string _status = string.Empty;

    // ── TUN ───────────────────────────────────────────

    [ObservableProperty]
    private bool _enableTun;

    [ObservableProperty]
    private string _tunStack = "gvisor";

    [ObservableProperty]
    private string _tunDevice = "Mihomo";

    [ObservableProperty]
    private bool _tunStrictRoute;

    // ── 特权服务 ──────────────────────────────────────

    [ObservableProperty]
    private string _serviceStatusText = "检查中…";

    [ObservableProperty]
    private bool _serviceReady;

    [ObservableProperty]
    private bool _serviceBusy;

    /// <summary>
    /// 是否展开高级设置。默认收起 —— 日常使用只需要订阅和开关，
    /// 端口、内存、TUN 细节这些放出来只会增加心智负担。
    /// </summary>
    [ObservableProperty]
    private bool _showAdvanced;

    [RelayCommand]
    private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;

    /// <summary>高级区的展开/收起按钮文案。</summary>
    public string AdvancedToggleText => ShowAdvanced ? "收起高级设置" : "展开高级设置";

    partial void OnShowAdvancedChanged(bool value) => OnPropertyChanged(nameof(AdvancedToggleText));

    /// <summary>应用数据目录，方便用户直接打开排查问题。</summary>
    public string HomeDir => AppPaths.HomeDir;

    /// <summary>内核可执行文件路径，缺失时设置页会给出提示。</summary>
    public string CorePath => core.GetCorePath(store.LoadVerge());

    public bool IsCoreInstalled => core.IsCoreInstalled(store.LoadVerge());

    /// <summary>设置保存后触发，让主窗口同步状态。</summary>
    public event Func<Task>? SettingsApplied;

    public void Reload()
    {
        var verge = store.LoadVerge();
        MixedPort = verge.MixedPort;
        ControllerPort = verge.ControllerPort;
        AllowLan = verge.AllowLan;
        EnableIpv6 = verge.EnableIpv6;
        LogLevel = verge.LogLevel;
        SystemProxyBypass = verge.SystemProxyBypass;
        LatencyTestUrl = verge.LatencyTestUrl;
        HealthCheckInterval = verge.HealthCheckInterval;
        CoreMemoryLimitMb = verge.CoreMemoryLimitMb;
        CoreGcAggressive = verge.CoreGcAggressive;
        GeodataMemConservative = verge.GeodataMemConservative;
        DisableProcessMatch = verge.DisableProcessMatch;
        EnableTun = verge.EnableTun;
        TunStack = verge.TunStack;
        TunDevice = verge.TunDevice;
        TunStrictRoute = verge.TunStrictRoute;
        OnPropertyChanged(nameof(IsCoreInstalled));
        OnPropertyChanged(nameof(CorePath));
    }

    /// <summary>查询特权服务状态并更新展示文本。</summary>
    [RelayCommand]
    public async Task RefreshServiceStatusAsync()
    {
        var status = await serviceClient.GetStatusAsync();
        ServiceReady = status.Availability == ServiceAvailability.Ready;

        ServiceStatusText = status.Availability switch
        {
            ServiceAvailability.Ready =>
                $"已安装并运行 (v{status.ServiceVersion})" +
                (status.CoreRunning ? $"，内核 PID {status.CorePid}" : "，内核未运行"),
            ServiceAvailability.VersionMismatch => $"版本不匹配，需重装：{status.Message}",
            _ => "未安装",
        };
    }

    // 装服务这件事已经由顶栏的 TUN 勾选框一键完成（见 MainViewModel.ToggleTunAsync），
    // 这里不再提供第二个安装入口 —— 两条路径各自维护状态迟早会不一致。
    // 只保留卸载，那是排障和彻底清理时才需要的操作。

    [RelayCommand]
    private async Task UninstallServiceAsync()
    {
        ServiceBusy = true;
        Status = "正在卸载服务…";
        try
        {
            // 先把 TUN 关掉，否则卸载后内核起不来，用户会直接断网。
            if (EnableTun)
            {
                EnableTun = false;
                var verge = store.LoadVerge();
                verge.EnableTun = false;
                store.SaveVerge(verge);
                await core.StartAsync(profiles.GetCurrentPath(), verge);
            }

            var result = await serviceInstaller.UninstallAsync();
            Status = result.Message;

            await Task.Delay(500);
            await RefreshServiceStatusAsync();
        }
        finally
        {
            ServiceBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (MixedPort is < 1 or > 65535 || ControllerPort is < 1 or > 65535)
        {
            Status = "端口必须在 1–65535 之间";
            return;
        }

        if (MixedPort == ControllerPort)
        {
            Status = "代理端口和控制端口不能相同";
            return;
        }

        if (HealthCheckInterval is not 0 and (< 10 or > 3600))
        {
            Status = "健康检查间隔需在 10–3600 秒之间，0 表示沿用订阅设置";
            return;
        }

        var verge = store.LoadVerge();
        var portChanged = verge.MixedPort != MixedPort || verge.ControllerPort != ControllerPort;

        // GOMEMLIMIT / GOGC 是进程启动时通过环境变量注入的，热重载改不了，
        // 所以要在覆盖旧值之前先比出差异。
        var memoryChanged =
            verge.CoreMemoryLimitMb != CoreMemoryLimitMb
            || verge.CoreGcAggressive != CoreGcAggressive;

        verge.HealthCheckInterval = HealthCheckInterval;
        verge.CoreMemoryLimitMb = Math.Max(0, CoreMemoryLimitMb);
        verge.CoreGcAggressive = CoreGcAggressive;
        verge.GeodataMemConservative = GeodataMemConservative;
        verge.DisableProcessMatch = DisableProcessMatch;

        // 刻意不写 verge.EnableTun：TUN 的开关归顶栏那个勾选框管。
        // 设置页只调参数，两边都写会互相覆盖 —— 用户在顶栏开了 TUN，
        // 再来设置页点保存，就会被这里的陈旧值关掉。
        verge.TunStack = TunStack;
        verge.TunDevice = TunDevice;
        verge.TunStrictRoute = TunStrictRoute;

        verge.MixedPort = MixedPort;
        verge.ControllerPort = ControllerPort;
        verge.AllowLan = AllowLan;
        verge.EnableIpv6 = EnableIpv6;
        verge.LogLevel = LogLevel;
        verge.SystemProxyBypass = SystemProxyBypass;
        verge.LatencyTestUrl = LatencyTestUrl;
        store.SaveVerge(verge);

        // 端口和内存参数都只在进程启动时生效，热重载改不了，必须完整重启内核。
        if (portChanged || memoryChanged)
        {
            Status = portChanged ? "端口已变更，正在重启内核…" : "内存参数已变更，正在重启内核…";
            await core.StartAsync(profiles.GetCurrentPath(), verge);

            // 系统代理指向的端口也要跟着改。
            if (verge.EnableSystemProxy)
            {
                systemProxy.Enable(verge.MixedPort, verge.SystemProxyBypass);
            }
        }
        else
        {
            await core.ReloadAsync(profiles.GetCurrentPath(), verge);
        }

        if (SettingsApplied is not null)
        {
            await SettingsApplied.Invoke();
        }

        Status = "设置已保存";
    }

    [RelayCommand]
    private void OpenHomeDir()
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = AppPaths.HomeDir,
            UseShellExecute = true,
        });
    }

    [RelayCommand]
    private void ResetBypass()
    {
        SystemProxyBypass = VergeConfig.DefaultBypass;
        Status = "已恢复默认绕过列表，记得保存";
    }
}
