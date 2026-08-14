using System.ComponentModel;
using System.Windows;
using ClashVerge.App.ViewModels;
using ClashVerge.Core.Native;

namespace ClashVerge.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }

    /// <summary>用户从托盘选了「退出」，此时才真正关闭。</summary>
    public bool AllowClose { get; set; }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 点 × 默认收进托盘而不是退出 —— 代理工具关窗即断网是很糟的体验。
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            TrimMemoryWhenIdle();
            return;
        }

        base.OnClosing(e);
    }

    /// <summary>
    /// 收进托盘后回收内存。延后一拍执行 —— 窗口隐藏的动画和布局清理
    /// 还没走完就强制 GC，反而会把刚要释放的对象拖到下一代。
    /// </summary>
    private void TrimMemoryWhenIdle() =>
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(MemoryTrimmer.TrimNow));

    /// <summary>从托盘唤起窗口。</summary>
    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();

        // 置顶再取消，是把窗口提到前台的常用手法；
        // 直接 Activate 在某些前台锁定场景下会被系统忽略。
        Topmost = true;
        Topmost = false;
    }
}
