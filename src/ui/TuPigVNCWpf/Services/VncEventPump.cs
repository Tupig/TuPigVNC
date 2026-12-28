using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 远端事件的托管侧分发器（缝迁移第 2 步）。
///
/// <para><b>解决什么问题</b>：原来 native→managed 的 11 个 fire-and-forget
/// 回调（帧更新/剪贴板/光标/铃声等）是**事件循环线程直接调用托管委托**——
/// 委托必须被钉在字段上防 GC 回收（野函数指针 = 进程崩溃），且 native
/// 持有 managed 函数指针的生命周期边界永远难以推理。</para>
///
/// <para><b>第 2 步后的结构</b>：native 回调只做一件事——把事件**拷贝**进
/// 本类的无界队列（<see cref="ConcurrentQueue{T}"/>，托管内存，native 不持有
/// 任何指向托管代码的指针），由专职泵线程取出后分发给订阅方。
/// 「委托被 GC 回收→野指针」这类 bug 从结构上不可能再发生。</para>
///
/// <para><b>不变量（可判定）</b>：
/// <list type="number">
/// <item>native 回调体内只允许入队（拷贝），不允许直接调用订阅方——
/// 否则分发又回到 native 线程上，等于没迁。</item>
/// <item>事件按入队顺序分发（单线程泵，ConcurrentQueue FIFO）。</item>
/// <item>泵线程异常不得终止泵：单条事件分发失败记日志、继续下一条
/// （分发失败不该让帧流停摆）。</item>
/// <item>Stop 后队列里残留事件丢弃（会话已结束，分发无意义）。</item>
/// </list></para>
///
/// <para><b>边界</b>：三个有返回值的回调（credentials/verify_cert/
/// verify_hostkey）**不在本类范围**——它们要同步结果，第 4 步处理。</para>
/// </summary>
internal sealed class VncEventPump : IDisposable
{
    /// <summary>队列上限：超过说明订阅方长期卡死，事件是有界的实时流，
    /// 堆积没意义。溢出丢弃并计数（行为与 native 的 enqueue 上限一致）。</summary>
    private const int MaxQueueDepth = 4096;

    /// <summary>native 回调投递的统一事件。</summary>
    internal readonly record struct RemoteEvent(
        int Kind,                 // 分发给谁（下标对应 VncInterop 的事件）
        int A, int B, int C, int D,   // 通用整型参数（x/y/w/h 等）
        string? Text,             // 字符串参数（桌面名/错误消息），null = 无
        byte[]? Bytes,            // 字节参数（剪贴板富格式），null = 无
        long Extra);              // 扩展整型（LED 状态等）

    private readonly ConcurrentQueue<RemoteEvent> _queue = new();
    private readonly Thread _pump;
    private readonly AutoResetEvent _signal = new(false);
    private volatile bool _stopped;
    private long _dropped;
    private long _dispatched;

    internal event Action<RemoteEvent>? Dispatch;

    internal VncEventPump()
    {
        _pump = new Thread(PumpLoop)
        {
            Name = "VncEventPump",
            IsBackground = true,
        };
        _pump.Start();
    }

    /// <summary>
    /// native 回调的唯一入口：拷贝事件、入队、唤醒泵。
    ///
    /// <para>不变量：本方法绝不抛异常（native 调用它时没有 try 保护外的
    /// 层级，抛了就是 std::terminate）；队列满时丢弃并计数，不阻塞 native
    /// 事件循环线程。</para>
    /// </summary>
    internal void Post(RemoteEvent e)
    {
        if (_stopped) return;
        if (_queue.Count >= MaxQueueDepth)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        _queue.Enqueue(e);
        _signal.Set();
    }

    internal (long Dispatched, long Dropped, int Depth) Snapshot()
    {
        return (Interlocked.Read(ref _dispatched),
                Interlocked.Read(ref _dropped),
                _queue.Count);
    }

    private void PumpLoop()
    {
        while (!_stopped)
        {
            // 等信号再批量取——避免空转（事件到达时 Post 会 Set）。
            // 超时兜底：即使信号丢失也定期检查队列（信号竞态保险）。
            _signal.WaitOne(100);
            while (_queue.TryDequeue(out var e))
            {
                if (_stopped) return;
                try
                {
                    Dispatch?.Invoke(e);
                    Interlocked.Increment(ref _dispatched);
                }
                catch (Exception ex)
                {
                    // 不变量 3：单条失败不停泵。 RunLog 在静态构造里可用。
                    RunLog.Warn($"[VncEventPump] 分发事件 kind={e.Kind} 失败：{ex.GetType().Name}");
                }
            }
        }
        // 不变量 4：Stop 后残留事件不再分发（丢弃即可，队列被 GC 回收）。
    }

    public void Dispose()
    {
        _stopped = true;
        _signal.Set();
        if (_pump.IsAlive) _pump.Join(500);
        _signal.Dispose();
    }
}
