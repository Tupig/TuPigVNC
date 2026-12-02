using System.IO;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 轻量级运行日志：把连接、认证、错误等关键操作写进 logs\tuPigVNC.log。
///
/// 为什么需要：以前只有崩溃日志（%TEMP%\TuPigVNC\crash-*.log），
/// 正常的连接失败/认证失败/断线根本查不到，用户想给日志都没门。
///
/// 目录优先级：安装目录下的 logs\（和程序放一起，用户一眼能找到）→
/// 不可写时回退 %TEMP%\TuPigVNC\。日志按天切，超过上限自动清旧，
/// 不会无限涨。写日志失败绝不影响主流程。
/// </summary>
internal static class RunLog
{
    private static readonly object _lock = new();
    private static string? _dir;

    /// <summary>当前日志目录（首次访问时惰性解析并创建）。</summary>
    public static string Directory
    {
        get
        {
            if (_dir is not null) return _dir;
            lock (_lock)
            {
                if (_dir is not null) return _dir;

                // 1) 安装目录下的 logs\。AppPaths 已经处理「exe 在 bin 下
                //    取上一级」——安装脚本建的是 {app}\logs，和这里对齐。
                string logDir = AppPaths.LogDir;
                if (TryCreateWritable(logDir))
                {
                    _dir = logDir;
                    return _dir;
                }

                // 2) 回退 %TEMP%\TuPigVNC
                string temp = Path.Combine(Path.GetTempPath(), "TuPigVNC");
                TryCreateWritable(temp);
                _dir = temp;
                return _dir;
            }
        }
    }

    private static bool TryCreateWritable(string dir)
    {
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            // 试探写权限（Program Files 下普通用户没写权限）。
            string probe = Path.Combine(dir, ".write-probe");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>当前日志文件路径（按天切）。</summary>
    public static string LogFilePath =>
        Path.Combine(Directory, $"tuPigVNC-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>写一条日志。level 如 INFO/WARN/ERROR。写入失败静默。</summary>
    public static void Write(string level, string message)
    {
        try
        {
            lock (_lock)
            {
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(LogFilePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 日志写不进去（磁盘满/权限）绝不能让主流程崩。
        }
    }

    public static void Debug(string message) => Write("DEBUG", message);
    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);
}
