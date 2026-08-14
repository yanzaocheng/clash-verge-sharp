using YamlDotNet.Serialization;

namespace ClashVerge.Core.Models;

/// <summary>
/// 用户自定义分流规则。会插到订阅自带规则的**最前面**，
/// 所以优先级最高 —— Clash 的规则是自上而下第一条命中即生效。
///
/// 典型用法：把 claude.com 单独指到某个日本节点或「JP自动选择」组。
/// </summary>
public sealed class CustomRule
{
    /// <summary>规则类型，见 <see cref="RuleTypes"/>。</summary>
    [YamlMember(Alias = "type")]
    public string Type { get; set; } = RuleTypes.DomainSuffix;

    /// <summary>匹配内容，如 claude.com、192.168.1.0/24、chrome.exe。</summary>
    [YamlMember(Alias = "value")]
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// 命中后走哪里。可以是代理组名（JP自动选择）、具体节点名（JP-3），
    /// 也可以是内置目标 DIRECT / REJECT。
    /// </summary>
    [YamlMember(Alias = "target")]
    public string Target { get; set; } = string.Empty;

    /// <summary>是否启用。关掉后不写进运行配置，但保留条目方便以后再开。</summary>
    [YamlMember(Alias = "enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>序列化成 Clash 规则行，如 <c>DOMAIN-SUFFIX,claude.com,JP-3</c>。</summary>
    public string ToRuleLine() => $"{Type},{Value},{Target}";

    /// <summary>
    /// 校验规则是否可用。写进运行配置前必须过一遍 ——
    /// 一条语法错误的规则会让内核整个配置加载失败，等于直接断网。
    /// </summary>
    public bool Validate(out string error)
    {
        error = string.Empty;

        if (!RuleTypes.All.Contains(Type, StringComparer.Ordinal))
        {
            error = $"未知的规则类型: {Type}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Value))
        {
            error = "匹配内容不能为空";
            return false;
        }

        // 逗号是 Clash 规则的字段分隔符，值里出现会把整行结构冲掉。
        if (Value.Contains(',') || Target.Contains(','))
        {
            error = "内容和目标里不能含逗号";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Target))
        {
            error = "必须指定走哪个节点或代理组";
            return false;
        }

        if (Type is RuleTypes.IpCidr or RuleTypes.IpCidr6 && !Value.Contains('/'))
        {
            error = "IP-CIDR 需要带掩码，如 192.168.1.0/24";
            return false;
        }

        return true;
    }
}

/// <summary>
/// 支持的规则类型。只列常用的几种 —— Clash 的完整规则集有二十多种，
/// 全放出来只会让人不知道选哪个。
/// </summary>
public static class RuleTypes
{
    /// <summary>域名后缀匹配，claude.com 会命中 api.claude.com。最常用。</summary>
    public const string DomainSuffix = "DOMAIN-SUFFIX";

    /// <summary>域名完全匹配。</summary>
    public const string Domain = "DOMAIN";

    /// <summary>域名关键词匹配，命中范围最宽，慎用。</summary>
    public const string DomainKeyword = "DOMAIN-KEYWORD";

    /// <summary>IPv4 网段。</summary>
    public const string IpCidr = "IP-CIDR";

    /// <summary>IPv6 网段。</summary>
    public const string IpCidr6 = "IP-CIDR6";

    /// <summary>按进程名匹配，如 chrome.exe。需要内核开启进程匹配。</summary>
    public const string ProcessName = "PROCESS-NAME";

    public static readonly string[] All =
    [
        DomainSuffix, Domain, DomainKeyword, IpCidr, IpCidr6, ProcessName,
    ];

    /// <summary>给界面用的中文说明。</summary>
    public static string Describe(string type) => type switch
    {
        DomainSuffix => "域名后缀（推荐）",
        Domain => "域名完全匹配",
        DomainKeyword => "域名包含关键词",
        IpCidr => "IPv4 网段",
        IpCidr6 => "IPv6 网段",
        ProcessName => "进程名",
        _ => type,
    };
}

/// <summary>内置的规则目标，不属于任何代理组。</summary>
public static class BuiltinTargets
{
    public const string Direct = "DIRECT";
    public const string Reject = "REJECT";

    public static readonly string[] All = [Direct, Reject];
}
