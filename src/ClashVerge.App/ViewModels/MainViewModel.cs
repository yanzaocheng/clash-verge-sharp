using System.Collections.ObjectModel;
using System.Net.Http;
using System.Windows;
using ClashVerge.Core.Models;
using ClashVerge.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace ClashVerge.App.ViewModels;

/// <summary>
/// 主视图模型。持有各页面的子 VM，并负责内核启停、系统代理开关、
/// 实时流量与日志订阅。对应上游 core/handle.rs + feat/ 的编排职责。
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>日志页最多保留的条数，防止长时间运行吃内存。</summary>
    private const int MaxLogEntries = 500;

    private readonly ILogger<MainViewModel> _logger;
    private readonly CoreManager _core;
    private readonly MihomoApiClient _api;
    private readonly ConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly SystemProxyService _systemProxy;
    private readonly ServiceClient _serviceClient;
    private readonly ServiceInstaller _serviceInstaller;

    private CancellationTokenSource? _streamCts;
    private bool _disposed;

    /// <summary>
    /// 当前活跃的日志流代次。内核的 stdout 与 /logs 是同一份内容，两边都收会重复
    /// 两遍，所以 WebSocket 一通就抑制 stdout。
    ///
    /// 这里用代次而不是布尔标志：重启内核时新旧两个 pump 会短暂共存，旧 pump 的
    /// finally 若晚于新 pump 的首帧执行，用布尔标志就会把刚置位的状态又抹掉，
    /// 导致日志重新变成两份。比对代次可以让过期的 pump 不影响当前状态。
    /// </summary>
    private int _logStreamGeneration;

    private int _activeLogStreamGeneration = -1;

    /// <summary>WebSocket 日志流是否正在推送。</summary>
    private bool LogStreamActive => _activeLogStreamGeneration == _logStreamGeneration;

    public MainViewModel(
        ILogger<MainViewModel> logger,
        CoreManager core,
        MihomoApiClient api,
        ConfigStore store,
        ProfileManager profiles,
        SystemProxyService systemProxy,
        ServiceClient serviceClient,
        ServiceInstaller serviceInstaller,
        ProxyPageViewModel proxyPage,
        ProfilePageViewModel profilePage,
        SettingsPageViewModel settingsPage)
    {
        _logger = logger;
        _core = core;
        _api = api;
        _store = store;
        _profiles = profiles;
        _systemProxy = systemProxy;
        _serviceClient = serviceClient;
        _serviceInstaller = serviceInstaller;

        ProxyPage = proxyPage;
        ProfilePage = profilePage;
        SettingsPage = settingsPage;

        _core.StateChanged += HandleCoreStateChanged;
        _core.OutputReceived += OnCoreOutput;
        _core.AutoRestarting += OnAutoRestarting;
        ProfilePage.ProfileActivated += OnProfileActivatedAsync;
        SettingsPage.SettingsApplied += OnSettingsAppliedAsync;
    }

    public ProxyPageViewModel ProxyPage { get; }
    public ProfilePageViewModel ProfilePage { get; }
    public SettingsPageViewModel SettingsPage { get; }

    /// <summary>
    /// 完整日志缓冲区。UI 不直接绑它 —— 绑的是过滤后的
    /// <see cref="FilteredLogs"/>，这样清空关键词就能立刻拿回全部内容。
    /// </summary>
    private readonly List<string> _allLogs = [];

    /// <summary>供界面展示的日志，已按 <see cref="LogFilter"/> 过滤。</summary>
    public ObservableCollection<string> FilteredLogs { get; } = [];

    /// <summary>
    /// 日志过滤关键词。空格分隔多个词，要求全部命中（AND），不区分大小写。
    /// 例如「google HK-2」只显示同时含这两个词的行。
    /// </summary>
    [ObservableProperty]
    private string _logFilter = string.Empty;

    /// <summary>过滤状态提示，如「显示 12 / 500 条」。</summary>
    [ObservableProperty]
    private string _logFilterSummary = string.Empty;

    /// <summary>拆好的关键词，避免每来一条日志都重新分词。</summary>
    private string[] _filterTerms = [];

    partial void OnLogFilterChanged(string value)
    {
        _filterTerms = value.Split(' ', StringSplitOptions.RemoveEmptyEntries
            | StringSplitOptions.TrimEntries);

        RebuildFilteredLogs();
    }

    /// <summary>关键词变化时全量重建。日志上限 500 条，这个开销可以忽略。</summary>
    private void RebuildFilteredLogs()
    {
        FilteredLogs.Clear();
        foreach (var line in _allLogs)
        {
            if (MatchesFilter(line))
            {
                FilteredLogs.Add(line);
            }
        }

        UpdateFilterSummary();
    }

    /// <summary>所有关键词都出现才算命中。没有关键词时一律通过。</summary>
    private bool MatchesFilter(string line)
    {
        foreach (var term in _filterTerms)
        {
            if (!line.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void UpdateFilterSummary() =>
        LogFilterSummary = _filterTerms.Length == 0
            ? $"{_allLogs.Count} 条"
            : $"显示 {FilteredLogs.Count} / {_allLogs.Count} 条";

    // ── 状态 ──────────────────────────────────────────

    [ObservableProperty]
    private CoreState _coreState = CoreState.Stopped;

    [ObservableProperty]
    private string _coreStateText = "已停止";

    [ObservableProperty]
    private bool _systemProxyEnabled;

    /// <summary>TUN 是否已启用。开着时全部流量走虚拟网卡，不需要再开系统代理。</summary>
    [ObservableProperty]
    private bool _tunEnabled;

    /// <summary>TUN 正在切换中，此时禁用开关避免重复点击。</summary>
    [ObservableProperty]
    private bool _tunBusy;

    [ObservableProperty]
    private string _mode = ClashMode.Rule;

    [ObservableProperty]
    private string _uploadSpeed = "0 B/s";

    [ObservableProperty]
    private string _downloadSpeed = "0 B/s";

    [ObservableProperty]
    private string _memoryUsage = "—";

    [ObservableProperty]
    private string _coreVersion = string.Empty;

    /// <summary>运行方式标签。TUN 模式下会显示出来，让用户一眼看到流量是怎么走的。</summary>
    [ObservableProperty]
    private string _runningModeText = string.Empty;

    /// <summary>供托盘提示与状态栏展示的一句话摘要。</summary>
    public string TrayTooltip =>
        $"Clash Verge Sharp — {CoreStateText}" +
        (string.IsNullOrEmpty(RunningModeText) ? string.Empty : $" · {RunningModeText}") +
        (SystemProxyEnabled ? " · 系统代理已开" : string.Empty);

    // ── 启动 ──────────────────────────────────────────

    /// <summary>应用启动时的初始化：载入配置、拉起内核、恢复系统代理状态。</summary>
    public async Task InitializeAsync()
    {
        ProfilePage.Reload();
        SettingsPage.Reload();
        await SettingsPage.RefreshServiceStatusAsync();

        var verge = _store.LoadVerge();
        Mode = verge.Mode;
        TunEnabled = verge.EnableTun;

        if (!_core.IsCoreInstalled(verge))
        {
            CoreStateText = "内核缺失";
            AppendLog($"[应用] 未找到内核: {_core.GetCorePath(verge)}");
            AppendLog("[应用] 请把 verge-mihomo.exe 放到 sidecar 目录后重启，见 README");
            return;
        }

        // 上次会话若以 TUN 模式退出（尤其是崩溃或被强杀），内核是特权服务的子进程，
        // 不会随应用一起结束。不先清掉它，这次启动会撞端口，或者更隐蔽地
        // 连上那个旧内核 —— 界面一切正常，实际跑的是上次的配置。
        await _core.ReconcileOrphanedCoreAsync();

        AppendLog("[应用] 正在启动内核…");
        var started = await _core.StartAsync(_profiles.GetCurrentPath(), verge);
        if (!started)
        {
            AppendLog("[应用] 内核启动失败，请检查日志");
            return;
        }

        // 恢复上次的系统代理状态。
        if (verge.EnableSystemProxy)
        {
            _systemProxy.Enable(verge.MixedPort, verge.SystemProxyBypass);
            SystemProxyEnabled = true;
        }
        else
        {
            SystemProxyEnabled = _systemProxy.Get().Enabled;
        }

        if (await _api.GetVersionAsync() is { } version)
        {
            CoreVersion = version.Version;
        }

        StartStreams();
        await ProxyPage.RefreshAsync();

        // 规则的目标下拉要等内核起来才能拿到组和节点列表。
        ProfilePage.CustomRules.Reload();
        await ProfilePage.CustomRules.RefreshTargetsAsync();
    }

    // ── 命令 ──────────────────────────────────────────

    /// <summary>系统代理开关。</summary>
    [RelayCommand]
    private void ToggleSystemProxy()
    {
        var verge = _store.LoadVerge();
        try
        {
            if (SystemProxyEnabled)
            {
                _systemProxy.Disable();
                SystemProxyEnabled = false;
            }
            else
            {
                _systemProxy.Enable(verge.MixedPort, verge.SystemProxyBypass);
                SystemProxyEnabled = true;
            }

            verge.EnableSystemProxy = SystemProxyEnabled;
            _store.SaveVerge(verge);
            AppendLog($"[应用] 系统代理已{(SystemProxyEnabled ? "开启" : "关闭")}");
        }
        catch (InvalidOperationException ex)
        {
            AppendLog($"[应用] 系统代理设置失败: {ex.Message}");
        }
    }

    /// <summary>切换 rule/global/direct。</summary>
    [RelayCommand]
    private async Task SetModeAsync(string? mode)
    {
        if (string.IsNullOrEmpty(mode) || mode == Mode)
        {
            return;
        }

        try
        {
            await _api.PatchConfigsAsync(new ClashRuntimeConfig { Mode = mode });
            Mode = mode;

            var verge = _store.LoadVerge();
            verge.Mode = mode;
            _store.SaveVerge(verge);

            await ProxyPage.RefreshAsync();
            AppendLog($"[应用] 已切换到 {mode} 模式");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            AppendLog($"[应用] 切换模式失败: {ex.Message}");
        }
    }

    /// <summary>
    /// TUN 一键开关。服务没装就顺手装（弹一次 UAC），装好后直接生效，
    /// 用户不需要知道"特权服务"这回事。
    /// </summary>
    [RelayCommand]
    private async Task ToggleTunAsync()
    {
        if (TunBusy)
        {
            return;
        }

        TunBusy = true;
        try
        {
            var verge = _store.LoadVerge();

            if (TunEnabled)
            {
                // 关闭：切回 sidecar 模式，恢复系统代理接管。
                verge.EnableTun = false;
                _store.SaveVerge(verge);
                AppendLog("[应用] 正在关闭 TUN…");

                if (await _core.StartAsync(_profiles.GetCurrentPath(), verge))
                {
                    TunEnabled = false;
                    StartStreams();
                    await ProxyPage.RefreshAsync();
                    AppendLog("[应用] TUN 已关闭");
                }

                return;
            }

            // 开启：先确保服务可用，不可用就自动装。
            var status = await _serviceClient.GetStatusAsync();
            if (status.Availability != ServiceAvailability.Ready)
            {
                AppendLog("[应用] TUN 需要特权服务，正在安装（请在 UAC 弹窗中允许）…");
                var result = await _serviceInstaller.InstallAsync(
                    VergeConfigCoreName.From(verge.ClashCore));

                if (!result.Ok)
                {
                    AppendLog($"[应用] {result.Message}");
                    return;
                }

                // sc start 返回后服务还在初始化，等它把管道建起来。
                await Task.Delay(1500);
                status = await _serviceClient.GetStatusAsync();
                if (status.Availability != ServiceAvailability.Ready)
                {
                    AppendLog($"[应用] 服务已安装但未就绪: {status.Message}");
                    return;
                }
            }

            verge.EnableTun = true;
            _store.SaveVerge(verge);
            AppendLog("[应用] 正在启用 TUN…");

            if (await _core.StartAsync(_profiles.GetCurrentPath(), verge))
            {
                TunEnabled = true;
                StartStreams();
                await ProxyPage.RefreshAsync();
                AppendLog("[应用] TUN 已启用，全部流量已被接管");
            }
            else
            {
                // 起不来就回滚，否则下次启动还是会走失败的 TUN 路径。
                verge.EnableTun = false;
                _store.SaveVerge(verge);
                AppendLog("[应用] TUN 启用失败，已回退到系统代理模式");

                if (await _core.StartAsync(_profiles.GetCurrentPath(), verge))
                {
                    // 内核换了进程，旧的 WebSocket 流已经断了，必须重订阅，
                    // 否则回退之后流量、日志、内存全部停止更新。
                    TunEnabled = false;
                    StartStreams();
                    await ProxyPage.RefreshAsync();
                }
            }
        }
        finally
        {
            TunBusy = false;
            SettingsPage.Reload();
        }
    }

    /// <summary>重启内核。配置改乱了或内核卡死时的兜底手段。</summary>
    [RelayCommand]
    private async Task RestartCoreAsync()
    {
        AppendLog("[应用] 正在重启内核…");
        StopStreams();

        var verge = _store.LoadVerge();
        if (await _core.StartAsync(_profiles.GetCurrentPath(), verge))
        {
            StartStreams();
            await ProxyPage.RefreshAsync();
            AppendLog("[应用] 内核已重启");
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _allLogs.Clear();
        FilteredLogs.Clear();
        UpdateFilterSummary();
    }

    /// <summary>清除过滤关键词，恢复显示全部日志。</summary>
    [RelayCommand]
    private void ClearLogFilter() => LogFilter = string.Empty;

    // ── 流订阅 ────────────────────────────────────────

    private void StartStreams()
    {
        StopStreams();
        _streamCts = new CancellationTokenSource();
        var ct = _streamCts.Token;
        var generation = ++_logStreamGeneration;

        _ = PumpTrafficAsync(ct);
        _ = PumpMemoryAsync(ct);
        _ = PumpLogsAsync(generation, ct);
    }

    private void StopStreams()
    {
        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _streamCts = null;
    }

    private async Task PumpTrafficAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _api.StreamTrafficAsync(ct))
            {
                var up = FormatSpeed(frame.Up);
                var down = FormatSpeed(frame.Down);
                Post(() =>
                {
                    UploadSpeed = up;
                    DownloadSpeed = down;
                });
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    private async Task PumpMemoryAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _api.StreamMemoryAsync(ct))
            {
                var text = ProfileItemViewModel.FormatBytes(frame.InUse);
                Post(() => MemoryUsage = text);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PumpLogsAsync(int generation, CancellationToken ct)
    {
        try
        {
            var level = _store.LoadVerge().LogLevel;
            await foreach (var frame in _api.StreamLogsAsync(level, ct))
            {
                // 收到第一帧即说明 API 日志通了，此后 stdout 的重复内容不再入列。
                _activeLogStreamGeneration = generation;

                var line = $"[{frame.Timestamp:HH:mm:ss}] [{frame.Type}] {frame.Payload}";
                Post(() => AppendLog(line));
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // 只有当前代次的 pump 结束才放 stdout 回来；已被取代的旧 pump
            // 退出时不该影响新流的状态。
            if (_activeLogStreamGeneration == generation)
            {
                _activeLogStreamGeneration = -1;
            }
        }
    }

    // ── 事件回调 ──────────────────────────────────────

    private void HandleCoreStateChanged(CoreState state) => Post(() =>
    {
        CoreState = state;
        CoreStateText = state switch
        {
            CoreState.Running => "运行中",
            CoreState.Starting => "启动中",
            CoreState.Failed => "启动失败",
            _ => "已停止",
        };

        RunningModeText = state == CoreState.Running
            ? _core.Mode switch
            {
                RunningMode.Service => "TUN 模式",
                RunningMode.Sidecar => "系统代理模式",
                _ => string.Empty,
            }
            : string.Empty;

        OnPropertyChanged(nameof(TrayTooltip));
    });

    /// <summary>
    /// 自动重连进度。attempt 为正数表示第几次尝试，0 表示已恢复，-1 表示放弃。
    /// </summary>
    private void OnAutoRestarting(int attempt, int max) => Post(() =>
    {
        switch (attempt)
        {
            case > 0:
                CoreStateText = $"重连中 {attempt}/{max}";
                AppendLog($"[应用] 内核异常退出，正在第 {attempt}/{max} 次自动重连…");
                break;

            case 0:
                AppendLog("[应用] 内核已自动恢复");

                // 内核换了进程，旧的 WebSocket 流已断开，必须重订阅，
                // 否则恢复之后流量和日志都不再更新。
                StartStreams();

                // 刷新代理页是异步的，这里不能把 Post 的委托改成 async void ——
                // 那样抛出的异常会直接终止进程。用独立任务并吞掉预期内的失败。
                _ = RefreshProxyAfterRecoveryAsync();
                break;

            default:
                CoreStateText = "自动重连失败";
                AppendLog($"[应用] 连续 {max} 次重连失败，已停止尝试。请检查订阅和端口占用，再手动点「重启内核」。");
                break;
        }

        OnPropertyChanged(nameof(TrayTooltip));
    });

    private async Task RefreshProxyAfterRecoveryAsync()
    {
        try
        {
            await ProxyPage.RefreshAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("恢复后刷新代理列表失败: {Message}", ex.Message);
        }
    }

    private void OnCoreOutput(string line)
    {
        if (LogStreamActive)
        {
            return;
        }

        Post(() => AppendLog($"[内核] {line}"));
    }

    private async Task OnProfileActivatedAsync()
    {
        await ProxyPage.RefreshAsync();
    }

    private async Task OnSettingsAppliedAsync()
    {
        var verge = _store.LoadVerge();
        _api.Configure("127.0.0.1", verge.ControllerPort, verge.ControllerSecret);
        StartStreams();
        await ProxyPage.RefreshAsync();
    }

    partial void OnSystemProxyEnabledChanged(bool value) => OnPropertyChanged(nameof(TrayTooltip));

    partial void OnRunningModeTextChanged(string value) => OnPropertyChanged(nameof(TrayTooltip));

    partial void OnCoreStateTextChanged(string value) => OnPropertyChanged(nameof(TrayTooltip));

    // ── 工具 ──────────────────────────────────────────

    private void AppendLog(string line)
    {
        _allLogs.Add(line);

        // 新增只做一次匹配，不重建整个视图 —— 日志刷得很快，
        // 每条都全量过滤会让界面卡住。
        if (MatchesFilter(line))
        {
            FilteredLogs.Add(line);
        }

        while (_allLogs.Count > MaxLogEntries)
        {
            var removed = _allLogs[0];
            _allLogs.RemoveAt(0);

            // 缓冲区淘汰的行，如果正显示在视图里也要一起移除，
            // 否则过滤视图会无限增长，内存和滚动条都会失控。
            if (FilteredLogs.Count > 0 && FilteredLogs[0] == removed)
            {
                FilteredLogs.RemoveAt(0);
            }
        }

        UpdateFilterSummary();
    }

    /// <summary>把回调切回 UI 线程。流是在后台线程上跑的。</summary>
    private static void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    private static string FormatSpeed(long bytesPerSecond) =>
        $"{ProfileItemViewModel.FormatBytes(bytesPerSecond)}/s";

    /// <summary>退出前的清理：按用户设置决定是否恢复系统代理。</summary>
    public async Task ShutdownAsync()
    {
        StopStreams();

        // 退出必须关掉系统代理，否则内核没了但系统仍指向已失效的端口，
        // 用户会直接断网 —— 这是上游 issue 里最常见的抱怨之一。
        if (SystemProxyEnabled)
        {
            try
            {
                _systemProxy.Disable();
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning("退出时关闭系统代理失败: {Message}", ex.Message);
            }
        }

        await _core.StopAsync();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _core.StateChanged -= HandleCoreStateChanged;
        _core.OutputReceived -= OnCoreOutput;
        _core.AutoRestarting -= OnAutoRestarting;
        StopStreams();
    }
}
