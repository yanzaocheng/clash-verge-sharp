using System.Runtime;
using System.Runtime.InteropServices;

namespace ClashVerge.Core.Native;

/// <summary>
/// 主动回收内存并把工作集还给操作系统。
///
/// 代理工具大部分时间是最小化在托盘里的，这时界面对象完全用不上。
/// .NET 的 GC 即使回收了对象也倾向于把内存段留着复用，任务管理器里
/// 数字一直居高不下。收进托盘时主动做一次压缩回收 + 修剪工作集，
/// 能把常驻占用显著压下来；下次打开窗口再重新缺页换入即可。
/// </summary>
public static class MemoryTrimmer
{
    /// <summary>
    /// 执行一次深度回收。开销大（会暂停托管线程），只在收进托盘这类
    /// 明确的空闲时机调用，不要放在定时器里反复跑。
    /// </summary>
    public static void TrimNow()
    {
        // 大对象堆默认不压缩，长时间运行后碎片会累积。
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;

        // 两次 Collect 之间等待终结器：第一次让待终结对象进队列，
        // 终结器跑完后第二次才能真正回收它们。
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        TrimWorkingSet();
    }

    /// <summary>
    /// 把工作集交还操作系统。传 -1 是约定值，表示"由系统决定最小工作集"，
    /// 实际效果是把当前可换出的页全部换出。
    /// </summary>
    private static void TrimWorkingSet()
    {
        try
        {
            SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
        }
        catch (EntryPointNotFoundException)
        {
            // 理论上不会发生；真出问题也只是少省一点内存，不影响功能。
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(
        IntPtr process, IntPtr minimumWorkingSetSize, IntPtr maximumWorkingSetSize);
}
