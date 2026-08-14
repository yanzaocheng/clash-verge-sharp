using System.Security.Principal;
using System.Text.Json;

namespace ClashVerge.Service;

/// <summary>
/// 服务安装目录的布局与属主记录。
///
/// 目录选在 %ProgramFiles% 之下，因为那里默认只有管理员可写 —— 这是整个
/// 安全模型的基石：服务只运行该目录里的内核，普通用户改不了那个二进制。
/// </summary>
public static class ServiceLayout
{
    private const string FolderName = "ClashVergeSharp";
    private const string OwnerFileName = "service-owner.json";

    /// <summary>服务与内核的安装目录。</summary>
    public static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), FolderName);

    /// <summary>服务可执行文件路径。</summary>
    public static string ServiceExePath => Path.Combine(InstallDir, "ClashVerge.Service.exe");

    /// <summary>属主记录文件，安装时写入。</summary>
    public static string OwnerFilePath => Path.Combine(InstallDir, OwnerFileName);

    /// <summary>服务自身的日志目录。</summary>
    public static string LogDir => Path.Combine(InstallDir, "logs");

    /// <summary>
    /// 允许被服务启动的内核文件名白名单。客户端只能从中选择，
    /// 且最终路径固定在 <see cref="InstallDir"/> 之下。
    /// </summary>
    public static readonly string[] AllowedCoreNames = ["verge-mihomo", "verge-mihomo-alpha"];

    /// <summary>把内核名解析为安装目录下的绝对路径，非白名单返回 null。</summary>
    public static string? ResolveCorePath(string coreName)
    {
        if (!AllowedCoreNames.Contains(coreName, StringComparer.Ordinal))
        {
            return null;
        }

        var path = Path.Combine(InstallDir, $"{coreName}.exe");
        return File.Exists(path) ? path : null;
    }

    /// <summary>写入属主信息。仅安装流程（已提权）调用。</summary>
    public static void WriteOwner(OwnerRecord record) =>
        File.WriteAllText(OwnerFilePath, JsonSerializer.Serialize(record));

    /// <summary>读取属主信息，缺失或损坏返回 null。</summary>
    public static OwnerRecord? ReadOwner()
    {
        try
        {
            return File.Exists(OwnerFilePath)
                ? JsonSerializer.Deserialize<OwnerRecord>(File.ReadAllText(OwnerFilePath))
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>当前进程是否以管理员身份运行。</summary>
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>
/// 服务属主。只有这个用户（外加 SYSTEM 与 Administrators）能连上 IPC 管道。
/// 对应上游 core/owner_identity.rs 的 SDDL：O:{sid}D:P(A;;FA;;;{sid})(A;;FA;;;SY)(A;;FA;;;BA)
/// </summary>
public sealed class OwnerRecord
{
    /// <summary>安装服务的用户 SID。</summary>
    public string Sid { get; set; } = string.Empty;

    /// <summary>用户名，仅用于日志与排查。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>该用户的 profile 目录，用于校验配置文件路径。</summary>
    public string ProfileDir { get; set; } = string.Empty;
}
