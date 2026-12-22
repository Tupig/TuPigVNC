using System.Windows.Threading;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 鼠标事件限速。逐条对照 <c>src/vncviewer/Viewport::handlePointerEvent</c>：
/// <list type="bullet">
/// <item>按键掩码变化（按下 / 松开）**立即**发送，不能延迟——否则点击会感觉到卡。</item>
/// <item>纯移动按 <c>PointerEventInterval</c>（默认 17ms）合并：这段时间内
///       只记住最后一次位置，到点再发，避免高回报率鼠标把网络刷爆。</item>
/// </list>
/// 高延迟网络下这个限速能显著减少带宽占用，本地局域网没有副作用。
/// </summary>
internal sealed class PointerThrottle : IDisposable
{
    private readonly Action<int, int, ushort> _send;
    private readonly DispatcherTimer _timer;
    private ushort _lastButtonMask;
    private bool _hasPending;
    private (int X, int Y, ushort Mask) _pending;
    private bool _disposed;

    /* 不变量（#65，可判定）：**收到的移动事件数 ≥ 实际发出的移动事件数**，
       差值 = 被合并丢弃的事件数。合并只丢「纯移动」，按键变化绝不丢——
       掩码每变一次必须对应一次立即发送。
       计数只增不减（long 累计），诊断快照按增量读——
       口径与渲染侧诊断一致，绝不能拿累计值当单次值。 */
    public long ReceivedMoves { get; private set; }
    public long SentMoves { get; private set; }
    public long SentButtonChanges { get; private set; }
    public long MergedDrops => ReceivedMoves - SentMoves;

    /// <param name="send">真正发出去的回调。</param>
    /// <param name="intervalMs">合并间隔；0 表示不限速（每个事件都发）。</param>
    public PointerThrottle(Action<int, int, ushort> send, int intervalMs, Dispatcher dispatcher)
    {
        _send = send;
        // 用局部变量避免「可能为空」的警告：定时器回调只在自己活着时触发。
        DispatcherTimer? timer = null;
        timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(Math.Max(1, intervalMs)),
            DispatcherPriority.Input,
            (_, _) =>
            {
                timer?.Stop();
                if (!_hasPending) return;
                _hasPending = false;
                SentMoves++;
                _send(_pending.X, _pending.Y, _pending.Mask);
            },
            dispatcher);
        _timer = timer;
    }

    /// <summary>
    /// 发送一次指针事件。按键掩码变化时立即发送，否则合并到间隔末尾。
    /// </summary>
    public void Move(int x, int y, ushort buttonMask)
    {
        if (_disposed) return;

        // 按下/松开必须立刻生效，不能等定时器。
        if (buttonMask != _lastButtonMask)
        {
            _hasPending = false;
            _timer.Stop();
            _lastButtonMask = buttonMask;
            SentButtonChanges++;
            _send(x, y, buttonMask);
            return;
        }

        // 纯移动：记住最后一次位置，等间隔到点再发。
        ReceivedMoves++;
        _pending = (x, y, buttonMask);
        _hasPending = true;
        if (!_timer.IsEnabled) _timer.Start();
    }

    /// <summary>把还没发出去的位置立刻发掉（比如松手时）。</summary>
    public void Flush()
    {
        if (_disposed || !_hasPending) return;
        _hasPending = false;
        _timer.Stop();
        SentMoves++;
        _send(_pending.X, _pending.Y, _pending.Mask);
    }

    /// <summary>
    /// 丢弃还没发出去的位置，并且不发送。
    ///
    /// 为什么需要：失焦 / 关窗时会「直接发一条按钮掩码 0」把远端按住的键
    /// 松开，那条是绕过本限速器发的（见 SessionWindow.ReleaseAllKeys）。
    /// 但限速器里可能还压着一条旧的待发事件——它的掩码是**按下**状态。
    /// 定时器到点会把它补发出去，远端刚被松开又变回按住，而且这次再也
    /// 没有对应的松开事件了：表现为「远端某个键卡住不动」。
    ///
    /// 必须调这个而不是 <see cref="Flush"/>：Flush 发的正是那条要作废的
    /// 旧状态，越 Flush 越错。
    /// </summary>
    public void CancelPending()
    {
        _hasPending = false;
        _timer.Stop();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hasPending = false;
        _timer.Stop();
    }
}
