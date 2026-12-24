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

    /*
     * 定时器优先级（#65）。
     *
     * 生产值是 **Send**（最高优先级）——理由见构造函数里那段注释
     * （WPF 的 MouseMove 在 Normal 派发，Normal > Render，
     *  所以 Render 级定时器会被鼠标事件饿死）。
     *
     * **仅供测试**：属性测试要能对比「不同优先级下真实周期」，
     * 所以做成可覆盖的静态属性。生产代码**永远不要**改它——
     * 改它等于把 #65 的修复退回去。
     */
    internal static DispatcherPriority TimerPriority { get; set; } = DispatcherPriority.Send;
    private ushort _lastButtonMask;
    private bool _hasPending;
    private (int X, int Y, ushort Mask) _pending;
    private long _lastFireTicks;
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

    /* 定时器**真实触发周期**（#65 诊断，2026-12-24 修正）。单位：毫秒。

       ⚠️ 为什么不能用「入队到触发」的延迟代替（这是 2026-12-24 修掉的错）：
       旧实现测的是「最后一次 Move() 入队 → 定时器触发」的时间差。
       鼠标事件持续涌入时，最后一次入队必然紧贴触发时刻，
       **测出来的永远是几毫秒**——即使定时器实际被拖到 68ms。
       实测：定时器真周期 34ms 时，旧指标只报 3.95ms。
       → 那个指标把「饿死」完全掩盖了，12-23 的验收判据因此是无效的。

       现在测的是「上一跳触发 → 这一跳触发」的间隔，即真实周期。
       名义间隔 17ms；实际长期显著大于它（比如 60ms+）说明定时器被
       更高优先级的工作饿死。

       累加口径：Sum/Max/Count 三项原始累计值，与渲染侧诊断一致，
       诊断快照按增量读后自行算 P50/P95/平均。 */
    private long _periodSumMs;
    private long _periodMaxMs;
    private long _periodCount;
    public long PeriodSumMs => _periodSumMs;
    public long PeriodMaxMs => _periodMaxMs;
    public long PeriodCount => _periodCount;

    /* 定时器**回调实际触发次数**（#65 诊断，2026-12-24 新增）。
       用来算「真实周期 = 拖动时长 / 触发次数」。

       为什么必须单独计数、不能复用「发出次数」：
       「发出时才记」的计数在**没有待发事件**的空闲跳不计数，
       而定时器回调**每次都触发**（哪怕没有待发事件）。
       真实周期要用「触发次数」做分母，用「发出次数」会把周期算小。

       ⚠️ 与 SentMoves 的关系：SentMoves ≤ TimerFireCount
       （每次触发最多发一条）。这个不等式是可判定的验收点。 */
    private long _timerFireCount;
    public long TimerFireCount => _timerFireCount;

    /// <param name="send">真正发出去的回调。</param>
    /// <param name="intervalMs">合并间隔；0 表示不限速（每个事件都发）。</param>
    public PointerThrottle(Action<int, int, ushort> send, int intervalMs, Dispatcher dispatcher)
    {
        _send = send;
        // 用局部变量避免「可能为空」的警告：定时器回调只在自己活着时触发。
        DispatcherTimer? timer = null;
        /*
         * 优先级必须用 **Send**（最高，10），不是 Render，也不是 Input。
         *
         * 根因（2026-12-24 定位，Dispatcher 争用实验证实）：
         *   WPF 的 **MouseMove 事件在 DispatcherPriority.Normal 派发**，
         *   而 Dispatcher 按「优先级高者先跑」调度：
         *     Normal(9) > Render(7) > Input(5)
         *   鼠标以 1000Hz 涌入时，Normal 队列**永远非空**，
         *   Render 队列（渲染定时器 + 指针定时器）被**无限推迟**。
         *
         *   实测（同一 Dispatcher，灌入 Normal 优先级的回调模拟 MouseMove）：
         *     定时器=Render → 周期 52.4ms（被拖慢一倍）
         *     定时器=Normal → 周期 25.9ms（正常）
         *     定时器=Send   → 周期 24.9ms（正常）
         *   而 Input / Render / Background 优先级的负载都压不住它——
         *   只有 Normal 能，说明元凶就是 WPF 输入事件的派发优先级。
         *
         * 为什么渲染定时器（也是 Render）受影响小：
         *   它的回调几乎不做事（没脏矩形立刻返回），在队列里很快被处理完；
         *   指针回调要**发网络包**（SendPointer → socket 写），
         *   耗时长 → 在队列里越排越后 → 饿得最狠。
         *   真机日志实测：渲染周期被拖到 18.5ms，指针周期被拖到 153.9ms。
         *
         * 为什么用 Send 而不是 Normal：
         *   Send 是最高优先级，排在所有东西前面。指针发送只是「写一个
         *   小包到 socket」，是用户拖动时最该被及时处理的反馈。
         *   用 Normal 也能正常（实测 25.9ms），但 Normal 队列里还有
         *   其它用户的输入事件，指针包还是可能排在它们后面。
         *
         * 不变量（#65，可判定）：**拖动期间的指针发送周期 ≤ 24ms**
         * （名义 17ms 的 1.4 倍）。判据依据见
         * .claude/TODO-delivery.md「2026-12-24 13:10 #65 根因定位」。
         */
        timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(Math.Max(1, intervalMs)),
            TimerPriority,
            (_, _) =>
            {
                timer?.Stop();
                RecordTimerFire();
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

    /*
     * 记一次定时器触发，并累加「上一跳 → 这一跳」的真实周期。
     *
     * 不变量（#65，可判定）：**第一次触发不计入周期统计**
     * （没有「上一跳」可比），从第二次起每次都记一个真实间隔。
     */
    private void RecordTimerFire()
    {
        _timerFireCount++;
        long now = Environment.TickCount64;
        if (_lastFireTicks != 0)
        {
            long periodMs = now - _lastFireTicks;
            if (periodMs < 0) periodMs = 0;
            _periodSumMs += periodMs;
            if (periodMs > _periodMaxMs) _periodMaxMs = periodMs;
            _periodCount++;
        }
        _lastFireTicks = now;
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
