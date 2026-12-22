namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 渲染调用的本地诊断。样本包含空转调用，并不代表实际显示帧率。
/// 输入和画面之间没有可验证的因果关联，因此不记录输入响应延迟。
/// </summary>
internal sealed class PerformanceDiagnostics
{
    private const int MaxSamples = 4096;
    private readonly object _lock = new();
    private readonly Queue<double> _renderMs = new();
    private readonly Queue<int> _rectCount = new();
    private readonly Queue<bool> _fullFrame = new();
    private long _renderCalls;

    // 不变量：每次调用只记录本次调用的耗时和矩形数；样本始终不超过上限。
    public void NoteFrameRendered(double renderMs, int rectCount, bool fullFrame)
    {
        lock (_lock)
        {
            _renderMs.Enqueue(renderMs);
            _rectCount.Enqueue(rectCount);
            _fullFrame.Enqueue(fullFrame);
            Trim(_renderMs);
            Trim(_rectCount);
            Trim(_fullFrame);
            _renderCalls++;
        }
    }

    private static void Trim<T>(Queue<T> queue)
    {
        while (queue.Count > MaxSamples) queue.Dequeue();
    }

    public Snapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new Snapshot(_renderCalls, Percentiles(_renderMs),
                Percentiles(_rectCount.Select(x => (double)x)),
                _fullFrame.Count(x => x), _fullFrame.Count);
        }
    }

    private static PercentileSet Percentiles(IEnumerable<double> samples)
    {
        var list = samples.ToList();
        if (list.Count == 0) return new PercentileSet(0, 0, 0, 0, 0);
        list.Sort();
        return new PercentileSet(list[list.Count / 2],
            list[Math.Min(list.Count - 1, (int)(list.Count * 0.95))],
            list[^1], list.Count, list[0]);
    }

    // Min 的用途：验证环形缓冲封顶后保留的是「最新」样本（判别 I-2b）。
    internal readonly record struct PercentileSet(
        double P50, double P95, double Max, int Count, double Min)
    {
        public override string ToString() =>
            Count == 0 ? "—" : $"P50={P50:0.##} P95={P95:0.##} max={Max:0.##} (n={Count})";
    }

    internal readonly record struct Snapshot(long RenderCallsTotal, PercentileSet RenderMs,
        PercentileSet RectCount, int FullFrameSamples, int SampleCount)
    {
        public string ToLogLine() =>
            $"RenderCall.DurationMs[{RenderMs}] " +
            $"RenderCall.DirtyRects[{RectCount}] " +
            $"RenderCall.FullFrameSamples[{FullFrameSamples}/{SampleCount}] " +
            $"InputResponseLatency[unavailable: no causal correlation] " +
            $"RenderCallsTotal[{RenderCallsTotal}]";
    }
}
