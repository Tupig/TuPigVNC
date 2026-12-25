using System;
using System.Collections.Generic;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 拖影兜底的**判据**：判断「服务端这一帧的更新区域没有覆盖上一帧更新过的区域」
/// —— 也就是旧位置上留着的还是上一帧的像素（画面残留）。
///
/// <para>
/// <b>要解决的问题</b>：远程桌面拖动窗口时，服务端只下发窗口**新位置**的矩形，
/// 旧位置露出的底色不下发 → 客户端位图上旧位置留着上一帧的窗口像素 → 拖影。
/// 客户端手上没有「旧位置该显示什么」的信息（底色是什么只有服务端知道），
/// 所以只能靠**请求服务端重发**来消除。
/// </para>
///
/// <para>
/// <b>为什么用「并集覆盖率」而不是「两两最大重叠」</b>（2026-12-25 实测 + 独立审查）：
/// <list type="bullet">
/// <item>两两最大重叠：同一区域被拆成 2~3 块下发时，每块与上一帧的最大重叠
///       只有 33%~50% → 会被误判成「跳位」→ 白白请求全屏刷新。</item>
/// <item>并集覆盖率：这几块**合起来**盖住了上一帧的区域 → 覆盖率接近 100%
///       → 不触发。分块更新是正常的，不该触发。</item>
/// </list>
/// </para>
///
/// <para>
/// <b>判据</b>：取本帧与上一帧的矩形，各自滤掉**小矩形**后，
/// 求「本帧并集覆盖了上一帧并集的多少」。低于阈值 → 判定「旧位置没被覆盖」。
/// </para>
///
/// <para>
/// <b>不变量（可判定）</b>：对任意两组矩形 A、B，
/// 判定结果只取决于它们的**并集**的交集面积占比，与 A、B 内部如何分块无关。
/// → 这条是判据正确性的核心：分块更新不该被误判成跳位。
/// </para>
///
/// <para>
/// <b>为什么必须滤掉小矩形</b>：服务端会把**鼠标光标的形状**画进桌面像素
/// （macOS 屏幕共享不支持 TigerVNC 的本地光标扩展），实测每帧都有一个
/// `2098,0,32x31` 的小矩形，位置几乎不变。它与窗口矩形**不重叠**，
/// 参与计算会把覆盖率算低 → 每帧都误判成「跳位」→ 疯狂请求刷新。
/// </para>
///
/// <para>
/// <b>阈值的取值边界</b>（都是实测推出来的，不是拍脑袋）：
/// <list type="bullet">
/// <item>小矩形门槛用「屏面积百分比」而不是固定像素数：多屏拼接
///       （7680×4320）时 1% 是 331,776 像素，一个 500×400 的正常窗口
///       （200,000 像素）会被误杀 → 窗口被当成小矩形滤掉 → 判据失效。
///       所以门槛必须**跟着屏面积走**，且比例要小到不误杀正常窗口。</item>
/// <item>覆盖阈值 50%：实测拖动时覆盖率落在 0%~10%，
///       而相邻帧正常重叠时是 70%~100% → 50% 在中间，分得开。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class GhostDetector
{
    /// <summary>
    /// 小矩形门槛占屏面积的比例。
    /// 1% 在多屏（7680×4320 → 331,776 像素）下会误杀 500×400 的窗口，
    /// 所以压到 0.2%（多屏下 66,355 像素，500×400 的窗口仍保留）。
    /// 实测光标是 34×32 = 1,088 像素（远小于门槛），仍然会被滤掉。
    /// </summary>
    private const double SmallRectScreenRatio = 0.002;

    /// <summary>覆盖率低于此值 → 判定「旧位置没被覆盖」。</summary>
    private const double CoverageThreshold = 0.5;

    /// <summary>
    /// 判定一次：<paramref name="prev"/> 是上一帧的矩形，
    /// <paramref name="cur"/> 是本帧的矩形。
    /// </summary>
    /// <param name="prev">上一帧矩形（远程桌面像素坐标）。</param>
    /// <param name="cur">本帧矩形（远程桌面像素坐标）。</param>
    /// <param name="screenArea">远程桌面的总面积（像素²），用来定小矩形门槛。</param>
    /// <returns>true = 判定「旧位置没被覆盖」，需要请求服务端重发。</returns>
    public bool LooksStale(IReadOnlyList<int[]> prev, IReadOnlyList<int[]> cur, long screenArea)
    {
        if (screenArea <= 0) return false;
        var prevBig = FilterBig(prev, screenArea);
        var curBig = FilterBig(cur, screenArea);
        // 上一帧没有大矩形 → 没有「可能残留的旧像素」，无从判断。
        if (prevBig.Count == 0) return false;
        // 本帧没有大矩形 → 本帧没有任何大块更新。
        //   此时**不能**判定有残留：上一帧的大块还完整地、正确地留在屏幕上
        //   （窗口没挪走，只是光标那种小东西在动）。
        //   只有「本帧有大块、但没盖住上一帧的大块」才是残留。
        //   ⚠️ 之前这里 return true，会把「窗口没动、只有光标在动」误判成残留
        //   → 每帧都请求刷新（属性测试抓到过）。
        if (curBig.Count == 0) return false;

        long prevArea = UnionArea(prevBig);
        if (prevArea <= 0) return false;
        long covered = IntersectUnionArea(prevBig, curBig);
        double rate = (double)covered / prevArea;
        return rate < CoverageThreshold;
    }

    /// <summary>滤掉小矩形（光标、图标、状态条之类）。</summary>
    private static List<int[]> FilterBig(IReadOnlyList<int[]> rects, long screenArea)
    {
        long limit = (long)(screenArea * SmallRectScreenRatio);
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

    /// <summary>一组矩形的**并集**面积（扫描线精确算法）。</summary>
    internal static long UnionArea(List<int[]> rects)
    {
        if (rects.Count == 0) return 0;
        var ys = new List<int>();
        foreach (var r in rects)
        {
            ys.Add(r[1]);
            ys.Add(r[1] + r[3]);
        }
        ys.Sort();
        long total = 0;
        for (int i = 0; i + 1 < ys.Count; i++)
        {
            int y0 = ys[i], y1 = ys[i + 1];
            if (y1 <= y0) continue;
            var xs = new List<int[]>();
            foreach (var r in rects)
            {
                if (r[1] <= y0 && r[1] + r[3] >= y1) xs.Add(new[] { r[0], r[0] + r[2] });
            }
            if (xs.Count == 0) continue;
            xs.Sort((a, b) => a[0].CompareTo(b[0]));
            int cur = xs[0][0], start = xs[0][1];
            long cov = 0;
            for (int k = 1; k < xs.Count; k++)
            {
                if (xs[k][0] > start)
                {
                    cov += start - cur;
                    cur = xs[k][0];
                    start = xs[k][1];
                }
                else if (xs[k][1] > start) start = xs[k][1];
            }
            cov += start - cur;
            total += cov * (y1 - y0);
        }
        return total;
    }

    /// <summary>A 的并集与 B 的并集的**交集**面积（扫描线）。</summary>
    internal static long IntersectUnionArea(List<int[]> a, List<int[]> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var ys = new List<int>();
        foreach (var r in a) { ys.Add(r[1]); ys.Add(r[1] + r[3]); }
        foreach (var r in b) { ys.Add(r[1]); ys.Add(r[1] + r[3]); }
        ys.Sort();
        long total = 0;
        for (int i = 0; i + 1 < ys.Count; i++)
        {
            int y0 = ys[i], y1 = ys[i + 1];
            if (y1 <= y0) continue;
            var segA = SpansAt(a, y0, y1);
            if (segA.Count == 0) continue;
            var segB = SpansAt(b, y0, y1);
            if (segB.Count == 0) continue;
            foreach (var s1 in segA)
            {
                foreach (var s2 in segB)
                {
                    int lo = Math.Max(s1[0], s2[0]);
                    int hi = Math.Min(s1[1], s2[1]);
                    if (hi > lo) total += (long)(hi - lo) * (y1 - y0);
                }
            }
        }
        return total;
    }

    /// <summary>一组矩形在纵向区间 [y0,y1) 内的横向覆盖段（已合并）。</summary>
    private static List<int[]> SpansAt(List<int[]> rects, int y0, int y1)
    {
        var xs = new List<int[]>();
        foreach (var r in rects)
        {
            if (r[1] <= y0 && r[1] + r[3] >= y1) xs.Add(new[] { r[0], r[0] + r[2] });
        }
        if (xs.Count == 0) return xs;
        xs.Sort((a, b) => a[0].CompareTo(b[0]));
        var merged = new List<int[]>();
        int cur = xs[0][0], start = xs[0][1];
        for (int k = 1; k < xs.Count; k++)
        {
            if (xs[k][0] > start)
            {
                merged.Add(new[] { cur, start });
                cur = xs[k][0];
                start = xs[k][1];
            }
            else if (xs[k][1] > start) start = xs[k][1];
        }
        merged.Add(new[] { cur, start });
        return merged;
    }
}
