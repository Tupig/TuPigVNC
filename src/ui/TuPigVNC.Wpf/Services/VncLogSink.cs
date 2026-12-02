namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 把原生核心（TuPigVNC.Core.dll）的 vlog 转发到 <see cref="RunLog"/>。
///
/// 为什么需要：核心的 vlog 是全局单例（core::LogWriter），默认没有
/// 绑定任何输出目标，所有日志调用都被直接丢弃。结果就是用户只能看到
/// 托管层的 RunLog——「连接成功」「RTT 不可用」「Unknown message type」
/// 这些最关键的协议日志一条都没有，出问题时根本无从排查。
///
/// 这个类在进程启动时调用一次 <see cref="Install"/>，把核心日志统一
/// 写进同一份 tuPigVNC-YYYYMMDD.log，用户给日志就有全部细节。
///
/// 注意：核心可能在任意内部线程上触发回调，<see cref="RunLog.Write"/>
/// 本身是线程安全的（内部加锁），不需要再切线程。
/// </summary>
internal static class VncLogSink
{
    /// <summary>
    /// 委托必须用静态字段持有强引用。若只写 <c>VncInterop.vnc_set_log_callback(
    /// new LogCallback(...), ...)</c>，托管 GC 回收这个临时委托后，核心
    /// 再回调就是野函数指针——直接崩溃。
    /// </summary>
    private static LogCallback? s_callback;

    private static int s_installed;

    /// <summary>挂上全局日志转发（幂等，重复调用无副作用）。</summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref s_installed, 1) != 0)
            return;

        s_callback = OnCoreLog;
        try
        {
            VncInterop.vnc_set_log_callback(s_callback, IntPtr.Zero);
            // 100 = DEBUG，把协议细节也记下来。排查问题最缺的就是这个。
            VncInterop.vnc_set_log_level(100);
        }
        catch (Exception ex)
        {
            // 挂不上日志不能影响主流程，但要留个痕迹。
            RunLog.Warn($"核心日志转发安装失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>核心日志回调：level 映射到 RunLog 的级别标签。</summary>
    private static void OnCoreLog(IntPtr ud, int level,
        string name, string message)
    {
        // 0=ERROR, 30=INFO, 100=DEBUG（LogWriter 约定）。
        string tag = level <= 0 ? "ERROR" : level <= 30 ? "INFO" : "DEBUG";
        RunLog.Write(tag, $"[{name}] {message}");
    }
}
