using System.Diagnostics;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// #65 卡顿诊断：把「卡」变成可核对的数字。
///
/// <para><b>为什么单独一个类：</b>上一次优化栽在「计数口径」上——
/// 把**整场会话累计**的 42,713 个矩形当成了**单帧**的矩形数，
/// 据此加了个「单帧 256 个矩形就整帧写」的阈值。真实单帧只有
/// 1.8～5.6 个矩形，那个阈值<b>永远触发不了</b>，等于没改。
/// 所以本类的每一个指标都必须<b>自带口径说明</b>，
/// 用字段名和注释强制区分「单帧」和「会话累计」。</para>
///
/// <para><b>三个层次，缺一不可：</b></para>
/// <list type="number">
/// <item><b>渲染侧</b>：每一批脏矩形画到屏幕花了多久、这一批多少个矩形。
///       —— 回答「是渲染慢还是网络慢」。</item>
/// <item><b>输入侧</b>：鼠标按下的那一刻，到<b>画面真的变了</b>，
///       中间过了多久。 —— 回答「跟不跟手」。</item>
/// <item><b>管道侧</b>：核心收到的帧里，有多少被 UI 线程漏掉了。
///       —— 回答「是不是画面在掉帧」。</item>
/// </list>
///
/// <para><b>延迟判据必须证明「这一帧与这次输入有关」：</b>
/// 不能拿「任意下一帧」当响应——静止桌面时下一帧可能是几秒后
/// 来的无关更新。所以输入延迟只在<b>该次输入之后确实产生了新像素</b>
/// 时才算数：见 <see cref="NoteFrameRendered"/> 的 dirty 判据。</para>
///
/// <para><b>不变量（可判定，写在这里防止后人改回去）：</b></para>
/// <list type="number">
/// <item><b>I-1 单批口径与累计口径严格分离</b>：
///       对任意渲染序列，<c>PerBatch.RectCount</c> 的每个样本必须
///       等于<b>那一批</b>的脏矩形个数，绝不能是累计值。
///       违反它 = 上一次那个 bug 复发（阈值永远触发不了）。</item>
/// <item><b>I-2 只在画了新像素时结算延迟</b>：
///       对任意输入与渲染序列，若某批 <c>paintedNewPixels == false</c>，
///       则该批<b>不得</b>结算任何输入延迟。</item>
/// <item><b>I-3 只结算本批渲染开始之前的输入</b>：
///       设水印 <c>w</c> 为本批渲染开始时的输入序号，
///       则只有序号 <c>&lt;= w</c> 的输入被本批结算；
///       序号 <c>&gt; w</c> 的输入必须留到下一批。
///       违反它 = 把「网络慢」误记成「渲染慢」，优化方向会跑偏。</item>
/// <item><b>I-4 每批核心帧数必须包含首批</b>：
///       对任意核心帧数序列，第二个及以后的批次都要产出样本。
///       判据不能用「基线值 &gt; 0」（首批基线合法地是 0），
///       必须用独立的「已建立基线」标志。</item>
/// </list>
///
/// <para><b>这些不变量的验证</b>：
/// 属性测试（含穷举 + 随机 + 变异验证）见
/// <c>logs/issue65-perf/PerfDiagTests/</c>（不入库，测试材料不入产品仓库）。</para>
/// </summary>
internal sealed class PerformanceDiagnostics
{
    /// <summary>一个帧间隔样本的上限，防止无限增长。</summary>
    private const int MaxSamples = 4096;

    private readonly object _lock = new();

    // ---- 渲染侧（本渲染批次 = 一次 RenderFrame 调用）----
    /// <summary>单批渲染耗时（毫秒），环形缓冲。</summary>
    private readonly Queue<double> _renderMs = new();
    /// <summary>单批脏矩形数，环形缓冲。与 _renderMs 一一对应。</summary>
    private readonly Queue<int> _rectCount = new();
    /// <summary>本批走了「整帧一次写」还是「逐个写」。</summary>
    private readonly Queue<bool> _fullFrame = new();

    // ---- 输入侧 ----
    /// <summary>输入到画面响应的时延样本（毫秒）。</summary>
    private readonly Queue<double> _inputLatencyMs = new();

    // ---- 管道侧 ----
    /// <summary>核心已收到的帧数（累计）。</summary>
    private long _coreFrames;
    /// <summary>UI 线程实际渲染的批次数（累计）。</summary>
    private long _renderedBatches;
    /// <summary>被丢弃的脏矩形批次数（累计）。</summary>
    private long _droppedBatches;

    /// <summary>
    /// 上一次渲染时采样到的核心累计帧数。用来算
    /// 「这一批渲染期间核心收到了几帧」。
    /// </summary>
    private long _coreFramesAtLastRender;

    /// <summary>
    /// 是否已经建立过核心帧数基线。
    ///
    /// 必须用独立的标志位，**不能**拿「基线值 &gt; 0」当判据：
    /// 首批渲染时核心可能一帧都还没收到，基线值合法地是 0。
    /// 用「&gt; 0」判会把「基线是 0」误当成「还没有基线」，
    /// 于是第二批的帧数差（可能很大）被整个丢掉——
    /// 恰恰丢掉的正是「UI 一次渲染跨了很多帧」这个最关键的信号。
    /// </summary>
    private bool _hasCoreFrameBaseline;

