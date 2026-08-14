using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ClashVerge.Core.Models;
using Microsoft.Extensions.Logging;

namespace ClashVerge.Core.Services;

/// <summary>
/// mihomo 外部控制 API 客户端（REST + WebSocket 流）。
///
/// 与上游的差异：上游 Windows 上走命名管道（<c>-ext-ctl-pipe</c>）以避免开放 TCP 端口，
/// 这里 MVP 用 127.0.0.1 上的 TCP + secret，实现和调试都简单得多。
/// 若要对齐上游的管道方案，替换 <see cref="CreateHttpClient"/> 中的
/// SocketsHttpHandler.ConnectCallback 连到 NamedPipeClientStream 即可。
/// </summary>
public sealed class MihomoApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger<MihomoApiClient> _logger;
    private readonly HttpClient _http;

    private string _host = "127.0.0.1";
    private int _port = 9097;
    private string _secret = string.Empty;

    public MihomoApiClient(ILogger<MihomoApiClient> logger)
    {
        _logger = logger;
        _http = CreateHttpClient();
    }

    private static HttpClient CreateHttpClient() =>
        new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>内核重启或端口变更后调用，更新连接目标。</summary>
    public void Configure(string host, int port, string secret)
    {
        _host = host;
        _port = port;
        _secret = secret;
        _http.DefaultRequestHeaders.Authorization = string.IsNullOrEmpty(secret)
            ? null
            : new AuthenticationHeaderValue("Bearer", secret);
    }

    private Uri BuildUri(string path) => new($"http://{_host}:{_port}{path}");

    private Uri BuildWsUri(string path)
    {
        // WebSocket 端无法带 Authorization 头（浏览器限制的历史遗留，
        // mihomo 因此同时接受 token 查询参数），统一用查询参数更省事。
        if (string.IsNullOrEmpty(_secret))
        {
            return new Uri($"ws://{_host}:{_port}{path}");
        }

        // path 可能已经带了查询串（如 /logs?level=info），这时要用 & 续接，
        // 否则拼出两个问号，token 会被并进上一个参数的值里，内核直接回 401。
        var separator = path.Contains('?') ? '&' : '?';
        return new Uri($"ws://{_host}:{_port}{path}{separator}token={Uri.EscapeDataString(_secret)}");
    }

    // ── 健康检查 ──────────────────────────────────────

    /// <summary>探测内核是否已就绪。启动后轮询它来判断内核起没起来。</summary>
    public async Task<VersionResponse?> GetVersionAsync(CancellationToken ct = default)
    {
        try
        {
            return await _http.GetFromJsonAsync<VersionResponse>(BuildUri("/version"), JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>等待内核 API 可用，超时返回 false。</summary>
    public async Task<bool> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (await GetVersionAsync(ct) is not null)
            {
                return true;
            }

            await Task.Delay(200, ct);
        }

        return false;
    }

    // ── 代理 ──────────────────────────────────────────

    /// <summary>拉取全部代理组与节点。</summary>
    public async Task<Dictionary<string, ProxyNode>> GetProxiesAsync(CancellationToken ct = default)
    {
        var resp = await _http.GetFromJsonAsync<ProxiesResponse>(BuildUri("/proxies"), JsonOptions, ct);
        return resp?.Proxies ?? [];
    }

    /// <summary>切换代理组选中的节点。</summary>
    public async Task SelectProxyAsync(string groupName, string nodeName, CancellationToken ct = default)
    {
        var uri = BuildUri($"/proxies/{Uri.EscapeDataString(groupName)}");
        var resp = await _http.PutAsJsonAsync(uri, new { name = nodeName }, JsonOptions, ct);
        resp.EnsureSuccessStatusCode();
        _logger.LogInformation("切换代理组 {Group} -> {Node}", groupName, nodeName);
    }

    /// <summary>
    /// 测试单个节点延迟。返回毫秒；超时或不可达返回 null。
    /// 内核在节点不通时返回非 2xx，这里吞掉异常统一表达为 null。
    /// </summary>
    public async Task<int?> TestDelayAsync(
        string nodeName, string testUrl, int timeoutMs, CancellationToken ct = default)
    {
        var uri = BuildUri(
            $"/proxies/{Uri.EscapeDataString(nodeName)}/delay" +
            $"?url={Uri.EscapeDataString(testUrl)}&timeout={timeoutMs}");
        try
        {
            var resp = await _http.GetAsync(uri, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await resp.Content.ReadFromJsonAsync<DelayResponse>(JsonOptions, ct);
            return body?.Delay > 0 ? body.Delay : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>对整个代理组批量测延迟，返回 节点名 -> 延迟。</summary>
    public async Task<Dictionary<string, int>> TestGroupDelayAsync(
        string groupName, string testUrl, int timeoutMs, CancellationToken ct = default)
    {
        var uri = BuildUri(
            $"/group/{Uri.EscapeDataString(groupName)}/delay" +
            $"?url={Uri.EscapeDataString(testUrl)}&timeout={timeoutMs}");
        try
        {
            var result = await _http.GetFromJsonAsync<Dictionary<string, int>>(uri, JsonOptions, ct);
            return result ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("代理组 {Group} 延迟测试失败: {Message}", groupName, ex.Message);
            return [];
        }
    }

    // ── 配置 ──────────────────────────────────────────

    /// <summary>热更新内核配置。只有非 null 字段会被发送。</summary>
    public async Task PatchConfigsAsync(ClashRuntimeConfig patch, CancellationToken ct = default)
    {
        var resp = await _http.PatchAsJsonAsync(BuildUri("/configs"), patch, JsonOptions, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// 让内核重新加载配置文件。force=true 时完整重载（相当于重启内核但保留进程）。
    /// 改订阅后调用这个，比杀进程重启快得多。
    /// </summary>
    public async Task ReloadConfigAsync(string configPath, bool force = true, CancellationToken ct = default)
    {
        var uri = BuildUri($"/configs?force={force.ToString().ToLowerInvariant()}");
        var resp = await _http.PutAsJsonAsync(uri, new { path = configPath }, JsonOptions, ct);
        resp.EnsureSuccessStatusCode();
        _logger.LogInformation("内核已重载配置: {Path}", configPath);
    }

    // ── 连接 ──────────────────────────────────────────

    /// <summary>关闭所有活动连接。切换节点后调用可让新配置立刻生效。</summary>
    public async Task CloseAllConnectionsAsync(CancellationToken ct = default)
    {
        try
        {
            await _http.DeleteAsync(BuildUri("/connections"), ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("关闭连接失败: {Message}", ex.Message);
        }
    }

    // ── WebSocket 流 ──────────────────────────────────

    /// <summary>订阅实时流量。每秒一帧，直到 ct 取消。</summary>
    public IAsyncEnumerable<TrafficFrame> StreamTrafficAsync(CancellationToken ct = default) =>
        StreamAsync<TrafficFrame>("/traffic", ct);

    /// <summary>订阅内核内存占用。</summary>
    public IAsyncEnumerable<MemoryFrame> StreamMemoryAsync(CancellationToken ct = default) =>
        StreamAsync<MemoryFrame>("/memory", ct);

    /// <summary>订阅内核日志。</summary>
    public IAsyncEnumerable<LogFrame> StreamLogsAsync(string level = "info", CancellationToken ct = default) =>
        StreamAsync<LogFrame>($"/logs?level={level}", ct);

    /// <summary>
    /// 通用的 NDJSON-over-WebSocket 读取。mihomo 的流式接口都是
    /// 「一帧一个完整 JSON 对象」，所以按消息边界反序列化即可。
    /// </summary>
    private async IAsyncEnumerable<T> StreamAsync<T>(
        string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using var ws = new ClientWebSocket();
        try
        {
            await ws.ConnectAsync(BuildWsUri(path), ct);
        }
        catch (Exception ex) when (ex is WebSocketException or TaskCanceledException)
        {
            _logger.LogWarning("连接 {Path} 流失败: {Message}", path, ex.Message);
            yield break;
        }

        var buffer = new byte[8192];
        var sb = new StringBuilder();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                yield break;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                yield break;
            }

            sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (!result.EndOfMessage)
            {
                continue;
            }

            var payload = sb.ToString();
            sb.Clear();

            T? frame = default;
            try
            {
                frame = JsonSerializer.Deserialize<T>(payload, JsonOptions);
            }
            catch (JsonException)
            {
                // 内核偶尔会在流里插入非预期内容，跳过该帧而不是断开整条流。
            }

            if (frame is not null)
            {
                yield return frame;
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
