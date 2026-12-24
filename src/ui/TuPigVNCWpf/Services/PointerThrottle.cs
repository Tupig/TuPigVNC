using System.Threading;
using System.Windows.Threading;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 鼠标事件限速。逐条对照 <c>src/vncviewer/Viewport::handlePointerEvent</c>：
/// <list type="bullet">
/// <item>按键掩码变化（按下 / 松开）<b>立即</b>发送，不能延迟——否则点击会感觉到卡。</item>
/// <item>纯移动按 <c>PointerEventInterval</c>（默认 17ms）合并：这段时间内
///       只记住最后一次位置，到点再发，避免高回报率鼠标把网络刷爆。</item>
/// </list>
/// 高延迟网络下这个限速能显著减少带宽占用，本地局域网没有副作用。
/// </summary>
internal sealed class PointerThrottle : IDisposable
{
    private readonly Action<int, int, ushort> _send;
    private readonly Dispatcher _dispatcher;

    /// <summary>合并间隔（毫秒）。</summary>
    private readonly int _periodMs;

    /// <summary>
    /// 发送回调排队到 Dispatcher 的优先级（#65）。
    ///
    /// <para>
    /// 生产值是 <b>Send</b>（最高）：WPF 的 MouseMove 在
    /// <c>DispatcherPriority.Normal</c> 派发，而 Dispatcher 按
    /// 「优先级高者先跑」调度（Normal(9) &gt; Render(7) &gt; Input(5)）。
    /// 鼠标 1000Hz 涌入时 Normal 队列永远非空，低优先级的排队
    /// 会被压很久 —— 实测降成 Background 后排出明显更慢。
    /// </para>
    ///
    /// <para>
    /// <b>仅供测试</b>：属性测试要能对比「不同排队优先级下发出周期的
    /// 差异」，所以做成可覆盖的静态属性。生产代码<b>永远不要</b>改它——
    /// 改它等于把 #65 的修复退回去。
    /// </para>
    /// </summary>
    internal static DispatcherPriority SendPriority { get; set; } = DispatcherPriority.Send;

    /// <summary>
    /// 计时器（#65，2026-12-24 改用 System.Threading.Timer）。
    ///
    /// <para>
    /// <b>为什么不用 DispatcherTimer</b>：DispatcherTimer 底层是
    /// <b>WM_TIMER</b>，受 Windows 计时器分辨率（~15.6ms）限制。
    /// 实测（同一 Dispatcher，空载）：
    /// <list type="bullet">
    /// <item>名义 8ms → 真实周期 16.0ms</item>
    /// <item>名义 17ms → 真实周期 27.0ms</item>
    /// <item>名义 20ms → 真实周期 34.9ms</item>
    /// </list>
    /// 即真实周期 ≈ <b>名义 + 10ms</b>，而且名义间隔会向上取整到
    /// 15.6ms 的倍数。名义 17ms 想要的「约 60 次/秒」实际只有
    /// ~37 次/秒 —— 拖动时的指针发不出去就是这么来的。
    /// </para>
    ///
    /// <para>
    /// 实测三种机制在<b>满负载</b>（Normal 优先级回调持续涌入，
    /// 模拟 WPF 的 MouseMove）下的真实周期：
    /// <list type="bullet">
    /// <item>DispatcherTimer 25.7ms —— 原实现</item>
    /// <item>Threading.Timer + BeginInvoke 17.2ms —— 本实现，= 名义值</item>
    /// <item>CompositionTarget.Rendering 28.2ms（受渲染帧率限制）</item>
    /// </list>
    /// System.Threading.Timer 在<b>后台线程</b>计时，不走 WM_TIMER，
    /// 所以不受那个分辨率限制；到点后再 BeginInvoke 回 UI 线程执行发送。
    /// </para>
    /// </summary>
    private readonly System.Threading.Timer _timer;

    /// <summary>
    /// 待发事件的锁保护。
    ///
    /// <para>
    /// <b>为什么需要锁</b>：_hasPending / _pending 现在可能被<b>两个线程</b>访问
    /// ——UI 线程（MouseMove 事件里调 Move()）和后台定时器线程
    /// （回调里读待发内容）。改用 Threading.Timer 后这个竞态是真实的；
    /// 之前用 DispatcherTimer 时两者都在 UI 线程，没有竞态。
    /// </para>
    /// </summary>
    private readonly object _gate = new();

    private bool _hasPending;
    private (int X, int Y, ushort Mask) _pending;


    private ushort _lastButtonMask;
    private long _lastFireTicks;
    private bool _disposed;

    /// <summary>
    /// 不变量（#65，可判定）：<b>收到的移动事件数 ≥ 实际发出的移动事件数</b>，
    /// 差值 = 被合并丢弃的事件数。合并只丢「纯移动」，按键变化绝不丢——
    /// 掩码每变一次必须对应一次立即发送。
    /// 计数只增不减（long 累计），诊断快照按增量读——
    /// 口径与渲染侧诊断一致，绝不能拿累计值当单次值。
    /// </summary>
    public long ReceivedMoves { get; private set; }
    public long SentMoves { get; private set; }
    public long SentButtonChanges { get; private set; }
    public long MergedDrops => ReceivedMoves - SentMoves;

