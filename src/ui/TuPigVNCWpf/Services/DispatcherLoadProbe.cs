using System;
using System.Diagnostics;
using System.Windows.Threading;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// Dispatcher 忙闲度探针（#65 诊断，2026-12-24 新增）。
///
/// <para>
/// <b>为什么需要</b>：拖动卡顿的表现是「指针定时器真实周期被拖到 68.5ms
/// （名义 17ms）」，但**谁在抢 Dispatcher** 之前没有证据。
/// 之前只有两个间接指标：渲染耗时（RenderCall.DurationMs）和
/// 核心侧的解码/拷贝耗时（Core.*Us）——它们都**测不到 UI 线程上
/// 非渲染部分**的阻塞。
/// </para>
///
/// <para>
/// <b>怎么测</b>：把一个<b>最低优先级</b>（Background）的空回调排进
/// Dispatcher，量「排进去 → 真正执行」之间的毫秒数。
/// <list type="bullet">
///   <item>Dispatcher 空闲时：这个值约等于 0（回调几乎立刻执行）。</item>
///   <item>Dispatcher 被占住时：这个值 ≈ 占用时长 —— 它直接反映
///         UI 线程有多忙，且**能区分出「忙」和「不忙」**。</item>
/// </list>
///
/// 用最低优先级是关键：只有比它优先级**更高**的工作才会推迟它，
/// 所以这个值度量的是「比 Background 更忙的程度」——
/// 渲染（Render）、输入（Input）都在它之上，正好覆盖我们关心的范围。
/// </para>
///
/// <para>
/// <b>状态机</b>（不变量 2）：
/// <list type="number">
/// <item><c>Idle</c> → <c>Sample()</c> → <c>Pending</c>
///       （已排队，回调还没执行）</item>
/// <item><c>Pending</c> → 回调执行 → <c>Ready</c>（结果就绪）</item>
/// <item><c>Ready</c> → <c>TryCollect()</c> → <c>Idle</c>（取走结果）</item>
/// </list>
/// 同一时刻最多一个在飞的采样；<c>Sample()</c> 在非 <c>Idle</c> 时返回 false。
/// </para>
///
/// <para>
/// <b>不变量（可判定）</b>：
/// <list type="number">
/// <item>采样值 <b>恒 ≥ 0</b>（时钟回绕时钳到 0）。</item>
/// <item><b>同一时刻最多一个在飞的采样</b>：没取回前再 Sample 返回 false。</item>
/// <item>Dispatcher 空闲时，采样值应 <b>接近 0</b>（判据：&lt; 5ms）；
///       明显大于这个数说明 UI 线程被占住了。</item>
/// </list>
/// </para>
///
/// <para>
/// <b>边界</b>：这个值**包含**测量本身排在队列里的时间，
/// 所以它测的是「Dispatcher 有多忙」，不是「某个具体操作有多慢」。
/// 要定位到具体是谁，得配合其他指标一起看。
/// </para>
/// </summary>
internal sealed class DispatcherLoadProbe
{
    private enum State
    {
        Idle,
        Pending,
        Ready,
    }

    private readonly Dispatcher _dispatcher;
    private readonly Stopwatch _stopwatch = new();

    private State _state = State.Idle;
    private long _lastMs = -1;

    public DispatcherLoadProbe(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    /// <summary>最近一次采样值（毫秒）；没测过是 -1。</summary>
    public long LastQueueDelayMs => _lastMs;

    /// <summary>当前状态（供测试断言）。</summary>
    internal string StateName => _state.ToString();

    /// <summary>
    /// 发起一次采样。返回 false 表示「上一次还没取回」，本次不发起。
    ///
    /// 不阻塞调用方——排队和执行都在 Dispatcher 上完成。
    /// </summary>
    public bool Sample()
    {
        if (_state != State.Idle)
            return false;

        _stopwatch.Restart();
        _state = State.Pending;
        _dispatcher.BeginInvoke(
            () =>
            {
                // 到达这里说明回调排到了队首前面——停表。
                _stopwatch.Stop();
                _state = State.Ready;
            },
            DispatcherPriority.Background);
        return true;
    }

    /// <summary>
    /// 取回上次采样的结果。返回 false 表示「还没测完」。
    /// </summary>
    public bool TryCollect()
    {
        if (_state != State.Ready)
            return false;

        long ms = _stopwatch.ElapsedMilliseconds;
        if (ms < 0) ms = 0;   // 时钟回绕时钳到 0（不变量 1）
        _lastMs = ms;
        _state = State.Idle;
        return true;
    }
}
