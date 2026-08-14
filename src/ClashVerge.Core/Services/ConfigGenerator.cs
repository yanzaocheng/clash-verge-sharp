using ClashVerge.Core.Models;
using Microsoft.Extensions.Logging;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ClashVerge.Core.Services;

/// <summary>
/// 运行配置生成器：把订阅 YAML 与应用设置合成为交给内核的 clash-verge-runtime.yaml。
/// 对应上游 src-tauri/src/enhance/ 的增强链，但只实现了其中的「字段覆写」一环。
///
/// 上游完整的链路是 profile → merge 覆写 → JS script 变换 → 内置规则注入 → tun 处理。
/// MVP 省略了 script（需要 JS 引擎）和 tun（需要特权服务）。
/// </summary>
public sealed class ConfigGenerator(ILogger<ConfigGenerator> logger)
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(NullNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.Preserve)
        .Build();

    /// <summary>
    /// 由应用接管、必须从订阅里剥离的字段。订阅方给的这些值会跟本地设置冲突，
    /// 尤其是 external-controller —— 留着会导致应用连不上内核。
    /// </summary>
    private static readonly string[] OverriddenKeys =
    [
        "mixed-port", "port", "socks-port", "redir-port", "tproxy-port",
        "external-controller", "secret", "allow-lan", "mode", "log-level", "ipv6",
    ];

    /// <summary>
    /// 生成运行配置并写入磁盘，返回配置文件路径。
    /// </summary>
    /// <param name="profilePath">当前启用的订阅文件路径，为 null 时生成一份只有本地设置的空配置。</param>
    public string Generate(string? profilePath, VergeConfig verge)
    {
        var config = LoadProfile(profilePath);

        // 剥离订阅里由应用接管的字段，再写入本地设置。
        foreach (var key in OverriddenKeys)
        {
            config.Remove(key);
        }

        config["mixed-port"] = verge.MixedPort;
        config["allow-lan"] = verge.AllowLan;
        config["mode"] = verge.Mode;
        config["log-level"] = verge.LogLevel;
        config["ipv6"] = verge.EnableIpv6;
        config["external-controller"] = $"127.0.0.1:{verge.ControllerPort}";
        config["secret"] = verge.ControllerSecret;

        // 没有订阅时给一组最小可用的兜底配置，让内核能正常起来。
        if (!config.ContainsKey("proxies") && !config.ContainsKey("proxy-providers"))
        {
            config["proxies"] = new List<object>();
            config["proxy-groups"] = new List<object>();
            config["rules"] = new List<string> { "MATCH,DIRECT" };
        }

        ApplyCustomRules(config, verge);
        ApplyMemoryOptions(config, verge);
        ApplyHealthCheckInterval(config, verge);
        ApplyTun(config, verge);

        var yaml = Serializer.Serialize(config);
        var outPath = AppPaths.RuntimeConfigPath;
        File.WriteAllText(outPath, yaml);

        logger.LogInformation(
            "已生成运行配置 {Path} (来源: {Source})",
            outPath, profilePath ?? "<空配置>");
        return outPath;
    }

    /// <summary>
    /// 把自定义规则插到订阅规则的最前面。
    ///
    /// Clash 的规则是自上而下、第一条命中即生效，所以「插到最前」等同于
    /// 「优先级最高」。这样用户加的 claude.com → JP-3 就能盖过订阅里
    /// 可能存在的 claude.com → 某个默认组。
    ///
    /// 无效的规则会被跳过而不是原样写入 —— 一条语法错误就能让内核整个
    /// 配置加载失败，那等于直接断网，代价太大。
    /// </summary>
    private void ApplyCustomRules(Dictionary<string, object> config, VergeConfig verge)
    {
        var enabled = verge.CustomRules.Where(r => r.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return;
        }

        var lines = new List<string>();
        foreach (var rule in enabled)
        {
            if (rule.Validate(out var error))
            {
                lines.Add(rule.ToRuleLine());
            }
            else
            {
                logger.LogWarning("跳过无效的自定义规则 [{Rule}]: {Error}", rule.ToRuleLine(), error);
            }
        }

        if (lines.Count == 0)
        {
            return;
        }

        // 订阅里的 rules 反序列化出来是 List<object>，逐个转成字符串后拼接。
        var existing = config.GetValueOrDefault("rules") is System.Collections.IEnumerable raw
            ? raw.Cast<object>().Select(x => x?.ToString() ?? string.Empty).Where(s => s.Length > 0)
            : [];

        config["rules"] = lines.Concat(existing).ToList();
        logger.LogInformation("已插入 {Count} 条自定义规则", lines.Count);
    }

    /// <summary>
    /// 内核侧的省内存开关，以及一个让"简单好用"落地的小设置：
    /// store-selected 让内核自己记住你选过的节点，重启后不用重选。
    /// </summary>
    private static void ApplyMemoryOptions(Dictionary<string, object> config, VergeConfig verge)
    {
        if (verge.GeodataMemConservative)
        {
            // 默认 standard 会把 GeoSite 全量解析进内存，memconservative 改为按需读盘。
            config["geodata-loader"] = "memconservative";
        }

        if (verge.DisableProcessMatch)
        {
            config["find-process-mode"] = "off";
        }

        // 记住手动选择的节点与组，重启内核后自动恢复。
        var profile = GetOrCreateMap(config, "profile");
        profile["store-selected"] = true;
        config["profile"] = profile;
    }

    /// <summary>
    /// 自动组的类型。只有这些类型带健康检查，才谈得上「自动切换」；
    /// select 是纯手动，永远不会自己换节点。
    /// </summary>
    private static readonly string[] AutoGroupTypes = ["url-test", "fallback", "load-balance"];

    /// <summary>
    /// 覆盖自动组的健康检查间隔。
    ///
    /// 自动组只在健康检查时才发现当前节点已死并切换，订阅方给的间隔通常是
    /// 180~300 秒 —— 这正是「节点连不上了却不自动切」的直接原因。
    /// </summary>
    private void ApplyHealthCheckInterval(Dictionary<string, object> config, VergeConfig verge)
    {
        if (verge.HealthCheckInterval <= 0)
        {
            return;
        }

        if (!config.TryGetValue("proxy-groups", out var raw) || raw is not System.Collections.IList groups)
        {
            return;
        }

        var patched = 0;
        foreach (var item in groups)
        {
            // YamlDotNet 反序列化出的元素是 Dictionary<object, object>，就地改即可。
            if (item is not IDictionary<object, object> group)
            {
                continue;
            }

            var type = group.TryGetValue("type", out var t) ? t as string : null;
            if (type is null || !AutoGroupTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            group["interval"] = verge.HealthCheckInterval;

            // 没有 url 就不会做健康检查，补一个默认探测地址。
            if (!group.ContainsKey("url"))
            {
                group["url"] = "http://www.gstatic.com/generate_204";
            }

            patched++;
        }

        if (patched > 0)
        {
            logger.LogInformation(
                "已将 {Count} 个自动组的健康检查间隔覆盖为 {Interval} 秒", patched, verge.HealthCheckInterval);
        }
    }

    /// <summary>
    /// 注入 TUN 与配套的 DNS 配置。移植自上游 src-tauri/src/enhance/tun.rs 的 use_tun。
    ///
    /// TUN 必须配 fake-ip DNS 才能正常工作：虚拟网卡接管全部流量后，
    /// 域名解析要由内核代答，否则会绕过规则直连。
    /// </summary>
    private static void ApplyTun(Dictionary<string, object> config, VergeConfig verge)
    {
        var tun = GetOrCreateMap(config, "tun");

        if (verge.EnableTun)
        {
            var dns = GetOrCreateMap(config, "dns");

            // 订阅方若显式指定了 redir-host，说明它有自己的 DNS 方案，不去覆盖。
            var currentMode = dns.TryGetValue("enhanced-mode", out var m) ? m as string : null;
            if (currentMode is null or "fake-ip")
            {
                dns["enable"] = true;
                dns["ipv6"] = verge.EnableIpv6;
                dns.TryAdd("enhanced-mode", "fake-ip");
                dns.TryAdd("fake-ip-range", "198.18.0.1/16");

                if (verge.EnableIpv6)
                {
                    dns.TryAdd("fake-ip-range6", "fdfe:dcba:9876::1/64");
                }

                dns.TryAdd("nameserver", new List<string> { "223.5.5.5", "119.29.29.29" });
            }

            config["dns"] = dns;

            tun["stack"] = verge.TunStack;
            tun["device"] = verge.TunDevice;
            tun["auto-route"] = verge.TunAutoRoute;
            tun["auto-detect-interface"] = verge.TunAutoDetectInterface;
            tun["dns-hijack"] = new List<string> { "any:53" };
            tun["strict-route"] = verge.TunStrictRoute;
        }

        tun["enable"] = verge.EnableTun;
        config["tun"] = tun;
    }

    /// <summary>
    /// 取出嵌套映射并转成可修改的字典。YamlDotNet 反序列化出的嵌套结构是
    /// Dictionary&lt;object, object&gt;，键类型对不上，需要转一道。
    /// </summary>
    private static Dictionary<string, object> GetOrCreateMap(
        Dictionary<string, object> parent, string key)
    {
        if (!parent.TryGetValue(key, out var raw))
        {
            return [];
        }

        return raw switch
        {
            Dictionary<string, object> typed => typed,
            IDictionary<object, object> loose => loose.ToDictionary(
                kv => kv.Key?.ToString() ?? string.Empty, kv => kv.Value),
            _ => [],
        };
    }

    /// <summary>
    /// 读取订阅 YAML。文件不存在或解析失败时返回空字典，
    /// 让内核至少能带兜底配置启动，而不是整个应用卡死。
    /// </summary>
    private Dictionary<string, object> LoadProfile(string? profilePath)
    {
        if (string.IsNullOrEmpty(profilePath) || !File.Exists(profilePath))
        {
            return [];
        }

        try
        {
            var text = File.ReadAllText(profilePath);
            var parsed = Deserializer.Deserialize<Dictionary<string, object>>(text);
            return parsed ?? [];
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            logger.LogError("订阅 {Path} 解析失败: {Message}", profilePath, ex.Message);
            return [];
        }
    }

    /// <summary>
    /// 读取运行配置里 proxy-groups 的书写顺序。
    ///
    /// mihomo 的 /proxies 接口按字母序返回，会把「主代理」这种中文名的核心组
    /// 排到列表最底下，用户翻半天找不到。配置文件里的顺序才是订阅作者安排的
    /// 优先级（主代理、自动选择在最前），按它排才符合预期。
    /// </summary>
    public List<string> GetGroupOrder()
    {
        try
        {
            if (!File.Exists(AppPaths.RuntimeConfigPath))
            {
                return [];
            }

            var config = Deserializer.Deserialize<Dictionary<string, object>>(
                File.ReadAllText(AppPaths.RuntimeConfigPath));

            if (config?.GetValueOrDefault("proxy-groups") is not System.Collections.IList groups)
            {
                return [];
            }

            var order = new List<string>();
            foreach (var item in groups)
            {
                if (item is IDictionary<object, object> group
                    && group.TryGetValue("name", out var name)
                    && name?.ToString() is { Length: > 0 } text)
                {
                    order.Add(text);
                }
            }

            return order;
        }
        catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or IOException)
        {
            logger.LogWarning("读取代理组顺序失败，将按接口返回顺序展示: {Message}", ex.Message);
            return [];
        }
    }

    /// <summary>
    /// 校验一份 YAML 是否是可用的 Clash 配置。导入订阅时先跑这个，
    /// 避免把机场返回的 HTML 错误页当成配置存下来。
    /// </summary>
    public bool Validate(string yamlText, out string error)
    {
        error = string.Empty;
        try
        {
            var parsed = Deserializer.Deserialize<Dictionary<string, object>>(yamlText);
            if (parsed is null || parsed.Count == 0)
            {
                error = "配置为空或不是有效的 YAML";
                return false;
            }

            // Clash 配置至少要有节点来源之一。
            var hasNodes = parsed.ContainsKey("proxies")
                || parsed.ContainsKey("proxy-providers");
            if (!hasNodes)
            {
                error = "配置中没有 proxies 或 proxy-providers，可能不是订阅内容";
                return false;
            }

            return true;
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            error = $"YAML 解析失败: {ex.Message}";
            return false;
        }
    }
}
