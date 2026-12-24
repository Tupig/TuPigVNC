using System.IO;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 被控端日志目录的历史迁移：把旧位置的日志搬到 <c>{app}\logs</c>，再清掉旧目录。
/// </summary>
/// <para>
/// <b>背景（2026-12-24）</b>：被控端的日志目录换过位置，同一台机器上会散成三处：
/// <list type="bullet">
///   <item><c>{app}\logs</c> —— 客户端日志（一直是这里）</item>
///   <item><c>{app}\bin\User\logs</c> —— 被控端旧行为（exe 同级 + User）</item>
///   <item><c>{app}\User\logs</c> —— 客户端把旧版 <c>{app}\bin\User</c> 整个搬回
///     <c>{app}\User</c> 时顺带搬走的被控端历史日志</item>
/// </list>
/// 用户拍板：「日志都应该在 <c>{app}\logs</c> 目录下」，且
/// 「已安装目录上已经有 <c>{app}\User\logs</c> 和 <c>{app}\bin\User\logs</c> 的，
/// 都应该迁移到 <c>{app}\logs</c> 后清理掉」。
/// </para>
///
/// <para>
/// <b>为什么客户端也要做</b>：被控端（core 层）启动时也会做同一件事，
/// 但服务可能先于客户端启动、或用户只装了被控端。两边都做是
/// <b>幂等</b>的——谁先搬谁搬，后来的看到源已空就不动。
/// </para>
///
/// <para>
/// <b>安全模型</b>：沿用 <see cref="LegacyBinUserMigration"/> 的做法——
/// 只搬<b>普通文件</b>（子目录、链接、联接都跳过），
/// 目标已有同名时把<b>源</b>改名成 <c>.bak</c>（绝不覆盖目标：
/// 目标里的可能是用户正在看的新日志，覆盖它等于丢现场），
/// 逐文件容错（一个失败不中断整批），搬空后源目录空了才删。
/// </para>
/// </summary>
internal static class LegacyLogDirMigration
{
    /// <summary>迁移结果，供调用方记录与测试断言。</summary>
    internal readonly record struct Result(
        bool SourceExists,
        int Moved,
        int BakFiles,
        int Failed,
        int RemovedDirs,
        int KeptDirs);

    /// <summary>
    /// 旧日志目录（相对 <paramref name="root"/> 的相对路径）。
    ///
    /// 纯路径计算，不碰文件系统——供测试直接断言。
    /// </summary>
    internal static IReadOnlyList<string> LegacyDirsRelative => new[]
    {
        Path.Combine("User", "logs"),
        Path.Combine("bin", "User", "logs"),
    };

    /// <summary>
    /// 把所有旧日志目录里的文件搬到 <paramref name="targetDir"/>。
    /// </summary>
    /// <param name="root">应用根目录（<c>{app}</c>）。</param>
    /// <param name="targetDir">目标目录（<c>{app}\logs</c>）。</param>
    /// <param name="onWarning">
    /// 警告回调。<b>没有默认值</b>——调用方必须显式给。
    ///
    /// 为什么不给默认的 <see cref="RunLog.Warn"/>：那会让本类**硬依赖**
    /// RunLog，而 RunLog 有静态初始化副作用（首次访问会解析真实安装
    /// 目录并写日志）。测试链接本类时若连带 RunLog，会在测试进程里
    /// 触碰宿主真实目录——那正是当初 UserDataDir 要防的越界。
    /// 生产调用方（RunLog.MigrateLegacyServerLogs）自己传 RunLog.Warn，
    /// 依赖关系留在调用方，方向才是对的。
    /// </param>
    internal static Result Migrate(
        string root,
        string targetDir,
        Action<string> onWarning)
    {
        var warnings = new List<string>();

        Result Fail() => new(false, 0, 0, 0, 0, 0);

        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(targetDir))
        {
            Emit(warnings, onWarning);
            return Fail();
        }

        bool anySource = false;
        int moved = 0, bak = 0, failed = 0, removed = 0, kept = 0;

        foreach (string rel in LegacyDirsRelative)
        {
            string source = Path.Combine(root, rel);
            Result one = MigrateOne(source, targetDir, warnings);
            anySource = anySource || one.SourceExists;
            moved += one.Moved;
            bak += one.BakFiles;
            failed += one.Failed;
            removed += one.RemovedDirs;
            kept += one.KeptDirs;
        }

