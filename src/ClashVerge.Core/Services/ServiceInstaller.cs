using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Extensions.Logging;

namespace ClashVerge.Core.Services;

/// <summary>安装结果。</summary>
public readonly record struct InstallResult(bool Ok, string Message);

/// <summary>
/// 从 GUI 触发服务安装/卸载。会弹 UAC —— 创建 Windows 服务必须提权。
/// 对应上游 core/service.rs 的 install_service / uninstall_service。
/// </summary>
public sealed class ServiceInstaller(ILogger<ServiceInstaller> logger)
{
    /// <summary>服务安装程序（就是服务 exe 自身，带不同参数）。</summary>
    public static string InstallerPath =>
        Path.Combine(AppPaths.AppDir, "ClashVerge.Service.exe");

    /// <summary>安装器写的日志，路径需与 Installer.LogPath 保持一致。</summary>
    private static string InstallLogPath =>
        Path.Combine(Path.GetTempPath(), "clash-verge-sharp-install.log");

    /// <summary>读取安装日志的最后几行作为失败原因。</summary>
    private static string ReadInstallLog()
    {
        try
        {
            if (!File.Exists(InstallLogPath))
            {
                return string.Empty;
            }

            // 只取末尾几行：前面多是流水账，真正的错误总在最后。
            var lines = File.ReadAllLines(InstallLogPath)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .TakeLast(4);

            return string.Join(" / ", lines);
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    public static bool InstallerExists => File.Exists(InstallerPath);

    /// <summary>安装服务。会弹 UAC，用户取消时返回相应提示。</summary>
    public async Task<InstallResult> InstallAsync(VergeConfigCoreName coreName)
    {
        if (!InstallerExists)
        {
            return new InstallResult(false, $"找不到服务程序: {InstallerPath}");
        }

        // 当前用户 SID 显式传给安装器：提权后进程身份可能变成别的管理员账号，
        // 那时再取 WindowsIdentity 就把属主记错了。
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value;
        if (string.IsNullOrEmpty(sid))
        {
            return new InstallResult(false, "无法获取当前用户 SID");
        }

        var args = $"--install --owner-sid {sid}";

        // 顺带把内核复制进服务目录 —— 服务只运行那里的二进制。
        var corePath = Path.Combine(AppPaths.SidecarDir, $"{coreName.Value}.exe");
        if (File.Exists(corePath))
        {
            args += $" --core \"{corePath}\"";
        }
        else
        {
            return new InstallResult(false,
                $"找不到内核 {corePath}，请先放置内核再安装服务");
        }

        return await RunElevatedAsync(args, "安装");
    }

    /// <summary>卸载服务。同样会弹 UAC。</summary>
    public async Task<InstallResult> UninstallAsync()
    {
        if (!InstallerExists)
        {
            return new InstallResult(false, $"找不到服务程序: {InstallerPath}");
        }

        return await RunElevatedAsync("--uninstall", "卸载");
    }

    /// <summary>以管理员身份运行安装器并等待结果。</summary>
    private async Task<InstallResult> RunElevatedAsync(string arguments, string action)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = InstallerPath,
                Arguments = arguments,
                // Verb=runas 触发 UAC。必须配合 UseShellExecute=true，
                // 代价是拿不到子进程的 stdout，只能靠退出码判断。
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return new InstallResult(false, $"{action}失败：无法启动服务程序");
            }

            await process.WaitForExitAsync();

            if (process.ExitCode == 0)
            {
                logger.LogInformation("服务{Action}成功", action);
                return new InstallResult(true, $"服务{action}成功");
            }

            // 提权子进程的 stdout 拿不到（UseShellExecute=true 的限制），
            // 所以安装器会把过程写进临时目录的日志，这里读回来给出可操作的原因。
            var detail = ReadInstallLog();
            logger.LogError("服务{Action}失败, 退出码 {Code}\n{Detail}", action, process.ExitCode, detail);

            return new InstallResult(false, string.IsNullOrEmpty(detail)
                ? $"{action}失败，退出码 {process.ExitCode}"
                : $"{action}失败（退出码 {process.ExitCode}）：{detail}");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 1223 = ERROR_CANCELLED，用户在 UAC 弹窗点了取消。
            return new InstallResult(false, $"已取消{action}（需要管理员权限）");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogError(ex, "服务{Action}出错", action);
            return new InstallResult(false, $"{action}出错: {ex.Message}");
        }
    }
}

/// <summary>
/// 内核名的强类型包装。避免把任意字符串当内核名传下去 ——
/// 服务端虽然有白名单兜底，客户端这层也不该随便传。
/// </summary>
public readonly record struct VergeConfigCoreName(string Value)
{
    public static VergeConfigCoreName From(string raw) =>
        new(raw is "verge-mihomo" or "verge-mihomo-alpha" ? raw : "verge-mihomo");
}
