using System;
using System.Collections.Generic;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 拖影诊断（2026-12-25 新增）：记录服务端每帧下发的**脏矩形序列**，
/// 用来判定「窗口拖动时的画面残留」是服务端漏发旧位置，还是客户端显示层的问题。
///
/// <para>
/// <b>要查的问题</b>：远程桌面拖动窗口时，画面上留着窗口上一位置的残影；
/// 拖动结束后残影自己消失。
/// </para>
///
/// <para>
/// <b>为什么客户端查不出</b>：客户端维护的是**完整桌面镜像**
/// （<c>internalFb_</c>），服务端下发什么矩形就解码什么矩形。
/// 窗口从 A 搬到 B 时，服务端若只下发 B 的矩形，A 处就仍是旧像素；
/// 客户端手上**没有 A 处该显示什么的任何信息**，自己补不出来。
/// → 必须看服务端实际下发了哪些矩形，才能定论。
/// </para>
///
/// <para>
/// <b>不变量（可判定）</b>：转储出来的每一帧矩形序列，
/// 必须与服务端那一帧实际下发的矩形**逐个对应**（个数与坐标一致）。
/// 若对不上，说明记录路径本身漏了信息 —— 这份转储就不可信，
/// 不能拿来判根因。
/// </para>
///
/// <para>
/// <b>不刷屏的做法</b>：只在**鼠标按住期间**记录帧序列，
/// 松开时转储**一条**汇总日志。一次拖动 = 一条日志。
/// 平时（没按住鼠标）不记录任何东西。
/// </para>
/// </summary>
internal sealed class DragGhostDiagnostics
{
    /// <summary>一次拖动最多保留多少帧的矩形序列（防止内存无限涨）。</summary>
    private const int MaxFrames = 400;

    /// <summary>单帧最多记录多少个矩形（超出的截断并标注）。</summary>
    private const int MaxRectsPerFrame = 64;

    /// <summary>当前是否处于「记录中」（鼠标按住期间）。</summary>
    private bool _recording;

    /// <summary>本次拖动记录的帧序列。</summary>
    private readonly List<FrameRecord> _frames = new();

    /// <summary>已转储过的拖动次数（防止同一会话反复转储刷屏）。</summary>
    private int _dumpedCount;

    /// <summary>一次拖动的上限次数；超过就不再转储（避免日志被刷爆）。</summary>
    private const int MaxDumps = 20;

    /// <summary>一帧的矩形记录。</summary>
    private readonly struct FrameRecord
    {
        public FrameRecord(int rectCount, int rectsTruncated, string rects)
        {
            RectCount = rectCount;
            RectsTruncated = rectsTruncated;
            Rects = rects;
        }

        /// <summary>该帧服务端下发的矩形个数。</summary>
        public int RectCount { get; }

        /// <summary>因超过 <see cref="MaxRectsPerFrame"/> 而被截断的矩形个数。</summary>
        public int RectsTruncated { get; }

        /// <summary>矩形坐标的紧凑表示，形如 "10,20,30x40;50,60,70x80"。</summary>
        public string Rects { get; }
    }

    /// <summary>鼠标按下：开始记录。</summary>
    public void BeginDrag()
    {
        _recording = true;
        _frames.Clear();
    }

    /// <summary>
    /// 记录一帧的脏矩形。必须在**核心线程回调帧更新**时调用。
    /// </summary>
    /// <param name="rects">本帧收到的矩形（坐标为远程桌面像素）。</param>
    public void RecordFrame(IReadOnlyList<int[]> rects)
    {
        if (!_recording) return;
        if (_frames.Count >= MaxFrames) return;

        var sb = new StringBuilder();
        int count = 0;
        int truncated = 0;
        foreach (var r in rects)
        {
            if (count >= MaxRectsPerFrame) { truncated++; continue; }
            if (count > 0) sb.Append(';');
            sb.Append(r[0]).Append(',').Append(r[1]).Append(',')
              .Append(r[2]).Append('x').Append(r[3]);
            count++;
        }
        _frames.Add(new FrameRecord(rects.Count, truncated, sb.ToString()));
    }

    /// <summary>
    /// 鼠标松开：结束记录。若记录到了东西，返回一条可写进日志的汇总文本；
    /// 没记录到则返回 null。
    /// </summary>
    public string? EndDrag()
    {
        _recording = false;
        if (_frames.Count == 0)
        {
            _frames.Clear();
            return null;
        }

        if (_dumpedCount >= MaxDumps)
        {
            _frames.Clear();
            return null;
        }
        _dumpedCount++;

        var sb = new StringBuilder();
        sb.Append("[拖影诊断] 一次拖动共 ").Append(_frames.Count).Append(" 帧；");
        sb.Append("各帧矩形（x,y,宽x高）：");
        for (int i = 0; i < _frames.Count; i++)
        {
            var f = _frames[i];
            sb.Append("\n  #").Append(i)
              .Append(" 矩形数=").Append(f.RectCount);
            if (f.RectsTruncated > 0) sb.Append("(截断").Append(f.RectsTruncated).Append(")");
            sb.Append(' ').Append(f.Rects);
        }
        _frames.Clear();
        return sb.ToString();
    }

    /// <summary>是否正在记录（供测试断言用）。</summary>
    internal bool IsRecording => _recording;

    /// <summary>已转储次数（供测试断言用）。</summary>
    internal int DumpedCount => _dumpedCount;
}
