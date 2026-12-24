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

    /// <summary>保留最近多少天的日志。更早的自动删掉，避免无限增长。</summary>
    private const int RetainDays = 14;

    /// <summary>崩溃日志保留最近多少个。崩溃是按次写的（每次一个文件），
    /// 不像日常日志能按天算，所以按数量收；和日常日志用同一套清理时机。</summary>
    private const int RetainCrashLogs = 10;

    /// <summary>上次清理日期（yyyyMMdd），每天最多清理一次，不拖慢每次写日志。</summary>
    private static int _lastPruneDay;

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

    /// <summary>
    /// 把被控端的旧日志目录内容搬到当前日志目录，再清掉旧目录。
    ///
    /// <para>
    /// <b>为什么</b>（2026-12-24 用户拍板）：被控端日志目录换过位置，
    /// 同机散成三处——<c>{app}\logs</c>（客户端）、
    /// <c>{app}\bin\User\logs</c>（被控端旧行为）、
    /// <c>{app}\User\logs</c>（客户端搬 <c>bin\User</c> 时顺带带过来的）。
    /// 用户要求「日志都应该在 <c>{app}\logs</c> 目录下」，
    /// 且旧的都要「迁移后清理掉」。
    /// </para>
    ///
    /// <para>
    /// <b>为什么单独一个入口、而不是塞进 <see cref="Directory"/></b>：
    /// 目录解析那段在 <c>lock</c> 里，而搬文件可能耗时——在锁里做会
    /// 阻塞其它写日志的线程。迁移由启动流程（App.OnStartup）显式调用，
    /// 在锁外做。
    /// </para>
    ///
    /// <para>
    /// <b>为什么和被控端各做一遍</b>：服务可能先于客户端启动，
    /// 用户也可能只装被控端。两边都做是<b>幂等</b>的——谁先搬谁搬，
    /// 后来的看到源已空就不动。
    /// </para>
    ///
    /// 迁移失败静默——锦上添花，不能挡住程序启动。
    /// </summary>
    public static void MigrateLegacyServerLogs()
    {
        try
        {
            string targetDir = Directory;
            string root = AppPaths.RootDir;
            LegacyLogDirMigration.Result r = LegacyLogDirMigration.Migrate(root, targetDir, Warn);
            if (r.Moved > 0 || r.BakFiles > 0 || r.Failed > 0)
            {
                Write("INFO",
                    $"[logdir] 被控端历史日志迁移：搬走 {r.Moved} 个、改名保留 {r.BakFiles} 个、失败 {r.Failed} 个（目标 {targetDir}）");
            }
        }
        catch (Exception ex)
        {
            // 迁移失败绝不影响启动：日志写不进去顶多没日志，
            // 程序起不来就是彻底不能用。
            Write("WARN", $"[logdir] 被控端历史日志迁移异常：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool TryCreateWritable(string dir)
    {
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            // 试探写权限（Program Files 下普通用户没写权限）。
            //
            // 探针必须用**唯一名字**：多开实例同时启动时会并发探测同
            // 一个目录，固定名字会让 A 刚建的文件被 B 删掉，A 的
            // File.Delete 就抛异常 → 误判「目录不可写」→ 日志落到
            // %TEMP%，用户按预期去安装目录找日志却找不到。
            string probe = Path.Combine(dir, ".write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 每天首次写日志时清理超过 <see cref="RetainDays"/> 天的旧日志。
    ///
    /// 注释一直承诺「按天切、超过上限自动清旧」，但代码里从来没有
    /// 清理逻辑——长期运行会无限涨，最终把用户磁盘写满，而这恰恰是
    /// 最不该出问题的地方。清理失败静默（磁盘满/权限都不影响主流程）。
    /// </summary>
    private static void PruneOldLogs(string dir)
    {
        int today = int.Parse(DateTime.Now.ToString("yyyyMMdd"));
        if (_lastPruneDay == today) return;
        _lastPruneDay = today;

        try
        {
            var cutoff = DateTime.Now.Date.AddDays(-RetainDays);
            // 2026-12-18 之前文件名是「tuPigVNC-」（首字母小写），产品名却是
            // TuPigVNC。两代名字都要扫：只认新名的话，老机器上的旧日志
            // 永远匹配不到清理规则，会一直堆在磁盘上。
            foreach (string file in System.IO.Directory.EnumerateFiles(dir, "*.log"))
            {
                // 从文件名解析日期，不用 LastWriteTime——日志文件可能被
                // 备份工具改过时间戳，但文件名里的日期是写入时的真实日期。
                string name = Path.GetFileNameWithoutExtension(file);
                const string newPrefix = "TuPigVNC-";
                const string oldPrefix = "tuPigVNC-";
                string prefix;
                if (name.StartsWith(newPrefix, StringComparison.Ordinal))
                    prefix = newPrefix;
                else if (name.StartsWith(oldPrefix, StringComparison.Ordinal))
                    prefix = oldPrefix;
                else
                    continue;   // crash-*.log 等其它日志不在这里处理
                if (name.Length < prefix.Length + 8) continue;
                string stamp = name[prefix.Length..];
                if (!DateTime.TryParseExact(stamp, "yyyyMMdd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var date))
                    continue;
                if (date < cutoff) File.Delete(file);
            }

            // 崩溃日志（crash-yyyyMMdd-HHmmss-来源.log）按数量收：
            // 每次崩溃一个文件，攒多了同样会占满磁盘。文件名带完整时间，
            // 按名字降序保留最新的 N 个，其余的删掉。和日常日志共用
            // 每天一次的清理时机，不额外增加 IO。
            var crashes = System.IO.Directory.EnumerateFiles(dir, "crash-*.log")
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
                .Skip(RetainCrashLogs);
            foreach (string stale in crashes)
            {
                try { File.Delete(stale); } catch { /* 单个删不掉不影响其他 */ }
            }
        }
        catch
        {
            // 清理失败无所谓，下次再试。
        }
    }

    /// <summary>当前日志文件路径（按天切）。</summary>
    public static string LogFilePath =>
        Path.Combine(Directory, $"TuPigVNC-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>写一条日志。level 如 INFO/WARN/ERROR。写入失败静默。</summary>
    public static void Write(string level, string message)
    {
        try
        {
            lock (_lock)
            {
                string dir = Directory;
                PruneOldLogs(dir);
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(Path.Combine(dir, $"TuPigVNC-{DateTime.Now:yyyyMMdd}.log"),
                    line, Encoding.UTF8);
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
