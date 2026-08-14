using System.Diagnostics;
using ClashVerge.Core.Models;
using ClashVerge.Core.Native;
using Microsoft.Extensions.Logging;

namespace ClashVerge.Core.Services;

/// <summary>内核运行状态。</summary>
public enum CoreState
{
    Stopped,
    Starting,
    Running,
    Failed,
}

/// <summary>内核以什么方式在跑。</summary>
public enum RunningMode
{
    /// <summary>未运行。</summary>
    NotRunning,

    /// <summary>作为本进程的子进程运行，普通用户权限，无法开 TUN。</summary>
    Sidecar,

    /// <summary>由特权服务以 LocalSystem 拉起，可以开 TUN。</summary>
    Service,
}

/// <summary>
/// mihomo 内核进程生命周期管理。对应上游
/// src-tauri/src/core/manager/{lifecycle,state}.rs（合计约 1800 行，
/// 上游那部分还要处理服务模式与 sidecar 模式的切换，这里只做 sidecar）。
/// </summary>
public sealed class CoreManager : IDisposable
{
    private readonly ILogger<CoreManager> _logger;
    private readonly MihomoApiClient _api;
    private readonly ConfigGenerator _generator;
    private readonly ServiceClient _serviceClient;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>崩溃后最多自动重启几次。超过就停手，避免配置有问题时无限重启。</summary>
    private const int MaxRestartAttempts = 3;

    /// <summary>首次重试的等待时间，之后按 2 倍退避：3s → 6s → 12s。</summary>
    private static readonly TimeSpan RestartBaseDelay = TimeSpan.FromSeconds(3);

    /// <summary>看门狗探测间隔。服务模式下内核不是我们的子进程，收不到退出事件，只能主动探。</summary>
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(10);

    /// <summary>连续健康这么多次就认为已稳定，重置重启计数。</summary>
    private const int HealthyProbesToReset = 6;

    private Process? _process;
    private JobObject? _job;
    private bool _disposed;

    // ── 自动重连状态 ──────────────────────────────────

    /// <summary>上次启动用的参数，崩溃重启时要原样再来一遍。</summary>
    private string? _lastProfilePath;
    private VergeConfig? _lastVerge;

    private int _restartAttempts;
    private int _healthyProbes;
    private CancellationTokenSource? _watchdogCts;

    /// <summary>
    /// 抑制自动重连。用户主动停止、切换模式、退出应用时置位 ——
    /// 否则看门狗会把用户刚关掉的内核又拉起来。
    /// </summary>
    private volatile bool _autoRestartSuppressed;

    public CoreManager(
        ILogger<CoreManager> logger,
        MihomoApiClient api,
        ConfigGenerator generator,
        ServiceClient serviceClient)
    {
        _logger = logger;
        _api = api;
        _generator = generator;
        _serviceClient = serviceClient;
    }

    public CoreState State { get; private set; } = CoreState.Stopped;

    /// <summary>当前内核以哪种方式在跑。</summary>
    public RunningMode Mode { get; private set; } = RunningMode.NotRunning;

    /// <summary>状态变化通知，供 UI 更新指示灯。</summary>
    public event Action<CoreState>? StateChanged;

    /// <summary>内核 stdout/stderr 的输出，供日志页展示。</summary>
    public event Action<string>? OutputReceived;

    /// <summary>
    /// 内核崩溃后自动重连的进度通知。参数是 (第几次尝试, 总次数)，
    /// 次数为 0 表示重连成功、已恢复；为 -1 表示放弃。
    /// </summary>
    public event Action<int, int>? AutoRestarting;

