using ClashVerge.Service;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

// 一个 exe 三种用途：
//   --install --owner-sid <SID> [--core <path>]   提权后安装服务
//   --uninstall                                    提权后卸载服务
//   --run-service                                  由 SCM 调起，作为服务运行
//
// 拆成三个 exe（上游的做法）也可以，单 exe 少一份要复制的文件。

return args.FirstOrDefault() switch
{
    "--install" => Installer.Install(GetArg(args, "--owner-sid") ?? string.Empty, GetArg(args, "--core")),
    "--uninstall" => Installer.Uninstall(),
    "--run-service" => RunService(args),
    _ => PrintUsage(),
};

static string? GetArg(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static int RunService(string[] args)
{
    var builder = Host.CreateApplicationBuilder(args);

    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = ClashVerge.Core.Ipc.ServiceProtocol.ServiceName;
    });

    // 服务没有控制台，日志写到安装目录下的文件，用户可以直接打开看。
    builder.Logging.ClearProviders();
    builder.Logging.AddProvider(
        new FileLoggerProvider(Path.Combine(ServiceLayout.LogDir, "service.log")));
    builder.Logging.SetMinimumLevel(LogLevel.Information);

    builder.Services.AddSingleton<CoreProcessHost>();
    builder.Services.AddHostedService<IpcServer>();

    builder.Build().Run();
    return 0;
}

static int PrintUsage()
{
    Console.WriteLine("""
        Clash Verge Sharp Service

          --install --owner-sid <SID> [--core <path>]   安装服务（需管理员）
          --uninstall                                   卸载服务（需管理员）
          --run-service                                 由服务管理器调起

        正常情况下不需要手动运行，请从 Clash Verge Sharp 的设置页操作。
        """);
    return 1;
}
