using YamlDotNet.Serialization;

namespace ClashVerge.Core.Models;

/// <summary>订阅类型。对应上游 PrfItem.itype。</summary>
public static class ProfileType
{
    public const string Remote = "remote";
    public const string Local = "local";

    // 上游还有 script / merge 两种类型（JS 增强、YAML 覆写）。
    // 本项目未实现，等接了 JS 引擎再加，先不留占位常量。
}

/// <summary>
/// 单个订阅条目。字段命名对齐上游 src-tauri/src/config/prfitem.rs 的 PrfItem，
/// 便于将来直接读取 clash-verge-rev 的 profiles.yaml 做迁移。
/// </summary>
public sealed class ProfileItem
{
    [YamlMember(Alias = "uid")]
    public string Uid { get; set; } = string.Empty;

    [YamlMember(Alias = "type")]
    public string Type { get; set; } = ProfileType.Remote;

    [YamlMember(Alias = "name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>相对于 profiles 目录的文件名。</summary>
    [YamlMember(Alias = "file")]
    public string File { get; set; } = string.Empty;

    [YamlMember(Alias = "desc")]
    public string? Desc { get; set; }

    /// <summary>远程订阅地址，type=remote 时有值。</summary>
    [YamlMember(Alias = "url")]
    public string? Url { get; set; }

    /// <summary>最后更新时间，Unix 秒。</summary>
    [YamlMember(Alias = "updated")]
    public long Updated { get; set; }

    /// <summary>机场返回的流量信息，来自 subscription-userinfo 响应头。</summary>
    [YamlMember(Alias = "extra")]
    public ProfileExtra? Extra { get; set; }

    [YamlMember(Alias = "option")]
    public ProfileOption? Option { get; set; }

    [YamlIgnore]
    public string AbsolutePath => Path.Combine(AppPaths.ProfilesDir, File);

    [YamlIgnore]
    public DateTimeOffset UpdatedAt => DateTimeOffset.FromUnixTimeSeconds(Updated);
}

/// <summary>
/// 机场流量信息。解析自 HTTP 响应头 <c>subscription-userinfo</c>，
/// 格式形如 <c>upload=1234; download=5678; total=100000; expire=1700000000</c>。
/// </summary>
public sealed class ProfileExtra
{
    [YamlMember(Alias = "upload")]
    public long Upload { get; set; }

    [YamlMember(Alias = "download")]
    public long Download { get; set; }

    [YamlMember(Alias = "total")]
    public long Total { get; set; }

    /// <summary>到期时间 Unix 秒，0 表示不限期。</summary>
    [YamlMember(Alias = "expire")]
    public long Expire { get; set; }

    [YamlIgnore]
    public long Used => Upload + Download;
}

/// <summary>订阅的抓取选项。</summary>
public sealed class ProfileOption
{
    /// <summary>抓取订阅时使用的 User-Agent。</summary>
    [YamlMember(Alias = "user_agent")]
    public string? UserAgent { get; set; }
}

/// <summary>profiles.yaml 的顶层结构。</summary>
public sealed class ProfilesConfig
{
    /// <summary>当前启用的订阅 uid。</summary>
    [YamlMember(Alias = "current")]
    public string? Current { get; set; }

    [YamlMember(Alias = "items")]
    public List<ProfileItem> Items { get; set; } = [];
}
