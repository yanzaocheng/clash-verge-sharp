using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using ClashVerge.Core.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClashVerge.Service;

/// <summary>
/// 命名管道 IPC 服务端。
///
/// 访问控制是这里最要紧的部分：服务以 LocalSystem 运行，若管道对所有人开放，
/// 任何本地用户都能指挥它，等于本地提权。因此 ACL 只授予三方全权：
///   - 属主用户（安装服务的那个账号）
///   - SYSTEM（服务自身）
///   - Administrators
/// 其余账号连 CONNECT 都拿不到。等价于上游的
/// SDDL <c>O:{sid}D:P(A;;FA;;;{sid})(A;;FA;;;SY)(A;;FA;;;BA)</c>。
/// </summary>
public sealed class IpcServer(
    ILogger<IpcServer> logger,
    CoreProcessHost coreHost) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var owner = ServiceLayout.ReadOwner();
        if (owner is null || string.IsNullOrEmpty(owner.Sid))
        {
            logger.LogCritical("缺少属主记录，无法确定谁有权访问服务，拒绝启动 IPC");
            return;
        }

        logger.LogInformation("IPC 启动，属主 = {Name} ({Sid})", owner.Name, owner.Sid);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ServeOneClientAsync(owner, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "IPC 连接出错，将继续监听");
                await Task.Delay(500, stoppingToken);
            }
        }
    }

    private async Task ServeOneClientAsync(OwnerRecord owner, CancellationToken ct)
    {
        using var server = NamedPipeServerStreamAcl.Create(
            ServiceProtocol.PipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: ServiceProtocol.MaxMessageBytes,
            outBufferSize: ServiceProtocol.MaxMessageBytes,
            BuildPipeSecurity(owner));

        await server.WaitForConnectionAsync(ct);

        try
        {
            // 必须先读再校验身份：Windows 要求管道上已有数据被读取过，
            // ImpersonateNamedPipeClient 才能拿到客户端令牌，否则直接抛
            // 「在使用命名管道读取数据之前，无法经由该管道模拟」。
            //
            // 先读后验不降低安全性 —— 读取本身不产生任何副作用，
            // 请求只有通过校验之后才会被 Handle 执行。
            var request = await ServiceProtocol.ReadMessageAsync<ServiceRequest>(server, ct);

            // 纵深防御：ACL 已经挡住了非授权账号，这里再核对一次连接方身份，
            // 万一 ACL 因故未生效也不至于失守。
            if (!IsAuthorizedClient(server, owner))
            {
                logger.LogWarning("拒绝未授权客户端连接");
                return;
            }

            var response = request is null
                ? ServiceResponse.Fail("请求格式非法")
                : Handle(request, owner);

            await ServiceProtocol.WriteMessageAsync(server, response, ct);
        }
        finally
        {
            if (server.IsConnected)
            {
                server.Disconnect();
            }
        }
    }

    private static PipeSecurity BuildPipeSecurity(OwnerRecord owner)
    {
        var security = new PipeSecurity();

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(owner.Sid),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        // 不调用 SetAccessRuleProtection 的话会继承默认 DACL，
        // 那会把 Everyone 的读权限带进来，必须显式断开继承。
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        return security;
    }

    private bool IsAuthorizedClient(NamedPipeServerStream server, OwnerRecord owner)
    {
        try
        {
            var authorized = false;
            server.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent();
                var sid = identity.User?.Value;
                var principal = new WindowsPrincipal(identity);

                authorized =
                    string.Equals(sid, owner.Sid, StringComparison.OrdinalIgnoreCase)
                    || principal.IsInRole(WindowsBuiltInRole.Administrator)
                    || identity.IsSystem;
            });

            return authorized;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "无法确认客户端身份");
            return false;
        }
    }

    private ServiceResponse Handle(ServiceRequest request, OwnerRecord owner)
    {
        if (request.ProtocolVersion != ServiceProtocol.Version)
        {
            return ServiceResponse.Fail(
                $"协议版本不匹配：客户端 {request.ProtocolVersion}，服务 {ServiceProtocol.Version}，请重装服务");
        }

        return request.Action switch
        {
            ServiceAction.GetVersion => new ServiceResponse
            {
                Ok = true,
                ServiceVersion = typeof(IpcServer).Assembly.GetName().Version?.ToString() ?? "unknown",
                CoreRunning = coreHost.IsRunning,
                CorePid = coreHost.Pid,
            },

            ServiceAction.GetStatus => new ServiceResponse
            {
                Ok = true,
                CoreRunning = coreHost.IsRunning,
                CorePid = coreHost.Pid,
            },

            ServiceAction.StartCore => HandleStart(request.Start, owner),

            ServiceAction.StopCore => coreHost.Stop(),

            _ => ServiceResponse.Fail("未知操作"),
        };
    }

    private ServiceResponse HandleStart(StartCoreRequest? start, OwnerRecord owner)
    {
        if (start is null)
        {
            return ServiceResponse.Fail("缺少启动参数");
        }

        // 内核路径由服务自己解析，绝不接受客户端传入的可执行文件路径。
        var corePath = ServiceLayout.ResolveCorePath(start.CoreName);
        if (corePath is null)
        {
            return ServiceResponse.Fail(
                $"内核 {start.CoreName} 不在白名单内或未安装到服务目录");
        }

        if (!PathGuard.ValidateConfigDir(start.ConfigDir, owner, out var dirError))
        {
            logger.LogWarning("拒绝数据目录 {Dir}: {Error}", start.ConfigDir, dirError);
            return ServiceResponse.Fail(dirError);
        }

        if (!PathGuard.ValidateConfigFile(start.ConfigFile, owner, out var fileError))
        {
            logger.LogWarning("拒绝配置文件 {File}: {Error}", start.ConfigFile, fileError);
            return ServiceResponse.Fail(fileError);
        }

        return coreHost.Start(
            corePath,
            Path.GetFullPath(start.ConfigDir),
            Path.GetFullPath(start.ConfigFile));
    }

}
