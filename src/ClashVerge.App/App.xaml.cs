using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using ClashVerge.App.ViewModels;
using ClashVerge.Core;
using ClashVerge.Core.Services;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClashVerge.App;

public partial class App : Application
{
    /// <summary>单实例互斥体名。代理端口只能被一个实例占用，必须防重复启动。</summary>
    private const string SingleInstanceMutexName = @"Global\ClashVergeSharp.SingleInstance";

    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _services;
    private TaskbarIcon? _trayIcon;
    private MainViewModel? _viewModel;
    private MainWindow? _window;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show(
                "Clash Verge Sharp 已经在运行了，请从系统托盘打开。",
                "已在运行", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        AppPaths.EnsureCreated();

        _services = BuildServices();
        _viewModel = _services.GetRequiredService<MainViewModel>();
        _window = _services.GetRequiredService<MainWindow>();

        SetupTray();

        // 未捕获异常兜底：记日志并提示，而不是让 WPF 直接闪退。
        DispatcherUnhandledException += (_, args) =>
        {
            _services.GetRequiredService<ILogger<App>>()
                .LogError(args.Exception, "未处理的 UI 异常");
            MessageBox.Show(
                $"发生未处理的错误：\n{args.Exception.Message}",
                "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var verge = _services.GetRequiredService<ConfigStore>().LoadVerge();
        if (!verge.SilentStart)
        {
            _window.Show();
        }

        await _viewModel.InitializeAsync();
    }

    private static ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();

        services.AddLogging(builder =>
        {
            builder.AddSimpleConsole(options => options.SingleLine = true);
            builder.SetMinimumLevel(LogLevel.Information);
        });

        // Core 层全部单例：应用生命周期内只应存在一份内核状态。
        services.AddSingleton<ConfigStore>();
        services.AddSingleton<ConfigGenerator>();
        services.AddSingleton<MihomoApiClient>();
        services.AddSingleton<CoreManager>();
        services.AddSingleton<ProfileManager>();
        services.AddSingleton<SystemProxyService>();
        services.AddSingleton<ServiceClient>();
        services.AddSingleton<ServiceInstaller>();

        services.AddSingleton<ProxyPageViewModel>();
        services.AddSingleton<CustomRulesViewModel>();
        services.AddSingleton<ProfilePageViewModel>();
        services.AddSingleton<SettingsPageViewModel>();
        services.AddSingleton<MainViewModel>();

        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }

    private void SetupTray()
    {
        _trayIcon = new TaskbarIcon
        {
            ToolTipText = "Clash Verge Sharp",
            Visibility = Visibility.Visible,
        };

        // 复用 exe 自身的图标，省掉单独打包 .ico 资源。
        try
        {
            var exePath = Environment.ProcessPath;
            if (exePath is not null && File.Exists(exePath))
            {
                _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            // 取不到图标不影响功能，托盘会显示默认占位图标。
        }

        var menu = new ContextMenu();

        var showItem = new MenuItem { Header = "显示主窗口" };
        showItem.Click += (_, _) => _window?.ShowFromTray();
        menu.Items.Add(showItem);

        var proxyItem = new MenuItem { Header = "系统代理开关" };
        proxyItem.Click += (_, _) => _viewModel?.ToggleSystemProxyCommand.Execute(null);
        menu.Items.Add(proxyItem);

        menu.Items.Add(new Separator());

        foreach (var (mode, label) in new[] { ("rule", "规则模式"), ("global", "全局模式"), ("direct", "直连模式") })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => _viewModel?.SetModeCommand.Execute(mode);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());

        var exitItem = new MenuItem { Header = "退出" };
        exitItem.Click += (_, _) => ExitApplication();
        menu.Items.Add(exitItem);

        _trayIcon.ContextMenu = menu;
        _trayIcon.TrayMouseDoubleClick += (_, _) => _window?.ShowFromTray();

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.TrayTooltip))
                {
                    _trayIcon.ToolTipText = _viewModel.TrayTooltip;
                }
            };
        }
    }

    private async void ExitApplication()
    {
        if (_viewModel is not null)
        {
            await _viewModel.ShutdownAsync();
        }

        if (_window is not null)
        {
            _window.AllowClose = true;
        }

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _viewModel?.Dispose();
        _services?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            // 未持有互斥体时（第二个实例）ReleaseMutex 会抛异常，这里直接 Dispose。
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }
}