    /// <summary>
    /// 内核意外退出后自动重启。返回是否真的发起了重启。
    ///
    /// 三种情况不重启：用户主动停的、重试次数用尽、配置参数丢失。
    /// 尤其是次数用尽必须停手 —— 配置写错时内核每次都会秒退，
    /// 无限重启只会刷屏并空转 CPU。
    /// </summary>
    private async Task TryAutoRestartAsync()
    {
        if (_autoRestartSuppressed || _disposed || _lastVerge is null)
        {
            return;
        }

        if (_restartAttempts >= MaxRestartAttempts)
        {
            _logger.LogError("内核已连续 {Count} 次启动失败，停止自动重连", _restartAttempts);
            AutoRestarting?.Invoke(-1, MaxRestartAttempts);
            SetState(CoreState.Failed);
            return;
        }

        var attempt = ++_restartAttempts;
        var delay = RestartBaseDelay * Math.Pow(2, attempt - 1);

        _logger.LogWarning(
            "内核异常退出，{Delay:0} 秒后第 {Attempt}/{Max} 次尝试重连",
            delay.TotalSeconds, attempt, MaxRestartAttempts);
        AutoRestarting?.Invoke(attempt, MaxRestartAttempts);

        try
        {
            await Task.Delay(delay).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // 等待期间用户可能已经手动处理了，再确认一次。
        if (_autoRestartSuppressed || _disposed || State == CoreState.Running)
        {
            return;
        }

        var ok = await StartAsync(_lastProfilePath, _lastVerge).ConfigureAwait(false);
        if (ok)
        {
            _logger.LogInformation("内核已自动恢复");
            AutoRestarting?.Invoke(0, MaxRestartAttempts);
        }
        else
        {
            // 这次没起来，交给下一轮（StartAsync 失败不会触发退出事件）。
            await TryAutoRestartAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 看门狗：定期探测内核 API。
    ///
    /// sidecar 模式有 Process.Exited 事件，但那只能发现「进程没了」；
    /// 内核卡死、端口被抢、配置热重载失败这些情况进程还在，只有探测能发现。
    /// 服务模式下内核是服务的子进程，我们**根本收不到退出事件**，只能靠探测。
    /// </summary>
    private async Task RunWatchdogAsync(CancellationToken ct)
    {
        var consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(WatchdogInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (State != CoreState.Running || _autoRestartSuppressed)
            {
                continue;
            }

            var alive = await _api.GetVersionAsync(ct).ConfigureAwait(false) is not null;

            if (alive)
            {
                consecutiveFailures = 0;

                // 稳定运行一段时间后重置重试计数，
                // 否则偶发崩溃会累积，几天后一次小故障就直接放弃重连。
                if (_restartAttempts > 0 && ++_healthyProbes >= HealthyProbesToReset)
                {
                    _logger.LogInformation("内核已稳定运行，重置自动重连计数");
                    _restartAttempts = 0;
                    _healthyProbes = 0;
                }

                continue;
            }

            _healthyProbes = 0;

            // 单次探测失败可能只是内核正忙，连续两次才判定为故障。
            if (++consecutiveFailures < 2)
            {
                continue;
            }

            consecutiveFailures = 0;
            _logger.LogWarning("看门狗探测失败，内核可能已失去响应");
            SetState(CoreState.Failed);
            await TryAutoRestartAsync().ConfigureAwait(false);
        }
    }

    private void StartWatchdog()
    {
        StopWatchdog();
        _watchdogCts = new CancellationTokenSource();
        _ = RunWatchdogAsync(_watchdogCts.Token);
    }

    private void StopWatchdog()
    {
        _watchdogCts?.Cancel();
        _watchdogCts?.Dispose();
        _watchdogCts = null;
    }

    /// <summary>
    /// 给内核进程设置 Go 运行时的内存参数。
    ///
    /// mihomo 是 Go 写的，默认 GC 策略偏向"省 CPU 多占内存"：堆增长到上次存活量的
    /// 2 倍才回收，且回收后不急着把内存还给操作系统。对常驻后台的代理来说这很浪费。
    ///
    ///   GOMEMLIMIT —— 软上限。Go 会在接近该值时更积极地 GC，超了也不会 OOM，
    ///                 只是 GC 更频繁。这是压内存最有效的一个旋钮。
    ///   GOGC       —— 堆增长多少百分比触发 GC。默认 100（翻倍），调到 30 峰值明显更低。
    ///
    /// 代价是 CPU 略升。代理场景下 CPU 本来就闲，这笔买卖划算。
    /// </summary>
    private static void ApplyMemoryLimits(ProcessStartInfo psi, VergeConfig verge)
    {
        if (verge.CoreMemoryLimitMb > 0)
        {
            psi.Environment["GOMEMLIMIT"] = $"{verge.CoreMemoryLimitMb}MiB";
        }

        psi.Environment["GOGC"] = verge.CoreGcAggressive ? "30" : "100";
    }

    /// <summary>内核可执行文件的完整路径。</summary>
    public string GetCorePath(VergeConfig verge) =>
        Path.Combine(AppPaths.SidecarDir, $"{verge.ClashCore}.exe");

    /// <summary>检查内核可执行文件是否已就位。</summary>
    public bool IsCoreInstalled(VergeConfig verge) => File.Exists(GetCorePath(verge));

    /// <summary>
    /// 启动内核。会先生成运行配置，再拉起进程并等待 API 就绪。
    /// 重复调用是安全的：已在运行时先停再起。
    ///
    /// TUN 开启时走特权服务，否则走 sidecar 子进程。
    /// </summary>
    public async Task<bool> StartAsync(
        string? profilePath, VergeConfig verge, CancellationToken ct = default)
    {
        // 记下参数，崩溃后自动重连要原样再来一遍。
        _lastProfilePath = profilePath;
        _lastVerge = verge;
        _autoRestartSuppressed = false;

        var ok = verge.EnableTun
            ? await StartByServiceAsync(profilePath, verge, ct)
            : await StartBySidecarAsync(profilePath, verge, ct);

        if (ok)
        {
            StartWatchdog();
        }

        return ok;
    }

    /// <summary>
    /// 通过特权服务启动。TUN 需要创建虚拟网卡，普通用户权限做不到。
    /// 服务不可用时不静默降级 —— 那会让用户以为 TUN 开着，实际没生效。
    /// </summary>
    private async Task<bool> StartByServiceAsync(
        string? profilePath, VergeConfig verge, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await StopInternalAsync();

            var status = await _serviceClient.GetStatusAsync(ct);
            if (status.Availability != ServiceAvailability.Ready)
            {
                _logger.LogError("TUN 模式需要特权服务，当前不可用: {Message}", status.Message);
                SetState(CoreState.Failed);
                return false;
            }

            SetState(CoreState.Starting);
            var configPath = _generator.Generate(profilePath, verge);

            var response = await _serviceClient.StartCoreAsync(
                verge.ClashCore, AppPaths.HomeDir, configPath, ct);

            if (!response.Ok)
            {
                _logger.LogError("服务启动内核失败: {Message}", response.Message);
                SetState(CoreState.Failed);
                return false;
            }

            _api.Configure("127.0.0.1", verge.ControllerPort, verge.ControllerSecret);

            if (!await _api.WaitUntilReadyAsync(TimeSpan.FromSeconds(15), ct))
            {
                _logger.LogError("服务已启动内核但 API 未就绪");
                await _serviceClient.StopCoreAsync(ct);
                SetState(CoreState.Failed);
                return false;
            }

            Mode = RunningMode.Service;
            SetState(CoreState.Running);
            _logger.LogInformation("内核已由特权服务启动 (TUN 模式), PID={Pid}", response.CorePid);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> StartBySidecarAsync(
        string? profilePath, VergeConfig verge, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await StopInternalAsync();

            var corePath = GetCorePath(verge);
            if (!File.Exists(corePath))
            {
                _logger.LogError("内核不存在: {Path}", corePath);
                SetState(CoreState.Failed);
                return false;
            }

            SetState(CoreState.Starting);
            var configPath = _generator.Generate(profilePath, verge);

            // -d 指定数据目录（GeoIP/GeoSite 等落在这里），-f 指定配置文件。
            // 与上游 state.rs:124 的参数一致，区别是外部控制走 TCP 而非命名管道。
            var psi = new ProcessStartInfo
            {
                FileName = corePath,
                WorkingDirectory = AppPaths.HomeDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // mihomo 输出 UTF-8；不显式指定的话 .NET 会按系统代码页（中文 Windows 是 GBK）
                // 解码，节点名里的中文全变成乱码。
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(AppPaths.HomeDir);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(configPath);

            ApplyMemoryLimits(psi, verge);

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += OnOutput;
            process.ErrorDataReceived += OnOutput;
            process.Exited += OnProcessExited;

            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _logger.LogError("启动内核失败: {Message}", ex.Message);
                process.Dispose();
                SetState(CoreState.Failed);
                return false;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // 加入 Job Object，保证本进程异常终止时内核被一并回收。
            try
            {
                _job = new JobObject();
                if (!_job.AssignProcess(process.Handle))
                {
                    _logger.LogWarning("内核进程未能加入 Job Object，异常退出时可能残留进程");
                }
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning("Job Object 不可用: {Message}", ex.Message);
            }

            _process = process;
            _api.Configure("127.0.0.1", verge.ControllerPort, verge.ControllerSecret);

            var ready = await _api.WaitUntilReadyAsync(TimeSpan.FromSeconds(10), ct);
            if (!ready)
            {
                _logger.LogError("内核已启动但 API 在 10 秒内未就绪，判定为失败");
                await StopInternalAsync();
                SetState(CoreState.Failed);
                return false;
            }

            Mode = RunningMode.Sidecar;
            SetState(CoreState.Running);
            _logger.LogInformation("内核已就绪 (sidecar), PID={Pid}, 控制端口={Port}",
                process.Id, verge.ControllerPort);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 清理上一次会话遗留的内核。应用启动时调用一次。
    ///
    /// 服务模式下内核是特权服务的子进程，不是我们的 —— 应用退出（尤其是崩溃或
    /// 被强杀）不会带走它。下次启动如果走 sidecar 模式，新内核会因为 7897/9097
    /// 被占用而起不来；更糟的情况是 API 探测连上了那个旧内核，界面显示一切正常，
    /// 实际上 TUN 还开着、配置还是旧的。
    /// </summary>
    public async Task ReconcileOrphanedCoreAsync(CancellationToken ct = default)
    {
        var status = await _serviceClient.GetStatusAsync(ct).ConfigureAwait(false);
        if (status.Availability != ServiceAvailability.Ready || !status.CoreRunning)
        {
            return;
        }

        _logger.LogWarning("发现上次会话遗留的内核 (PID={Pid})，正在清理", status.CorePid);
        var response = await _serviceClient.StopCoreAsync(ct).ConfigureAwait(false);
        if (!response.Ok)
        {
            _logger.LogWarning("清理遗留内核失败: {Message}", response.Message);
        }
    }

    /// <summary>停止内核。这是用户主动的操作，会关掉自动重连。</summary>
    public async Task StopAsync()
    {
        // 先抑制再停，否则退出事件会触发看门狗把它又拉起来。
        _autoRestartSuppressed = true;
        StopWatchdog();

        await _gate.WaitAsync();
        try
        {
            await StopInternalAsync();
            SetState(CoreState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 让内核热重载配置。改订阅或改设置后优先用这个，
    /// 比杀进程重启快得多，而且不会中断已建立的连接。
    /// </summary>
    public async Task<bool> ReloadAsync(
        string? profilePath, VergeConfig verge, CancellationToken ct = default)
    {
        if (State != CoreState.Running)
        {
            return await StartAsync(profilePath, verge, ct);
        }

        // TUN 开关会改变运行方式（sidecar ↔ service），热重载换不了进程的权限，
        // 必须完整重启到正确的模式。
        var desiredMode = verge.EnableTun ? RunningMode.Service : RunningMode.Sidecar;
        if (Mode != desiredMode)
        {
            _logger.LogInformation("运行模式需从 {From} 切到 {To}，执行完整重启", Mode, desiredMode);
            return await StartAsync(profilePath, verge, ct);
        }

        try
        {
            var configPath = _generator.Generate(profilePath, verge);
            await _api.ReloadConfigAsync(configPath, force: true, ct);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("热重载失败，回退到完整重启: {Message}", ex.Message);
            return await StartAsync(profilePath, verge, ct);
        }
    }

    private async Task StopInternalAsync()
    {
        // 上一轮如果是服务模式，内核是服务的子进程，本进程杀不掉，必须让服务去停。
        if (Mode == RunningMode.Service)
        {
            var response = await _serviceClient.StopCoreAsync();
            if (!response.Ok)
            {
                _logger.LogWarning("请求服务停止内核失败: {Message}", response.Message);
            }
        }

        Mode = RunningMode.NotRunning;

        var process = _process;
        _process = null;

        if (process is not null)
        {
            process.Exited -= OnProcessExited;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException
                                          or System.ComponentModel.Win32Exception
                                          or TimeoutException)
            {
                _logger.LogWarning("停止内核时出错: {Message}", ex.Message);
            }
            finally
            {
                process.Dispose();
            }
        }

        _job?.Dispose();
        _job = null;
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(e.Data))
        {
            OutputReceived?.Invoke(e.Data);
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        // 主动停止时会先摘掉这个事件并把 _process 置空，所以能走到这里的
        // 都是非预期退出：内核崩溃、配置报错秒退、被外部杀掉。
        if (_process is null || State != CoreState.Running)
        {
            return;
        }

        _logger.LogError("内核意外退出, ExitCode={Code}", (sender as Process)?.ExitCode);
        SetState(CoreState.Failed);

        _ = TryAutoRestartAsync();
    }

    private void SetState(CoreState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(state);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _autoRestartSuppressed = true;
        StopWatchdog();

        // 这里只做同步的本地清理，绝不碰服务 IPC。
        // Dispose 是在退出流程中从 UI 线程调用的，若在此同步等待命名管道的异步
        // 读写，续体会被排回已经阻塞的 UI 消息泵，直接死锁在退出那一刻。
        // 服务模式的内核由 StopAsync 负责停止，退出前已经走过。
        var process = _process;
        _process = null;

        if (process is not null)
        {
            process.Exited -= OnProcessExited;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
            {
                _logger.LogWarning("Dispose 时停止内核出错: {Message}", ex.Message);
            }
            finally
            {
                process.Dispose();
            }
        }

        // Job Object 关闭会连带回收 Job 内的所有进程，是最后一道保险。
        _job?.Dispose();
        _job = null;
        _gate.Dispose();
    }
}
