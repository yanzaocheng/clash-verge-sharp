using System.Reflection;

namespace ClashVerge.Core;

/// <summary>
/// 应用目录布局。对应上游 src-tauri/src/utils/dirs.rs。
///
/// 与上游一致的一点：mihomo 以 <c>-d &lt;HomeDir&gt;</c> 启动，
/// 所以 GeoIP/GeoSite/MMDB 等数据文件都落在 HomeDir 下，由内核自行下载维护。
/// </summary>
public static class AppPaths
{
    private const string PortableFlagFile = ".config/PORTABLE";

    private static readonly Lazy<string> HomeDirLazy = new(ResolveHomeDir);

    /// <summary>应用数据根目录。便携模式下为 exe 同级的 .config/profile。</summary>
    public static string HomeDir => HomeDirLazy.Value;

    /// <summary>订阅文件存放目录。</summary>
    public static string ProfilesDir => Path.Combine(HomeDir, "profiles");

    /// <summary>日志目录。</summary>
    public static string LogsDir => Path.Combine(HomeDir, "logs");

    /// <summary>mihomo 内核可执行文件所在目录。</summary>
    public static string SidecarDir => Path.Combine(AppDir, "sidecar");

    /// <summary>应用自身配置 verge.yaml。</summary>
    public static string VergeConfigPath => Path.Combine(HomeDir, "verge.yaml");

    /// <summary>订阅索引 profiles.yaml。</summary>
    public static string ProfilesConfigPath => Path.Combine(HomeDir, "profiles.yaml");

    /// <summary>合成后交给内核的运行配置。</summary>
    public static string RuntimeConfigPath => Path.Combine(HomeDir, "clash-verge-runtime.yaml");

    /// <summary>exe 所在目录。</summary>
    public static string AppDir =>
        Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location ?? Environment.ProcessPath!)!;

    /// <summary>
    /// 便携模式：exe 同级存在 .config/PORTABLE 标记文件时，
    /// 所有数据写到 exe 旁边，不碰 %APPDATA%。
    /// </summary>
    public static bool IsPortable => File.Exists(Path.Combine(AppDir, PortableFlagFile));

    private static string ResolveHomeDir()
    {
        var dir = IsPortable
            ? Path.Combine(AppDir, ".config", "profile")
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "clash-verge-sharp");

        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>创建所有必需目录。启动时调用一次。</summary>
    public static void EnsureCreated()
    {
        Directory.CreateDirectory(HomeDir);
        Directory.CreateDirectory(ProfilesDir);
        Directory.CreateDirectory(LogsDir);
    }
}
