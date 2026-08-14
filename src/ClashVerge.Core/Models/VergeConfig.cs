using YamlDotNet.Serialization;

namespace ClashVerge.Core.Models;

/// <summary>Clash 运行模式。</summary>
public static class ClashMode
{
    public const string Rule = "rule";
    public const string Global = "global";
    public const string Direct = "direct";

    public static readonly string[] All = [Rule, Global, Direct];
}

/// <summary>
/// 应用自身配置 verge.yaml。这里只保留 MVP 用得到的字段，
/// 上游 VergeConfig 有 100+ 字段（主题、动画、TUN、WebDAV 等），按需再加。
/// </summary>
public sealed class VergeConfig
{
    // ── 内核 ──────────────────────────────────────────

    /// <summary>内核可执行文件名，不含 .exe。</summary>
    [YamlMember(Alias = "clash_core")]
    public string ClashCore { get; set; } = "verge-mihomo";

    /// <summary>混合代理端口（HTTP + SOCKS5 共用）。</summary>
    [YamlMember(Alias = "verge_mixed_port")]
    public int MixedPort { get; set; } = 7897;

    /// <summary>内核外部控制端口，即 external-controller。</summary>
    [YamlMember(Alias = "verge_controller_port")]
    public int ControllerPort { get; set; } = 9097;

    /// <summary>外部控制 API 的访问密钥。首次启动自动生成。</summary>
    [YamlMember(Alias = "verge_controller_secret")]
    public string ControllerSecret { get; set; } = string.Empty;

    /// <summary>是否允许局域网其他设备连接代理端口。</summary>
    [YamlMember(Alias = "enable_allow_lan")]
    public bool AllowLan { get; set; }

    /// <summary>是否启用 IPv6。</summary>
    [YamlMember(Alias = "enable_ipv6")]
    public bool EnableIpv6 { get; set; }

    /// <summary>内核日志级别：silent/error/warning/info/debug。</summary>
    [YamlMember(Alias = "log_level")]
    public string LogLevel { get; set; } = "info";

    /// <summary>
    /// 自定义分流规则。会插到订阅规则的最前面，优先级最高。
    /// </summary>
    [YamlMember(Alias = "custom_rules")]
    public List<CustomRule> CustomRules { get; set; } = [];

    // ── 内存 ──────────────────────────────────────────

    /// <summary>
    /// 内核内存软上限（MB），映射到 Go 的 GOMEMLIMIT。0 = 不限制。
    /// 节点多、规则集大时设太低会导致 GC 频繁、CPU 升高，64 是个稳妥值。
    /// </summary>
    [YamlMember(Alias = "core_memory_limit_mb")]
    public int CoreMemoryLimitMb { get; set; } = 64;

    /// <summary>激进 GC（GOGC=30）。牺牲一点 CPU 换更低的内存峰值。</summary>
    [YamlMember(Alias = "core_gc_aggressive")]
    public bool CoreGcAggressive { get; set; } = true;

    /// <summary>
    /// 省内存模式加载地理数据库。mihomo 默认把 GeoSite 全量读进内存，
    /// 开了这个改成按需读盘，能省下几十 MB，代价是首次匹配慢一点点。
    /// </summary>
    [YamlMember(Alias = "geodata_memconservative")]
    public bool GeodataMemConservative { get; set; } = true;

    /// <summary>
    /// 关闭进程名匹配。它需要持续枚举系统进程，费内存也费 CPU，
    /// 而绝大多数订阅的规则里根本用不到 PROCESS-NAME。
    /// </summary>
    [YamlMember(Alias = "disable_process_match")]
    public bool DisableProcessMatch { get; set; } = true;

    // ── TUN ───────────────────────────────────────────

    /// <summary>
    /// 是否启用 TUN 模式。开启后由虚拟网卡接管全部流量，
    /// 不遵循系统代理设置的程序也会被代理。需要特权服务。
    /// </summary>
    [YamlMember(Alias = "enable_tun_mode")]
    public bool EnableTun { get; set; }

    /// <summary>TUN 协议栈：gvisor / system / mixed。gvisor 兼容性最好。</summary>
    [YamlMember(Alias = "tun_stack")]
    public string TunStack { get; set; } = "gvisor";

    /// <summary>虚拟网卡名。</summary>
    [YamlMember(Alias = "tun_device")]
    public string TunDevice { get; set; } = "Mihomo";

    /// <summary>自动配置路由表，把流量导向虚拟网卡。关掉 TUN 基本没意义。</summary>
    [YamlMember(Alias = "tun_auto_route")]
    public bool TunAutoRoute { get; set; } = true;

    /// <summary>自动探测出口网卡。多网卡环境下需要。</summary>
    [YamlMember(Alias = "tun_auto_detect_interface")]
    public bool TunAutoDetectInterface { get; set; } = true;

    /// <summary>
    /// 严格路由。会强制所有流量走 TUN，防止泄漏，
    /// 但和部分 VPN、虚拟机网卡冲突，默认关。
    /// </summary>
    [YamlMember(Alias = "tun_strict_route")]
    public bool TunStrictRoute { get; set; }

    // ── 系统集成 ──────────────────────────────────────

    /// <summary>是否接管系统代理。</summary>
    [YamlMember(Alias = "enable_system_proxy")]
    public bool EnableSystemProxy { get; set; }

    /// <summary>系统代理绕过列表，分号分隔。</summary>
    [YamlMember(Alias = "system_proxy_bypass")]
    public string SystemProxyBypass { get; set; } = DefaultBypass;

    /// <summary>开机自启。</summary>
    [YamlMember(Alias = "enable_auto_launch")]
    public bool AutoLaunch { get; set; }

    /// <summary>关闭窗口时最小化到托盘而非退出。</summary>
    [YamlMember(Alias = "enable_silent_start")]
    public bool SilentStart { get; set; }

    // ── 界面 ──────────────────────────────────────────

    /// <summary>当前运行模式，见 <see cref="ClashMode"/>。</summary>
    [YamlMember(Alias = "clash_mode")]
    public string Mode { get; set; } = ClashMode.Rule;

    /// <summary>延迟测试所用的 URL。</summary>
    [YamlMember(Alias = "default_latency_test")]
    public string LatencyTestUrl { get; set; } = "https://cp.cloudflare.com/generate_204";

    /// <summary>延迟测试超时，毫秒。</summary>
    [YamlMember(Alias = "default_latency_timeout")]
    public int LatencyTimeout { get; set; } = 5000;

    /// <summary>
    /// 覆盖订阅里 url-test / fallback / load-balance 组的健康检查间隔（秒）。
    ///
    /// 这是「节点挂了不自动切换」的关键参数：自动组只在每次健康检查时
    /// 才会发现当前节点已死并切走，订阅方常给 180~300 秒，意味着最长
    /// 要断这么久。调到 30~60 秒能显著缩短，代价是多一点探测流量。
    ///
    /// 0 表示不覆盖，沿用订阅自带的值。
    /// </summary>
    [YamlMember(Alias = "health_check_interval")]
    public int HealthCheckInterval { get; set; }

    /// <summary>
    /// 上游默认绕过列表（Windows）。localhost 与内网段不走代理，
    /// &lt;local&gt; 是 WinINet 的特殊标记，表示不含点的主机名。
    /// </summary>
    public const string DefaultBypass =
        "localhost;127.*;192.168.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;" +
        "172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;" +
        "172.29.*;172.30.*;172.31.*;<local>";
}
