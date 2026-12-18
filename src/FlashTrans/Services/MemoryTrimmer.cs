using System.Runtime;
using FlashTrans.Interop;

namespace FlashTrans.Services;

/// <summary>
/// 截图、长截图、录制和 OCR 会短时占用大量大对象堆（LOH）与原生位图内存。
/// 在重操作全部结束并空闲片刻后，后台做一次防抖 LOH 压缩与工作集回收，
/// 既不在操作中制造卡顿，也不让托盘常驻长期虚占上百 MB 内存。
/// </summary>
internal static class MemoryTrimmer
{
    static readonly object Gate = new();
    static readonly TimeSpan IdleDelay = TimeSpan.FromMilliseconds(2000);
    static Timer? _timer;
    static int _activeWork;
    static int _trimming;
    static bool _trimPending;
    static bool _shutdown;

    /// <summary>标记一次重内存操作开始，期间不触发后台回收。</summary>
    public static IDisposable BeginActiveWork()
    {
        Interlocked.Increment(ref _activeWork);
        return new WorkScope();
    }

    /// <summary>请求在空闲 2 秒后执行一次后台回收；频繁调用自动合并。</summary>
    public static void RequestTrim()
    {
        lock (Gate)
        {
            if (_shutdown) return;
            _trimPending = true;
            if (Volatile.Read(ref _activeWork) > 0) return;
            ArmLocked();
        }
    }

    /// <summary>立即同步执行一次回收（主要用于测试核验或主动释放大型引擎后）。</summary>
    internal static void TrimNow()
    {
        if (Volatile.Read(ref _activeWork) > 0) return;
        if (Interlocked.CompareExchange(ref _trimming, 1, 0) != 0) return;
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            Win32.SetProcessWorkingSetSize(Win32.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch { /* 回收失败不影响正常功能。 */ }
        finally
        {
            Interlocked.Exchange(ref _trimming, 0);
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            _shutdown = true;
            _trimPending = false;
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>宿主启动时恢复后台整理能力，避免同进程多次创建宿主（如自测）后停摆。</summary>
    public static void Reset()
    {
        lock (Gate) _shutdown = false;
    }

    static void ArmLocked()
    {
        _timer ??= new Timer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer.Change(IdleDelay, Timeout.InfiniteTimeSpan);
    }

    static void OnTimer(object? _)
    {
        lock (Gate)
        {
            if (_shutdown || !_trimPending || Volatile.Read(ref _activeWork) > 0) return;
            _trimPending = false;
        }
        TrimNow();
    }

    sealed class WorkScope : IDisposable
    {
        int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (Interlocked.Decrement(ref _activeWork) != 0) return;
            lock (Gate)
            {
                if (!_shutdown && _trimPending) ArmLocked();
            }
        }
    }
}