    /// <summary>
    /// 每批渲染期间核心收到的帧数（单批值）。
    /// 大于 1 说明 UI 线程一次渲染跨了多帧 —— 画面在掉帧。
    /// </summary>
    private readonly Queue<int> _coreFramesPerBatch = new();

    /// <summary>
    /// 记一次输入发生。用于测「输入 → 画面响应」时延。
    /// </summary>
    public void NoteInput()
    {
        lock (_lock)
        {
            _inputSeq++;
            _pendingInputs.Enqueue((_inputSeq, Stopwatch.GetTimestamp()));
        }
    }

    /// <summary>
    /// 当前输入序号。渲染开始时取一次当水印，
    /// 用来判断哪些输入发生在这一批渲染**之前**。
    /// </summary>
    public long CurrentInputSeq
    {
        get { lock (_lock) return _inputSeq; }
    }

    /// <summary>
    /// 输入序号。每记一次输入 +1。
    /// </summary>
    private long _inputSeq;

    /// <summary>
    /// 待结算的输入：(序号, 时刻)。
    /// </summary>
    private readonly Queue<(long Seq, long Ticks)> _pendingInputs = new();

    /// <summary>
    /// 记一批渲染完成。
    /// </summary>
    /// <param name="renderMs">这一批渲染耗时（毫秒）。</param>
    /// <param name="rectCount">这一批的脏矩形个数（单批值，不是累计）。</param>
    /// <param name="fullFrame">是否走了整帧一次写。</param>
    /// <param name="paintedNewPixels">
    /// 这一批是否<b>确实画了新像素</b>。
    /// false 表示这一批什么都没画（脏矩形为空），此时不能拿它结算输入延迟——
    /// 否则静止桌面时「鼠标动一下」会被算成「等了几秒才有响应」。
    /// </param>
    /// <param name="coreFramesTotal">
    /// 原生侧累计收到的帧数（来自 vnc_get_frame_timing）。
    /// 用来算「这一批渲染期间核心收到了几帧」——
    /// 这是判断掉帧的准确口径：一次 UI 渲染跨了多帧，
    /// 说明画面跟不上网络。
    ///
    /// ⚠️ **只在 <paramref name="coreFramesValid"/> 为 true 时才有意义**。
    /// 调用方为了省开销，空转批次不去问原生层（问一次要 P/Invoke
    /// 进原生层抢两把锁，而核心线程写这些快照时也要抢同样的锁）。
    /// 「没取到」和「取到但确实是 0」必须能区分 —— 靠数值猜会把
    /// 基线污染成 0，下一批的跨帧数会离谱地放大（实测 P95 冲到 602）。
    /// </param>
    /// <param name="coreFramesValid">
    /// <paramref name="coreFramesTotal"/> 是否是真实取到的值。
    /// false = 没去取（调用方跳过了这次原生调用）。
    /// </param>
    /// <param name="startSeq">
    /// 本批渲染**开始时**的输入序号水印。
    /// 调用方必须在渲染开始那一刻取这个值传进来
    /// （不是渲染结束时取）——否则渲染期间新发生的输入会被
    /// 误算成「这一批的响应」，延迟数字会偏小。
    /// </param>
    public void NoteFrameRendered(double renderMs, int rectCount, bool fullFrame,
        bool paintedNewPixels, long coreFramesTotal, bool coreFramesValid, long startSeq)
    {
        long now = Stopwatch.GetTimestamp();
        double nowMs = now * 1000.0 / Stopwatch.Frequency;
        long watermarkSeq = startSeq;

        lock (_lock)
        {
            _renderMs.Enqueue(renderMs);
            _rectCount.Enqueue(rectCount);
            _fullFrame.Enqueue(fullFrame);
            Trim(_renderMs);
            Trim(_rectCount);
            Trim(_fullFrame);
            _renderedBatches++;

            // 本批期间核心收到的帧数。首批没有前值可比，不产生样本。
            //
            // ⚠️ **只在拿到真实计数时才更新基线**。
            // 调用方为了省开销，空转批次不取（coreFramesValid=false）。
            // 若空转也更新基线，基线会被写成 0，下一批有真实值时
            // delta = 真实值 - 0 = 巨大值 —— 指标会离谱地放大
            // （实测 P95 冲到 602、max 998）。
            // 「没取到」和「取到但确实是 0」靠 coreFramesValid 区分。
            if (coreFramesValid)
            {
                if (_hasCoreFrameBaseline)
                {
                    long delta = coreFramesTotal - _coreFramesAtLastRender;
                    // 倒退（重连后计数归零）时记 0，不记负数。
                    _coreFramesPerBatch.Enqueue(delta > 0 && delta <= 1000 ? (int)delta : 0);
                    Trim(_coreFramesPerBatch);
                }
                _coreFramesAtLastRender = coreFramesTotal;
                _hasCoreFrameBaseline = true;
            }

            if (paintedNewPixels)
            {
                /* 只结算「本批渲染**开始之前**就发生」的输入。
                   判据用**序号水印**而不是时刻比较：
                   - 时刻比较会被同一时钟滴答内的输入误判
                     （Stopwatch 分辨率有限，两个时刻可能相等）；
                   - 序号是单调的，水印 < 输入序号 就是严格「更早」。

                   为什么必须这么严：这批画的像素，如果是在这批开始
                   **之后**才发生的输入引起的，那这笔账就不能算到
                   那个输入头上——否则会把「网络慢导致的延迟」
                   误记成「渲染慢导致的延迟」，把优化方向带偏。 */
                while (_pendingInputs.Count > 0)
                {
                    var (seq, t) = _pendingInputs.Peek();
                    // 水印是「本批渲染开始时」的输入序号。
                    // seq <= watermark 的输入发生在渲染开始**之前或恰好此刻**，
                    // 这一批画的像素可能就是它引起的 → 结算。
                    // seq > watermark 的输入发生在渲染**期间**，
                    // 这一批的像素不可能由它引起 → 留着，等下一批。
                    if (seq > watermarkSeq) break;
                    _pendingInputs.Dequeue();
                    double latency = nowMs - t * 1000.0 / Stopwatch.Frequency;
                    if (latency >= 0)
                    {
                        _inputLatencyMs.Enqueue(latency);
                        Trim(_inputLatencyMs);
                    }
                }
            }
        }
    }