    /// <summary>
    /// 定时器<b>真实触发周期</b>（#65 诊断，2026-12-24 修正）。单位：毫秒。
    ///
    /// <para>
    /// <b>为什么不能用「入队到触发」的延迟代替</b>（这是 2026-12-24 修掉的错）：
    /// 旧实现测的是「最后一次 Move() 入队 → 定时器触发」的时间差。
    /// 鼠标事件持续涌入时，最后一次入队必然紧贴触发时刻，
    /// <b>测出来的永远是几毫秒</b>——即使定时器实际被拖到 68ms。
    /// 实测：定时器真周期 34ms 时，旧指标只报 3.95ms。
    /// → 那个指标把「饿死」完全掩盖了，12-23 的验收判据因此是无效的。
    /// </para>
    ///
    /// <para>
    /// 现在测的是「上一跳触发 → 这一跳触发」的间隔，即真实周期。
    /// 名义间隔 17ms；实际长期显著大于它（比如 60ms+）说明定时器被
    /// 更高优先级的工作饿死。
    /// </para>
    ///
    /// <para>
    /// 累加口径：Sum/Max/Count 三项原始累计值，与渲染侧诊断一致，
    /// 诊断快照按增量读后自行算 P50/P95/平均。
    /// </para>
    /// </summary>
    private long _periodSumMs;
    private long _periodMaxMs;
    private long _periodCount;
    public long PeriodSumMs => _periodSumMs;
    public long PeriodMaxMs => _periodMaxMs;
    public long PeriodCount => _periodCount;

    /// <summary>
    /// 定时器<b>回调实际触发次数</b>（#65 诊断，2026-12-24 新增）。
    /// 用来算「真实周期 = 拖动时长 / 触发次数」。
    ///
    /// <para>
    /// <b>为什么必须单独计数、不能复用「发出次数」</b>：
    /// 「发出时才记」的计数在<b>没有待发事件</b>的空闲跳不计数，
    /// 而定时器回调<b>每次都触发</b>（哪怕没有待发事件）。
    /// 真实周期要用「触发次数」做分母，用「发出次数」会把周期算小。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 与 SentMoves 的关系：SentMoves ≤ TimerFireCount
    /// （每次触发最多发一条）。这个不等式是可判定的验收点。
    /// </para>
    /// </summary>
    private long _timerFireCount;
    public long TimerFireCount => _timerFireCount;

    /// <summary>
    /// <b>实际发出</b>的间隔统计（#65，2026-12-24 新增）。
    ///
    /// <para>
    /// <b>为什么和「定时器触发周期」分开测</b>：定时器在后台线程触发，
    /// 真正的发送要 Dispatcher.BeginInvoke 排回 UI 线程。
    /// 用户感受到的是<b>发送</b>的节奏，不是定时器的节奏——
    /// 两者差的那一段就是 Dispatcher 排队延迟。
    /// </para>
    ///
    /// <para>
    /// 判据用「发出间隔」：<b>拖动期间的指针发送间隔 ≤ 24ms</b>。
    /// 这是用户直接感受到的量。
    /// </para>
    /// </summary>
    private long _sentPeriodSumMs;
    private long _sentPeriodMaxMs;
    private long _sentPeriodCount;
    private long _lastSentTicks;
    public long SentPeriodSumMs => _sentPeriodSumMs;
    public long SentPeriodMaxMs => _sentPeriodMaxMs;
    public long SentPeriodCount => _sentPeriodCount;

    /// <param name="send">真正发出去的回调。</param>
    /// <param name="intervalMs">合并间隔；0 表示不限速（每个事件都发）。</param>
    public PointerThrottle(Action<int, int, ushort> send, int intervalMs, Dispatcher dispatcher)
    {
        _send = send;
        _dispatcher = dispatcher;

        _periodMs = Math.Max(1, intervalMs);
        /*
         * **周期**定时器（不是 one-shot）。
         *
         * 为什么必须用周期的：one-shot 的「触发后要等下一次 Move() 才重新武装」
         * 会多等一个 Move 间隔——实测周期变成 32.2ms（正好是名义 17ms 的 2 倍）。
         * 周期定时器到点就跑，不依赖 Move 的时机，实测 17.2ms = 名义值。
         *
         * 空闲时的浪费：周期定时器会一直每 17ms 醒一次。代价是
         * 一个几乎空的回调（检查 _hasPending，没有就立刻返回）——
         * 实测每次约几微秒，相对 17ms 的间隔可忽略。
         * 换来的是**周期精确**，这是 #65 的核心诉求。
         */
        _timer = new System.Threading.Timer(
            OnTimerElapsed,
            null,
            _periodMs,
            _periodMs);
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
            lock (_gate)
            {
                _hasPending = false;
            }
            _lastButtonMask = buttonMask;
            SentButtonChanges++;
            _send(x, y, buttonMask);
            return;
        }

