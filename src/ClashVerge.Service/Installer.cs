using System.Diagnostics;
using System.Security.Principal;
using ClashVerge.Core.Ipc;
using Microsoft.Win32;

namespace ClashVerge.Service;

/// <summary>
/// 服务的安装与卸载。只能在已提权的进程里跑，GUI 会用 UAC 提权后调起本程序。
/// </summary>
public static class Installer
{
    /// <summary>
    /// 安装服务。
    /// </summary>
    /// <param name="ownerSid">
    /// 属主用户的 SID。由 GUI 通过 --owner-sid 传入 —— 因为 UAC 提权后
    /// 当前进程可能已经是管理员账号，直接取 WindowsIdentity 会记错人。
    /// </param>
    /// <param name="coreSourcePath">要一并复制进安装目录的内核 exe，可为空。</param>
    public static int Install(string ownerSid, string? coreSourcePath)
    {
        if (!ServiceLayout.IsElevated())
        {
            Log("安装服务需要管理员权限");
            return 5;
        }

        ResetLog();
        Log($"开始安装，属主 SID = {ownerSid}");

        try
        {
            var owner = ResolveOwner(ownerSid);
            if (owner is null)
            {
                Log($"无法解析属主 SID: {ownerSid}");
                return 2;
            }

            Directory.CreateDirectory(ServiceLayout.InstallDir);
            Directory.CreateDirectory(ServiceLayout.LogDir);

            // 先停掉可能存在的旧服务，否则文件被占用无法覆盖。
            Uninstall(quiet: true);

            CopySelfTo(ServiceLayout.ServiceExePath);

            if (!string.IsNullOrEmpty(coreSourcePath) && File.Exists(coreSourcePath))
            {
                var coreName = Path.GetFileNameWithoutExtension(coreSourcePath);
                if (ServiceLayout.AllowedCoreNames.Contains(coreName, StringComparer.Ordinal))
                {
                    File.Copy(coreSourcePath, Path.Combine(ServiceLayout.InstallDir, $"{coreName}.exe"), overwrite: true);
                    Console.WriteLine($"已复制内核 {coreName}.exe 到服务目录");
                }
                else
                {
                    Log($"内核名 {coreName} 不在白名单内，已跳过复制");
                }
            }

            ServiceLayout.WriteOwner(owner);

            // 创建服务。binPath 指向安装目录里的副本，而不是当前 exe。
            //
            // 这里必须逐参数传递而不是拼一整条命令行：安装路径含空格
            // （C:\Program Files\...），binPath 的值本身又要带引号包住 exe 路径，
            // 手工拼接会产生嵌套引号，sc.exe 直接报 1639 ERROR_INVALID_COMMAND_LINE。
            // 交给 ArgumentList，转义由 .NET 负责。
            var binPath = $"\"{ServiceLayout.ServiceExePath}\" --run-service";

            var create = RunSc(
                "create", ServiceProtocol.ServiceName,
                "binPath=", binPath,
                "start=", "auto",
                "DisplayName=", ServiceProtocol.ServiceDisplayName,
                "obj=", "LocalSystem");

            if (create != 0)
            {
                Log($"创建服务失败, sc.exe 退出码 {create}");
                return create;
            }

            RunSc("description", ServiceProtocol.ServiceName, ServiceProtocol.ServiceDescription);

            // 崩溃后自动重启：5 秒 / 10 秒 / 30 秒，避免内核挂掉后 TUN 一直不可用。
            RunSc("failure", ServiceProtocol.ServiceName,
                "reset=", "86400",
                "actions=", "restart/5000/restart/10000/restart/30000");

            var start = RunSc("start", ServiceProtocol.ServiceName);
            if (start != 0)
            {
                Log($"启动服务失败, sc.exe 退出码 {start}");
                return start;
            }

            Console.WriteLine("服务安装完成");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"安装失败: {ex.Message}");
            return 1;
        }
    }

    /// <summary>卸载服务。<paramref name="quiet"/> 为 true 时用于安装前的清理，失败不算错误。</summary>
    public static int Uninstall(bool quiet = false)
    {
        if (!ServiceLayout.IsElevated())
        {
            Log("卸载服务需要管理员权限");
            return 5;
        }

        RunScQuiet("stop", ServiceProtocol.ServiceName);

        // sc stop 是异步的，等服务真正停下来再删，否则会留下 marked-for-deletion 状态。
        WaitForStopped(TimeSpan.FromSeconds(10));

        var code = quiet
            ? RunScQuiet("delete", ServiceProtocol.ServiceName)
            : RunSc("delete", ServiceProtocol.ServiceName);

        if (!quiet)
        {
            Console.WriteLine(code == 0 ? "服务已卸载" : $"卸载返回码 {code}");
        }

        return quiet ? 0 : code;
    }

    /// <summary>把当前 exe 及其运行时依赖复制到安装目录。</summary>
    private static void CopySelfTo(string targetExe)
    {
        var sourceExe = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定当前可执行文件路径");
        var sourceDir = Path.GetDirectoryName(sourceExe)!;
        var targetDir = Path.GetDirectoryName(targetExe)!;

        if (string.Equals(
                Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 必须递归复制。平台相关程序集（如 System.Diagnostics.EventLog.dll）
        // 放在 runtimes/win/lib/netX/ 子目录下，只拷顶层文件的话运行时
        // 会因为找不到它们而直接崩溃，表现为服务启动超时（sc 报 1053）。
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".exe" or ".dll" or ".json" or ".pdb"))
            {
                continue;
            }

            var relative = Path.GetRelativePath(sourceDir, file);
            var target = Path.Combine(targetDir, relative);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>由 SID 反查用户名与 profile 目录。</summary>
    private static OwnerRecord? ResolveOwner(string sid)
    {
        try
        {
            var identifier = new SecurityIdentifier(sid);
            var name = identifier.Translate(typeof(NTAccount)).Value;

            // profile 路径存在 ProfileList 注册表项下，键名就是 SID。
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
            var profileDir = key?.GetValue("ProfileImagePath") as string;

            if (string.IsNullOrEmpty(profileDir))
            {
                Log($"注册表中找不到 SID {sid} 的 profile 路径");
                return null;
            }

            return new OwnerRecord
            {
                Sid = sid,
                Name = name,
                ProfileDir = Environment.ExpandEnvironmentVariables(profileDir),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or IdentityNotMappedException or SystemException)
        {
            Log($"解析属主失败: {ex.Message}");
            return null;
        }
    }

    private static void WaitForStopped(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var psi = new ProcessStartInfo("sc.exe", $"query {ServiceProtocol.ServiceName}")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return;
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            // 查不到服务，或状态已是 STOPPED，都可以往下走。
            if (process.ExitCode != 0 || output.Contains("STOPPED", StringComparison.Ordinal))
            {
                return;
            }

            Thread.Sleep(300);
        }
    }

    private static int RunSc(params string[] arguments) => RunScCore(false, arguments);

    private static int RunScQuiet(params string[] arguments) => RunScCore(true, arguments);

    private static int RunScCore(bool ignoreFailure, string[] arguments)
    {
        var psi = new ProcessStartInfo("sc.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi);
        if (process is null)
        {
            return -1;
        }

        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0 && !ignoreFailure)
        {
            Log($"sc.exe {string.Join(' ', arguments)} -> 退出码 {process.ExitCode}");
            if (!string.IsNullOrWhiteSpace(stdout)) { Log(stdout.Trim()); }
            if (!string.IsNullOrWhiteSpace(stderr)) { Log(stderr.Trim()); }
        }

        return process.ExitCode;
    }

    /// <summary>
    /// 安装日志文件。安装器是被 UAC 提权后以独立进程启动的，
    /// 父进程（GUI）拿不到它的 stdout，只能看到退出码 —— 那对排障远远不够。
    /// 落一份日志到临时目录，GUI 失败时读回来展示给用户。
    /// </summary>
    public static string LogPath =>
        Path.Combine(Path.GetTempPath(), "clash-verge-sharp-install.log");

    private static void Log(string message)
    {
        Console.Error.WriteLine(message);
        try
        {
            File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // 日志写不进去不该让安装本身失败。
        }
    }

    /// <summary>每次安装前清空日志，避免读到上一次的陈旧内容。</summary>
    private static void ResetLog()
    {
        try
        {
            File.Delete(LogPath);
        }
        catch (IOException)
        {
        }
    }
}
