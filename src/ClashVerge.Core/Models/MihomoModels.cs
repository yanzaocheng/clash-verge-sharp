using System.Text.Json.Serialization;

namespace ClashVerge.Core.Models;

/// <summary>
/// 单个代理节点或代理组。mihomo 的 /proxies 接口对两者返回同一结构，
/// 靠 <see cref="Type"/> 区分：Selector/URLTest/Fallback/LoadBalance 等是组，其余是节点。
/// </summary>
public sealed class ProxyNode
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Selector / URLTest / Shadowsocks / Vmess / Direct / Reject ...</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>组内候选项名称，仅代理组有值。</summary>
    [JsonPropertyName("all")]
    public List<string>? All { get; set; }

    /// <summary>代理组当前选中的成员名。</summary>
    [JsonPropertyName("now")]
    public string? Now { get; set; }

    /// <summary>历史延迟记录，最后一条是最新值。</summary>
    [JsonPropertyName("history")]
    public List<DelayHistory> History { get; set; } = [];

    /// <summary>该节点是否支持 UDP。</summary>
    [JsonPropertyName("udp")]
    public bool Udp { get; set; }

    /// <summary>组是否隐藏，来自配置的 hidden 字段。</summary>
    [JsonPropertyName("hidden")]
    public bool Hidden { get; set; }

    /// <summary>最近一次延迟，毫秒。0 表示超时或未测试。</summary>
    [JsonIgnore]
    public int Delay => History.Count > 0 ? History[^1].Delay : 0;

    /// <summary>是否为代理组（可切换成员）。</summary>
    [JsonIgnore]
    public bool IsGroup => All is { Count: > 0 };

    /// <summary>是否为用户可手动切换的组。URLTest 等自动组不允许手切。</summary>
    [JsonIgnore]
    public bool IsSelectable => Type.Equals("Selector", StringComparison.OrdinalIgnoreCase);
}

public sealed class DelayHistory
{
    [JsonPropertyName("time")]
    public string Time { get; set; } = string.Empty;

    [JsonPropertyName("delay")]
    public int Delay { get; set; }
}

/// <summary>/proxies 的响应包装。</summary>
public sealed class ProxiesResponse
{
    [JsonPropertyName("proxies")]
    public Dictionary<string, ProxyNode> Proxies { get; set; } = [];
}

/// <summary>/version 的响应。</summary>
public sealed class VersionResponse
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;
}

/// <summary>/configs 的响应，也用作 PATCH 的请求体（只发非 null 字段）。</summary>
public sealed class ClashRuntimeConfig
{
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("mixed-port")]
    public int? MixedPort { get; set; }

    [JsonPropertyName("allow-lan")]
    public bool? AllowLan { get; set; }

    [JsonPropertyName("log-level")]
    public string? LogLevel { get; set; }

    [JsonPropertyName("ipv6")]
    public bool? Ipv6 { get; set; }
}

/// <summary>/traffic 流推送的单帧，单位是字节/秒。</summary>
public sealed class TrafficFrame
{
    [JsonPropertyName("up")]
    public long Up { get; set; }

    [JsonPropertyName("down")]
    public long Down { get; set; }
}

/// <summary>/memory 流推送的单帧。</summary>
public sealed class MemoryFrame
{
    [JsonPropertyName("inuse")]
    public long InUse { get; set; }
}

/// <summary>/logs 流推送的单条日志。</summary>
public sealed class LogFrame
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("payload")]
    public string Payload { get; set; } = string.Empty;

    [JsonIgnore]
    public DateTime Timestamp { get; } = DateTime.Now;
}

/// <summary>/delay 延迟测试结果。</summary>
public sealed class DelayResponse
{
    [JsonPropertyName("delay")]
    public int Delay { get; set; }

    /// <summary>测试失败时内核返回的错误描述。</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
