namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 断线自动重连的退避策略。
///
/// 逐条对照原版 <c>src/vncviewer/vncviewer.cxx</c> 第 182-184、225-232 行：
/// 最多 3 次，基准 2 秒，指数增长（2/4/8…），封顶 30 秒，
/// 每次再乘 0.8~1.2 的随机抖动，避免服务器重启时所有客户端同时冲击。
///
/// 纯计算，不睡眠、不联网，方便独立测试。
/// </summary>
internal sealed class ReconnectPolicy
{
    public const int MaxAttempts = 3;
    private const int BaseDelaySeconds = 2;
    private const int MaxDelaySeconds = 30;

    private readonly Random _random;
    private int _attempts;

    /// <param name="seed">测试用固定种子；生产传 null 拿默认随机源。</param>
    public ReconnectPolicy(int? seed = null) =>
        _random = seed is { } value ? new Random(value) : new Random();

    /// <summary>已经用掉的次数。</summary>
    public int Attempts => _attempts;

    /// <summary>还能不能再试。</summary>
    public bool CanRetry => _attempts < MaxAttempts;

    /// <summary>
    /// 取下一次的等待时间。调用一次算一次尝试，返回 null 表示次数用尽。
    /// 结果落在 [delay×0.8, delay×1.2]。
    /// </summary>
    public TimeSpan? NextDelay()
    {
        if (!CanRetry) return null;
        _attempts++;

        int delay = BaseDelaySeconds << (_attempts - 1);
        if (delay > MaxDelaySeconds) delay = MaxDelaySeconds;

        // 原版是 0.8 + (rand() % 401) / 1000.0，即 [0.8, 1.2]。
        double jitter = 0.8 + _random.Next(0, 401) / 1000.0;
        return TimeSpan.FromSeconds(delay * jitter);
    }

    /// <summary>用户手动重连或连接成功后复位，下一次断线重新从 2 秒开始。</summary>
    public void Reset() => _attempts = 0;

    /// <summary>
    /// 判断一条断线错误是否值得自动重连。
    ///
    /// 只有<strong>网络层</strong>的断线才值得重试（连接被重置、超时、
    /// 管道断开、流结束）。协议错误、认证失败、安全类型不匹配这类
    /// 「服务器本身就不支持我们」的错误，重试多少次结果都一样——
    /// 用户看到的只会是「连上 → 断 → 重连」的死循环，而不是可操作的提示。
    ///
    /// 之前这里不区分，任何 fatal 错误都重连，导致连到只提供私有安全类型
    /// 的服务器（如 Apple Remote Desktop 的 30-36）时无限重连。
    /// </summary>
    public static bool IsRetryable(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        var e = error.ToLowerInvariant();

        // 不可重试：协议 / 认证 / 安全类型 / 不支持——重试也是同样结果。
        // 这些关键词来自原生 reportError 和 CConnection 抛出的消息。
        string[] permanent =
        {
            "security",        // No matching security types
            "authentication",  // 认证失败
            "auth",            // auth_error / auth_cancelled
            "protocol",        // unknown protocol error / 协议损坏
            "unknown message", // Unknown message type N（服务器发私有扩展）
            "not supported",   // 不支持
            "unsupported",
            "certificate",     // 证书
            "hostkey",         // SSH 主机密钥
            "fingerprint",     // 指纹
            "证书",
            "不支持",
            "超出本程序支持",  // 远程桌面尺寸超上限（核心 VncSession.cxx）。
                               // 超尺寸重连还是超尺寸，重试没有意义。
                               // ⚠ 与核心错误文案同步改，否则失配。
            "pixelbuffer",     // 上游 ManagedPixelBuffer 同族：超尺寸在帧缓冲
                               // 分配层先拦下，实际透出的是这条英文。
                               // IsRetryable 前已 ToLowerInvariant，小写匹配。
            "exceeds supported size",  // 旧版核心第二道防线的英文原文
                                       // （VncSession.cxx copyToExternal），
                                       // 兼容还在跑的旧版核心。
        };
        foreach (var kw in permanent)
            if (e.Contains(kw, StringComparison.Ordinal)) return false;

        // 可重试：网络层断线。这里用「包含」而不是穷举，因为不同平台
        // 的 socket 错误文案不同；只要不是上面的永久错误，就当成网络抖动。
        string[] transient =
        {
            "end of stream",
            "connection reset",
            "connection closed",
            "connection aborted",
            "broken pipe",
            "timed out",
            "timeout",
            "网络",
        };
        foreach (var kw in transient)
            if (e.Contains(kw, StringComparison.Ordinal)) return true;

        // 兜底：未知错误按可重试处理（保守——宁可多试一次，也不吞掉
        // 本可恢复的瞬时故障）。永久错误已经在上面被拦掉了。
        return true;
    }
}
