namespace ClashVerge.Service;

/// <summary>
/// 客户端传来的路径校验。服务以 LocalSystem 运行，任何来自 IPC 的路径都是不可信输入。
///
/// 这里挡住三类问题：
///   1. 目录穿越（..）—— 规范化后再比较前缀
///   2. 越界读取 —— 配置必须落在属主用户的 profile 目录内
///   3. 符号链接/重解析点 —— 指向别处的链接会绕过前缀检查，直接拒绝
/// </summary>
public static class PathGuard
{
    /// <summary>
    /// 校验配置文件路径。通过返回 true，否则 <paramref name="error"/> 给出原因。
    /// </summary>
    public static bool ValidateConfigFile(string? path, OwnerRecord owner, out string error)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "配置文件路径为空";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "配置文件路径非法";
            return false;
        }

        if (!IsUnder(full, owner.ProfileDir))
        {
            error = "配置文件必须位于属主用户的目录内";
            return false;
        }

        var info = new FileInfo(full);
        if (!info.Exists)
        {
            error = "配置文件不存在";
            return false;
        }

        if (IsReparsePoint(info))
        {
            error = "配置文件是符号链接，已拒绝";
            return false;
        }

        return true;
    }

    /// <summary>校验内核数据目录（mihomo 的 -d 参数）。</summary>
    public static bool ValidateConfigDir(string? path, OwnerRecord owner, out string error)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "数据目录为空";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "数据目录路径非法";
            return false;
        }

        if (!IsUnder(full, owner.ProfileDir))
        {
            error = "数据目录必须位于属主用户的目录内";
            return false;
        }

        var info = new DirectoryInfo(full);
        if (!info.Exists)
        {
            error = "数据目录不存在";
            return false;
        }

        if (IsReparsePoint(info))
        {
            error = "数据目录是符号链接，已拒绝";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 判断 <paramref name="candidate"/> 是否位于 <paramref name="root"/> 之内（含 root 自身）。
    ///
    /// 比较前双方都规范化并去掉尾部分隔符，再给 root 补一个分隔符后做前缀匹配 ——
    /// 否则 "C:\Users\bob2" 会被误判为 "C:\Users\bob" 的子路径。
    /// </summary>
    internal static bool IsUnder(string candidate, string root)
    {
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var normalizedRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var normalizedCandidate = Path.GetFullPath(candidate)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 数据目录本身就可能正是属主根目录，等价情况要放行。
        if (normalizedCandidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedCandidate.StartsWith(
            normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(FileSystemInfo info) =>
        info.Attributes.HasFlag(FileAttributes.ReparsePoint);
}