    /// <summary>
    /// 记核心收到一帧。用于算「UI 线程漏掉多少帧」。
    /// </summary>
    public void NoteCoreFrame()
    {
        lock (_lock) _coreFrames++;
    }

    /// <summary>记一批脏矩形被丢弃（渲染时发现无内容可画）。</summary>
    public void NoteDroppedBatch()
    {
        lock (_lock) _droppedBatches++;
    }

    private static void Trim<T>(Queue<T> q)
    {
        while (q.Count > MaxSamples) q.Dequeue();
    }

    /// <summary>
    /// 取一份汇总快照。
    /// </summary>
    public Snapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new Snapshot(
                CoreFramesTotal: _coreFrames,
                RenderedBatchesTotal: _renderedBatches,
                DroppedBatchesTotal: _droppedBatches,
                RenderMs: Percentiles(_renderMs),
                RectCount: Percentiles(_rectCount.Select(x => (double)x)),
                FullFrameBatches: _fullFrame.Count(x => x),
                InputLatencyMs: Percentiles(_inputLatencyMs),
                PendingInputs: _pendingInputs.Count,
                CoreFramesPerBatch: Percentiles(_coreFramesPerBatch.Select(x => (double)x)));
        }
    }

    /// <summary>算一组样本的 P50 / P95 / 最大 / 样本数。</summary>
    private static PercentileSet Percentiles(IEnumerable<double> samples)
    {
        var list = samples.ToList();
        if (list.Count == 0) return new PercentileSet(0, 0, 0, 0, 0);
        list.Sort();
        double p50 = list[list.Count / 2];
        double p95 = list[Math.Min(list.Count - 1, (int)(list.Count * 0.95))];
        return new PercentileSet(p50, p95, list[^1], list.Count, list[0]);
    }

    /// <summary>一组百分位统计。</summary>
    internal readonly record struct PercentileSet(
        double P50, double P95, double Max, int Count, double Min)
    {
        public override string ToString() =>
            Count == 0 ? "—" : $"P50={P50:0.##} P95={P95:0.##} max={Max:0.##} (n={Count})";
    }

    /// <summary>一次快照。所有字段都带口径，绝不含混。</summary>
    internal readonly record struct Snapshot(
        long CoreFramesTotal,
        long RenderedBatchesTotal,
        long DroppedBatchesTotal,
        PercentileSet RenderMs,
        PercentileSet RectCount,
        int FullFrameBatches,
        PercentileSet InputLatencyMs,
        int PendingInputs,
        PercentileSet CoreFramesPerBatch)
    {
        /// <summary>
        /// 拼成一行日志。<b>字段名自带口径</b>——
        /// 单帧/单批的值带 "PerFrame"/"PerBatch" 前缀，
        /// 累计值带 "Total" 后缀。这样事后看日志不会把两者混用
        /// （上一次就栽在这里）。
        /// </summary>
        public string ToLogLine() =>
            $"PerBatch.RenderMs[{RenderMs}] " +
            $"PerBatch.RectCount[{RectCount}] " +
            $"PerBatch.FullFrame[{FullFrameBatches}/{RenderedBatchesTotal}] " +
            $"PerBatch.CoreFrames[{CoreFramesPerBatch}] " +
            $"InputToPaintMs[{InputLatencyMs}] " +
            $"InputPending[{PendingInputs}] " +
            $"RenderedBatchesTotal[{RenderedBatchesTotal}] " +
            $"DroppedBatchesTotal[{DroppedBatchesTotal}]";
    }
}
