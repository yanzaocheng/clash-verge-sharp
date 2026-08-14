using System.Diagnostics;
using ClashVerge.Core.Ipc;
using Microsoft.Extensions.Logging;

namespace ClashVerge.Service;

/// <summary>
/// 服务侧的 mihomo 进程管理。以 LocalSystem 身份启动，
/// 内核因此有权创建 TUN 虚拟网卡（wintun 驱动由 mihomo 自带并在运行时释放）。
/// </summary>
public sealed class CoreProcessHost(ILogger<CoreProcessHost> logger) : IDisposable
{
    private readonly Lock _gate = new();
    private Process? _process;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public int Pid
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false } p ? p.Id : 0;
            }
        }
    }

    /// <summary>
    /// 启动内核。参数已由调用方校验过（见 <see cref="PathGuard"/> 与
    /// <see cref="ServiceLayout.ResolveCorePath"/>），这里只负责拉起进程。
    /// </summary>
    public ServiceResponse Start(string corePath, string configDir, string configFile)
    {
        lock (_gate)
        {
            StopInternal();

            var psi = new ProcessStartInfo
            {
                FileName = corePath,
                WorkingDirectory = ServiceLayout.InstallDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(configDir);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(configFile);

            try
            {
                var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                process.OutputDataReceived += (_, e) => LogCoreOutput(e.Data);
                process.ErrorDataReceived += (_, e) => LogCoreOutput(e.Data);
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                _process = process;
                logger.LogInformation("内核已启动, PID={Pid}, 配置={Config}", process.Id, configFile);

                return new ServiceResponse
                {
                    Ok = true,
                    CoreRunning = true,
                    CorePid = process.Id,
                    Message = "内核已启动",
                };
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                logger.LogError(ex, "启动内核失败");
                return ServiceResponse.Fail($"启动内核失败: {ex.Message}");
            }
        }
    }

    public ServiceResponse Stop()
    {
        lock (_gate)
        {
            StopInternal();
            return new ServiceResponse { Ok = true, CoreRunning = false, Message = "内核已停止" };
        }
    }

    private void StopInternal()
    {
        if (_process is null)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
                logger.LogInformation("内核已停止");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                      or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning(ex, "停止内核时出错");
        }
        finally
        {
            _process.Dispose();
            _process = null;
        }
    }

    private void LogCoreOutput(string? line)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            logger.LogInformation("[core] {Line}", line);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            StopInternal();
        }
    }
}
