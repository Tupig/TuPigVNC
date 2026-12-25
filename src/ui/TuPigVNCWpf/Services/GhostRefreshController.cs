using System;
using System.Collections.Generic;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 拖影兜底的状态机：判定「服务端这一帧没覆盖上一帧更新过的区域」时，
/// 请求服务端重发画面，并把请求**限频**，避免自激循环。
///
/// <para>
/// <b>为什么必须限频</b>：请求全屏刷新后，服务端会回一个**整屏**的更新矩形。
/// 那一帧的矩形与上一帧（大矩形）完全重叠 → 判据不会触发，看起来没问题。
/// 但如果把「请求的那一帧」也当基准，下一帧又可能不重叠 → 又请求 →
/// 又回整屏 → <b>无限循环刷全屏</b>，带宽直接打满。
/// → 所以：请求后进入**冷却期**，冷却期内不判定、不请求，只更新基准。
/// </para>
///
/// <para>
/// <b>不变量（可判定）</b>：在任意长度的连续输入下，
/// 「请求刷新」的次数**必须**被冷却期限制住 ——
/// 冷却时长 T 毫秒内最多发一次请求，与输入多少帧无关。
/// </para>
///
/// <para>
/// <b>只在鼠标按住期间生效</b>：拖影是「拖动过程中」的现象，
/// 平时不拖动就没有需要兜底的场景，不该平白多传画面。
/// </para>
/// </summary>
internal sealed class GhostRefreshController
{
    /// <summary>
    /// 请求后的冷却时长（毫秒）。
    ///
    /// ⚠️ 这个值是**兜底上限**，不是精确值：拖影只要在冷却窗口内被刷新掉
    /// 就算成功。定 300ms 的理由：一次全屏刷新在 1:14 压缩比下约 1MB，
    /// 300ms 一次 → 拖动 10 秒最多约 33 次 ≈ 33MB，可接受；
    /// 而 300ms 远小于人眼能察觉残影的持续时间（~100ms 级）。
    /// </summary>
    private const int CooldownMs = 300;

    private readonly GhostDetector _detector = new();

    /// <summary>上一帧的大矩形（判据的基准）。</summary>
    private List<int[]> _prevBig = new();

    /// <summary>上次请求刷新的时刻（Environment.TickCount64，毫秒）。</summary>
    private long _lastRequestTicks;

    /// <summary>是否已经请求过（用来判断冷却是否已过）。</summary>
    private bool _requested;

    /// <summary>当前是否处于「拖动中」（鼠标按住）。</summary>
    public bool Dragging { get; private set; }

    /// <summary>已请求刷新的次数（供测试断言用）。</summary>
    internal int RequestCount { get; private set; }

    /// <summary>拖动开始：重置基准与冷却状态。</summary>
    public void BeginDrag()
    {
        Dragging = true;
        _prevBig = new List<int[]>();
        _requested = false;
        _lastRequestTicks = 0;
    }

    /// <summary>拖动结束：停止判定（但不清基准，下次拖动会重置）。</summary>
    public void EndDrag()
    {
        Dragging = false;
        _prevBig = new List<int[]>();
    }

    /// <summary>
    /// 处理一帧的矩形。返回 true 表示「判定旧位置没被覆盖，应请求刷新」。
    /// </summary>
    /// <param name="rects">本帧服务端下发的矩形（远程桌面像素坐标）。</param>
    /// <param name="screenWidth">远程桌面宽。</param>
    /// <param name="screenHeight">远程桌面高。</param>
    /// <param name="nowTicks">当前时刻（Environment.TickCount64）。</param>
    public bool OnFrame(IReadOnlyList<int[]> rects, int screenWidth, int screenHeight, long nowTicks)
    {
        if (!Dragging) return false;
        long screenArea = (long)screenWidth * screenHeight;

        // ⚠️ **全屏帧要跳过，而且不能改基准**（2026-12-25 实测踩到）：
        //   请求刷新后，服务端会回一个**整屏**的更新矩形。
        //   如果把它当成普通帧：
        //     · 判据：整屏盖住上一帧 → 覆盖率 100% → 不触发（看着没问题）；
        //     · 但**基准被换成整屏** → 之后每一帧的小矩形都跟整屏比，
        //       覆盖率接近 0 → 每帧都判成「跳位」→ 疯狂请求刷新。
        //   实际上整屏响应**已经修好了残留**（旧位置被正确内容覆盖），
        //   所以那一帧不该参与判定，基准也要保持刷新前的那一帧。
        if (IsFullScreen(rects, screenWidth, screenHeight)) return false;

        var prev = _prevBig;
        _prevBig = FilterBig(rects, screenArea);

        // 冷却期内：不判定、不请求，但**基准照常更新** ——
        // 否则冷却结束后的第一帧会拿「请求前的那一帧」当基准，间隔太久，
        // 覆盖率的含义就变了。
        bool inCooldown = _requested && (nowTicks - _lastRequestTicks) < CooldownMs;
        if (inCooldown) return false;
        if (prev.Count == 0) return false;   // 没有基准可比

        bool stale = _detector.LooksStale(prev, _prevBig, screenArea);
        if (!stale) return false;

        _requested = true;
        _lastRequestTicks = nowTicks;
        RequestCount++;
        return true;
    }

    /// <summary>
    /// 这一帧是不是「整屏」（服务端对全屏请求的响应）。
    /// </summary>
    private static bool IsFullScreen(IReadOnlyList<int[]> rects, int w, int h)
    {
        if (rects is null) return false;
        foreach (var r in rects)
        {
            if (r is null || r.Length < 4) continue;
            if (r[0] == 0 && r[1] == 0 && r[2] >= w && r[3] >= h) return true;
        }
        return false;
    }

    /// <summary>滤掉小矩形（与 GhostDetector 同一门槛）。</summary>
    private static List<int[]> FilterBig(IReadOnlyList<int[]> rects, long screenArea)
    {
        long limit = (long)(screenArea * 0.002);
        var result = new List<int[]>();
        if (rects is null) return result;
        foreach (var r in rects)
        {
            if (r is null || r.Length < 4) continue;
            long w = r[2], h = r[3];
            if (w <= 0 || h <= 0) continue;
            if (w * h >= limit) result.Add(r);
        }
        return result;
    }
}
