using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClashVerge.Core.Ipc;

/// <summary>
/// GUI 与特权服务之间的 IPC 协议。GUI 以普通用户身份运行，
/// 服务以 LocalSystem 运行并代为拉起 mihomo（TUN 需要管理员权限创建虚拟网卡）。
///
/// 安全边界：服务是特权进程，协议里的任何字段都必须当作不可信输入。
/// 尤其不接受客户端指定可执行文件路径，见 <see cref="StartCoreRequest"/> 的说明。
/// </summary>
public static class ServiceProtocol
{
    /// <summary>命名管道名。SDDL 在服务端设置，只允许属主用户 / SYSTEM / Administrators。</summary>
    public const string PipeName = "clash-verge-sharp-service";

    /// <summary>Windows 服务名。</summary>
    public const string ServiceName = "ClashVergeSharpService";

    public const string ServiceDisplayName = "Clash Verge Sharp Service";

    public const string ServiceDescription =
        "为 Clash Verge Sharp 提供 TUN 模式所需的特权操作。";

    /// <summary>
    /// 协议版本。客户端与服务端不一致时，GUI 应提示用户重装服务，
    /// 否则旧服务可能不认识新字段而行为异常。
    /// </summary>
    public const int Version = 1;

    /// <summary>单条消息的最大字节数，防止恶意客户端用超长消息耗尽服务内存。</summary>
    public const int MaxMessageBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// 读取一条以换行符结尾的 JSON 消息。客户端和服务端用的是同一套分帧规则，
    /// 放在协议这一层共享，避免两边各写一份读到不一致。
    ///
    /// 超过 <see cref="MaxMessageBytes"/> 直接放弃，不让超长输入拖垮进程。
    /// 解析失败或连接中断返回 default。
    /// </summary>
    public static async Task<T?> ReadMessageAsync<T>(Stream stream, CancellationToken ct)
        where T : class
    {
        var buffer = new byte[MaxMessageBytes];
        var total = 0;

        while (total < buffer.Length)
        {
            var read = await stream
                .ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct)
                .ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            total += read;
            if (buffer.AsSpan(0, total).Contains((byte)'\n'))
            {
                break;
            }
        }

        if (total == 0)
        {
            return null;
        }

        try
        {
            var json = Encoding.UTF8.GetString(buffer, 0, total).TrimEnd('\n', '\r');
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>写出一条以换行符结尾的 JSON 消息。</summary>
    public static async Task WriteMessageAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, JsonOptions) + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}

public enum ServiceAction
{
    /// <summary>握手：返回服务版本与协议版本。</summary>
    GetVersion,

    /// <summary>查询内核运行状态。</summary>
    GetStatus,

    /// <summary>以特权身份启动内核。</summary>
    StartCore,

    /// <summary>停止内核。</summary>
    StopCore,
}

public sealed class ServiceRequest
{
    [JsonPropertyName("action")]
    public ServiceAction Action { get; set; }

    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; } = ServiceProtocol.Version;

    [JsonPropertyName("start")]
    public StartCoreRequest? Start { get; set; }
}

/// <summary>
/// 启动内核的参数。
///
/// 注意这里<b>没有</b>可执行文件路径字段：服务只会运行自己安装目录下的内核，
/// 该目录位于 %ProgramFiles% 之下，仅管理员可写。若允许客户端传入任意 exe 路径，
/// 任何本地用户都能让 LocalSystem 服务执行任意程序，即本地提权漏洞。
/// </summary>
public sealed class StartCoreRequest
{
    /// <summary>
    /// 内核文件名（不含扩展名），服务端会用白名单校验，
    /// 并只在自身安装目录下解析。
    /// </summary>
    [JsonPropertyName("coreName")]
    public string CoreName { get; set; } = "verge-mihomo";

    /// <summary>内核数据目录，对应 mihomo 的 -d 参数。</summary>
    [JsonPropertyName("configDir")]
    public string ConfigDir { get; set; } = string.Empty;

    /// <summary>运行配置文件，对应 mihomo 的 -f 参数。</summary>
    [JsonPropertyName("configFile")]
    public string ConfigFile { get; set; } = string.Empty;
}

public sealed class ServiceResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    /// <summary>失败原因，或成功时的补充说明。</summary>
    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; } = ServiceProtocol.Version;

    /// <summary>服务程序集版本，GetVersion 时返回。</summary>
    [JsonPropertyName("serviceVersion")]
    public string? ServiceVersion { get; set; }

    /// <summary>内核是否在运行，GetStatus / StartCore 时返回。</summary>
    [JsonPropertyName("coreRunning")]
    public bool CoreRunning { get; set; }

    /// <summary>内核进程 ID，未运行时为 0。</summary>
    [JsonPropertyName("corePid")]
    public int CorePid { get; set; }

    public static ServiceResponse Fail(string message) => new() { Ok = false, Message = message };

    public static ServiceResponse Success(string message = "") => new() { Ok = true, Message = message };
}