        Emit(warnings, onWarning);
        // ⚠️ SourceExists 必须是 anySource，不是硬编码 true：
        // 两个旧目录都不存在时（如全新安装），应为 false——
        // 调用方靠它判断「有没有东西可搬」。
        return new(anySource, moved, bak, failed, removed, kept);
    }

    /// <summary>迁移单个源目录。</summary>
    private static Result MigrateOne(
        string sourceDir,
        string targetDir,
        List<string> warnings)
    {
        bool sourceExists = false;
        int moved = 0, bak = 0, failed = 0;

        try
        {
            if (!Directory.Exists(sourceDir))
                return new(false, 0, 0, 0, 0, 0);
            sourceExists = true;

            Directory.CreateDirectory(targetDir);

            // 先把条目快照出来，再逐个搬——避免搬的过程中目录被改动。
            FileInfo[] entries;
            try
            {
                entries = new DirectoryInfo(sourceDir).GetFiles();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"[logdir] 无法枚举源目录 {sourceDir}：{ex.Message}");
                return new(true, 0, 0, 1, 0, 1);
            }

            foreach (FileInfo entry in entries)
            {
                // 只搬普通文件：子目录不在 GetFiles() 结果里（它只返回文件），
                // 但重解析点要显式排除——跟着它搬会搬到链接目标里去。
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    failed++;
                    warnings.Add($"[logdir] 是链接/联接，跳过：{entry.FullName}");
                    continue;
                }

                string target = Path.Combine(targetDir, entry.Name);

                try
                {
                    // 同名不覆盖：目标已有 → 源改名成 .bak（编号递增）。
                    if (File.Exists(target))
                    {
                        if (MoveToBak(entry.FullName, target, warnings))
                            bak++;
                        else
                            failed++;
                        continue;
                    }

                    File.Move(entry.FullName, target);
                    moved++;
                }
                catch (IOException ex)
                {
                    // 单个失败不中断整批（其余文件继续搬）。
                    failed++;
                    warnings.Add(
                        $"[logdir] 迁移 {entry.Name} 失败：{ex.GetType().Name}(0x{ex.HResult:X8}): {ex.Message}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    failed++;
                    warnings.Add(
                        $"[logdir] 无权迁移 {entry.Name}：{ex.GetType().Name}(0x{ex.HResult:X8}): {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"[logdir] 迁移 {sourceDir} 失败：{ex.Message}");
            return new(sourceExists, moved, bak, failed + 1, 0, 1);
        }

        // 搬空后源目录空了才删；删不掉（还非空 / 没权限）就保留。
        int removed = 0, kept = 0;
        try
        {
            if (Directory.Exists(sourceDir) && !Directory.EnumerateFileSystemEntries(sourceDir).Any())
            {
                Directory.Delete(sourceDir, recursive: false);
                removed++;
            }
            else if (Directory.Exists(sourceDir))
            {
                kept++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            kept++;
            warnings.Add($"[logdir] 保留源目录 {sourceDir}：{ex.Message}");
        }

        return new(sourceExists, moved, bak, failed, removed, kept);
    }

    /// <summary>
    /// 把源文件改名成目标位置的 <c>.bak</c>（编号递增直到不冲突）。
    /// 返回是否成功。
    /// </summary>
    private static bool MoveToBak(string sourceFile, string target, List<string> warnings)
    {
        for (int n = 0; n < 1000; n++)
        {
            string candidate = n == 0
                ? target + ".bak"
                : $"{target}.{n}.bak";
            if (File.Exists(candidate)) continue;
            try
            {
                File.Move(sourceFile, candidate);
                return true;
            }
            catch (IOException ex)
            {
                warnings.Add($"[logdir] 改名 .bak 失败：{ex.Message}");
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                warnings.Add($"[logdir] 无权改名 .bak：{ex.Message}");
                return false;
            }
        }
        warnings.Add($"[logdir] .bak 编号用尽，保留源文件：{sourceFile}");
        return false;
    }

    private static void Emit(List<string> warnings, Action<string> onWarning)
    {
        foreach (string w in warnings)
        {
            try
            {
                onWarning(w);
            }
            catch
            {
                // 记日志失败绝不影响迁移主流程。
            }
        }
    }
}
