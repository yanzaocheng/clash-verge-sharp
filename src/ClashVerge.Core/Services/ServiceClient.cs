using System.IO.Pipes;
using System.Text.Json;
using ClashVerge.Core.Ipc;
using Microsoft.Extensions.Logging;

namespace ClashVerge.Core.Services;

/// <summary>特权服务的可用状态。</summary>
public enum ServiceAvailability
{
    /// <summary>服务未安装或未运行。</summary>
    Unavailable,

    /// <summary>服务在跑，但协议版本对不上，需要重装。</summary>
    VersionMismatch,

    /// <summary>可用。</summary>
    Ready,
}

/// <summary>服务状态快照。</summary>
public readonly record struct ServiceStatus(
    ServiceAvailability Availability,
    string? ServiceVersion,
    bool CoreRunning,
    int CorePid,
    string Message);

/// <summary>
/// 特权服务的 IPC 客户端。以普通用户身份连接命名管道，
/// 管道 ACL 保证只有属主用户 / SYSTEM / Administrators 能连上。
/// </summary>
public sealed class ServiceClient(ILogger<ServiceClient> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>连接超时。服务没装时会立刻失败，不必等太久。</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>查询服务状态。服务不可用时返回 Unavailable 而非抛异常。</summary>
    public async Task<ServiceStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(new ServiceRequest { Action = ServiceAction.GetVersion }, ct).ConfigureAwait(false);

        if (response is null)
        {
            return new ServiceStatus(ServiceAvailability.Unavailable, null, false, 0, "服务未安装或未运行");
        }

        if (!response.Ok && response.Message.Contains("协议版本", StringComparison.Ordinal))
        {
            return new ServiceStatus(
                ServiceAvailability.VersionMismatch, response.ServiceVersion, false, 0, response.Message);
        }

        return new ServiceStatus(
            ServiceAvailability.Ready,
            response.ServiceVersion,
            response.CoreRunning,
            response.CorePid,
            response.Message);
    }

    /// <summary>请求服务以特权身份启动内核。</summary>
    public async Task<ServiceResponse> StartCoreAsync(
        string coreName, string configDir, string configFile, CancellationToken ct = default)
    {
        var response = await SendAsync(new ServiceRequest
        {
            Action = ServiceAction.StartCore,
            Start = new StartCoreRequest
            {
                CoreName = coreName,
                ConfigDir = configDir,
                ConfigFile = configFile,
            },
        }, ct).ConfigureAwait(false);

        return response ?? ServiceResponse.Fail("无法连接特权服务");
    }

    /// <summary>请求服务停止内核。</summary>
    public async Task<ServiceResponse> StopCoreAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(new ServiceRequest { Action = ServiceAction.StopCore }, ct).ConfigureAwait(false);
        return response ?? ServiceResponse.Fail("无法连接特权服务");
    }

    /// <summary>发送一次请求并读回响应。连接失败返回 null。</summary>
    private async Task<ServiceResponse?> SendAsync(ServiceRequest request, CancellationToken ct)
    {
        try
        {
            await using var client = new NamedPipeClientStream(
                ".", ServiceProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ConnectTimeout);

            await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);

            await ServiceProtocol.WriteMessageAsync(client, request, ct).ConfigureAwait(false);
            return await ServiceProtocol.ReadMessageAsync<ServiceResponse>(client, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException
                                      or IOException
                                      or UnauthorizedAccessException
                                      or OperationCanceledException
                                      or JsonException)
        {
            // 服务没装时这是常态，用 Debug 级别以免刷屏。
            logger.LogDebug("IPC 请求失败: {Message}", ex.Message);
            return null;
        }
    }
}