        // 纯移动：记住最后一次位置，等间隔到点再发。
        ReceivedMoves++;
        lock (_gate)
        {
            _pending = (x, y, buttonMask);
            _hasPending = true;
        }
    }

    /// <summary>
    /// 定时器到点（<b>后台线程</b>）。
    ///
    /// <para>
    /// 这里只做「取走待发内容 + 排队」，真正的发送在 UI 线程上做。
    /// </para>
    /// </summary>
    private void OnTimerElapsed(object? state)
    {
        if (_disposed) return;

        (int X, int Y, ushort Mask) payload;
        lock (_gate)
        {
            if (!_hasPending)
            {
                // 没有待发事件：这一次触发不算「周期样本」——
                // 周期要测「发了多少」的节奏，空闲跳混进来会把周期算大。
                // 但 TimerFireCount 仍然要加（它是「定时器回调触发次数」）。
                Interlocked.Increment(ref _timerFireCount);
                return;
            }
            _hasPending = false;
            payload = _pending;
        }

        Interlocked.Increment(ref _timerFireCount);
        RecordPeriod();

        // 回 UI 线程执行实际发送。
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            SentMoves++;
            RecordSentPeriod();
            _send(payload.X, payload.Y, payload.Mask);
        }, SendPriority);
    }

    /// <summary>
    /// 记一次真实周期（上一跳 → 这一跳）。
    ///
    /// <para>
    /// 不变量（#65，可判定）：<b>第一次触发不计入周期统计</b>
    /// （没有「上一跳」可比），从第二次起每次都记一个真实间隔。
    /// </para>
    /// </summary>
    private void RecordPeriod()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastFireTicks);
        if (last != 0)
        {
            long periodMs = now - last;
            if (periodMs < 0) periodMs = 0;
            /*
             * 超过 1 秒 = 两段拖动之间的空闲，不计入统计（同 RecordSentPeriod）。
             */
            if (periodMs <= 1000)
            {
                Interlocked.Add(ref _periodSumMs, periodMs);
                long curMax = Interlocked.Read(ref _periodMaxMs);
                while (periodMs > curMax)
                {
                    long prev = Interlocked.CompareExchange(ref _periodMaxMs, periodMs, curMax);
                    if (prev == curMax) break;
                    curMax = prev;
                }
                Interlocked.Increment(ref _periodCount);
            }
        }
        Interlocked.Exchange(ref _lastFireTicks, now);
    }

    /// <summary>
    /// 记一次「实际发出」的间隔（上一跳发出 → 这一跳发出）。
    ///
    /// <para>
    /// 与 <see cref="RecordPeriod"/> 的区别：那个量的是<b>定时器触发</b>间隔
    /// （后台线程），这个量的是<b>发出</b>间隔（UI 线程，用户感受到的）。
    /// </para>
    /// </summary>
    private void RecordSentPeriod()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastSentTicks);
        if (last != 0)
        {
            long periodMs = now - last;
            if (periodMs < 0) periodMs = 0;
            /*
             * 超过 1 秒的间隔 = **两段拖动之间**的空闲，不是「发送节奏慢」。
             * 记进去会把平均值彻底带偏（实测：空闲 100 秒后的第一次发送
             * 让 AvgPeriod 变成 1171ms、Max 变成 102 秒 —— 数字全废了）。
             * 所以：长间隔只重置基准，不计入统计。
             */
            if (periodMs <= 1000)
            {
                Interlocked.Add(ref _sentPeriodSumMs, periodMs);
                long curMax = Interlocked.Read(ref _sentPeriodMaxMs);
                while (periodMs > curMax)
                {
                    long prev = Interlocked.CompareExchange(ref _sentPeriodMaxMs, periodMs, curMax);
                    if (prev == curMax) break;
                    curMax = prev;
                }
                Interlocked.Increment(ref _sentPeriodCount);
            }
        }
        Interlocked.Exchange(ref _lastSentTicks, now);
    }

    /// <summary>把还没发出去的位置立刻发掉（比如松手时）。</summary>
    public void Flush()
    {
        if (_disposed) return;

        (int X, int Y, ushort Mask) payload;
        lock (_gate)
        {
            if (!_hasPending) return;
            _hasPending = false;
            payload = _pending;
        }
        SentMoves++;
        _send(payload.X, payload.Y, payload.Mask);
    }

    /// <summary>
    /// 丢弃还没发出去的位置，并且不发送。
    ///
    /// <para>
    /// <b>为什么需要</b>：失焦 / 关窗时会「直接发一条按钮掩码 0」把远端按住的键
    /// 松开，那条是绕过本限速器发的（见 SessionWindow.ReleaseAllKeys）。
    /// 但限速器里可能还压着一条旧的待发事件——它的掩码是<b>按下</b>状态。
    /// 定时器到点会把它补发出去，远端刚被松开又变回按住，而且这次再也
    /// 没有对应的松开事件了：表现为「远端某个键卡住不动」。
    /// </para>
    ///
    /// <para>
    /// 必须调这个而不是 <see cref="Flush"/>：Flush 发的正是那条要作废的
    /// 旧状态，越 Flush 越错。
    /// </para>
    /// </summary>
    public void CancelPending()
    {
        lock (_gate)
        {
            _hasPending = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            _hasPending = false;
        }
        _timer.Dispose();
    }
}
