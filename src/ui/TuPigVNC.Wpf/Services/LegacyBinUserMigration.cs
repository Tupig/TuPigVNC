using System.IO;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 旧版本把数据写到 <c>{app}\bin\User</c>，升级后要把整个目录并回
/// <c>{app}\User</c> 的迁移核心。
///
/// <para>
/// **为什么单独一个类**：生产入口 <see cref="HistoryStore"/> 的
/// <c>HistoryFilePath</c> 是静态属性初始化器，类型一旦被触碰就会在
/// 真实的 <c>AppContext.BaseDirectory</c> 上跑一遍迁移。测试要验迁移逻辑
/// 又不能碰真实目录，所以把核心抽到这里——**无静态副作用**、路径全靠参数
/// 注入。生产入口调的**就是这个方法**，测试测的也是它，不是抄本。
/// </para>
///
/// <para>
/// **冲突策略**：新位置是程序当前在用的，旧位置只是历史遗留，不能反过来
/// 覆盖。所以同名时旧份**改名留 <c>.bak</c>**（不是删掉）——用户升级后
/// 还能找回旧数据。备份号被占就试下一个编号。
/// </para>
///
/// <para>
/// **失败策略**：单个文件搬失败只跳过它、继续搬后面的，绝不因为一个文件
/// 被占用就让整棵树停在中途。清理只删**空目录**，非空的一律保留。
/// </para>
///
/// <para>
/// **隔离边界（不能宣称的）**：只防「枚举时已存在的链接 / 联接」和普通
/// TOCTOU（枚举前判、下钻前判、建后复核）。**不保证**「检查之后、使用之前」
/// 路径被并发替换成链接——那需要 <c>FILE_FLAG_OPEN_REPARSE_POINT</c> 级
/// 句柄，本类不做。也**不保证** <c>File.Move</c> 通用原子：同卷
/// <c>MoveFileExW</c> 原子，跨卷是复制+删源、非原子。
/// </para>
/// </summary>
internal static class LegacyBinUserMigration
{
    /// <summary>备份编号尝试上限。测试可注入更小值验「只试约定次数」。</summary>
    internal const int DefaultMaxBakAttempts = 1000;

    // 实测（logs/historystore-bak-probe/hresult-measured.md，本机 Win11 NTFS）：
    //   · 普通文件同名 / 备份候选同名 / 同名是目录 —— 全部 0x800700B7 (183)
    //   · 0x80070050 (80 ERROR_FILE_EXISTS) 本机未观测到
    // 仍保留 80：SMB / 其它文件系统可能抛它。**但码值单独不能裁决**——
    // 同名目录抛的也是 183，必须再确认候选路径是普通文件（见 IsConfirmedFileAlreadyExists）。
    private const int ErrorFileExists = unchecked((int)0x80070050);    // 80
    private const int ErrorAlreadyExists = unchecked((int)0x800700B7); // 183

    /// <summary>迁移结果，供测试断言与调用方记录。</summary>
    internal readonly record struct MigrationResult(
        bool LegacyDirExists,
        int MovedFiles,
        int BakFiles,
        int FailedFiles,
        int RemovedDirs,
        int KeptDirs);

    /// <summary>
    /// 把 <paramref name="userDir"/> 的兄弟目录 <c>bin\User</c> 并回
    /// <paramref name="userDir"/>。
    /// </summary>
    /// <param name="userDir">新位置（<c>{app}\User</c> 的绝对路径）。</param>
    /// <param name="maxBakAttempts">.bak 编号尝试上限（测试注入小值）。</param>
    /// <param name="onWarning">
    /// 警告回调。默认 <see cref="RunLog.Warn"/>；测试传收集器，
    /// **避免触碰 RunLog 的静态初始化**（那会去解析真实安装目录）。
    /// </param>
    internal static MigrationResult Migrate(
        string userDir,
        int maxBakAttempts = DefaultMaxBakAttempts,
        Action<string>? onWarning = null)
    {
        var warnings = new List<string>();

        MigrationResult Fail() => new(false, 0, 0, 0, 0, 0);

        if (string.IsNullOrEmpty(userDir))
        {
            Emit(warnings, onWarning);
            return Fail();
        }

        string? root = Path.GetDirectoryName(userDir);
        if (string.IsNullOrEmpty(root))
        {
            Emit(warnings, onWarning);
            return Fail();
        }

        string legacyDir = Path.Combine(root, "bin", "User");

        // 保留原有「源目标相等」挡板：绿色版 exe 就在根下，没有 bin 层级，
        // 搬它纯属白跑（而且会把 User 当成自己的旧位置）。
        // ⚠️ 这只是**静态路径拼写检查**，不是并发保证。
        if (string.Equals(
                Path.GetFullPath(legacyDir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(userDir).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            Emit(warnings, onWarning);
            return Fail();
        }

        // 可信起点：从 root 逐段验证到 legacyDir（含 bin 祖先）。
        // 任一段是链接 / 取属性失败 -> 旧路径不可信，整批不搬。
        if (!TryResolveTrustedPath(root, legacyDir, warnings, out _))
        {
            Emit(warnings, onWarning);
            return Fail();
        }

        if (!Directory.Exists(legacyDir))
        {
            Emit(warnings, onWarning);
            return Fail();
        }

        int moved = 0, bak = 0, failed = 0;

        // 逐层枚举（不用 RecurseSubdirectories：那会先递归进子目录再返回，
        // 遇到联接已经走进去了）。
        foreach (string legacyFile in EnumerateFilesSafe(root, legacyDir, warnings))
        {
            string relative = Path.GetRelativePath(legacyDir, legacyFile);
            string targetFile = Path.Combine(userDir, relative);

            try
            {
                string? targetParent = Path.GetDirectoryName(targetFile);
                if (targetParent is null || !TryEnsureSafeDir(root, targetParent, warnings))
                {
                    // 目标父目录不可信（含链接 / 权限）-> 跳过，**留源**
                    failed++;
                    warnings.Add($"[history] 跳过 {relative}：目标父目录不可信（含链接/权限）");
                    continue;
                }

                // 普通目标：无覆盖搬。
                // 「目标是否已存在」由 File.Move 的结果裁决，不靠 File.Exists 判先后
                // （那有 TOCTOU 窗口）。
                try
                {
                    File.Move(legacyFile, targetFile);
                    moved++;
                    continue;
                }
                catch (IOException ex) when (IsConfirmedFileAlreadyExists(ex, targetFile))
                {
                    // 仅「已确认是普通文件同名」才转 .bak；
                    // 同名目录 / 共用码 / 类型不明 -> 落到下面的 .bak 循环外，
                    // 由 MoveToBak 再抛 -> 外层 catch -> 留源。
                }

                // 转 .bak：编号循环，只被「已确认普通文件同名」驱动。
                MoveToBak(legacyFile, targetFile, maxBakAttempts);
                bak++;
            }
            catch (IOException ex)
            {
                // 预期：共享占用 / 意外 I/O。单文件失败**不中断整树**。
                failed++;
                warnings.Add(
                    $"[history] 迁移 {relative} 失败：{ex.GetType().Name}(0x{ex.HResult:X8}): {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                // 预期：权限。同样只跳过本文件。
                failed++;
                warnings.Add(
                    $"[history] 无权迁移 {relative}：{ex.GetType().Name}(0x{ex.HResult:X8}): {ex.Message}");
            }
            // 其它异常（如 ArgumentException 路径非法）照常冒出——
            // 那是编程错误，不是「文件被占用」这类可预期失败，不能吞。
        }

        // 自底向上只删空目录。非空 / 权限 / 意外 I/O 都记原因并保留。
        int removed = 0, kept = 0;
        DeleteEmptyDirsBottomUp(root, legacyDir, warnings, ref removed, ref kept);

        Emit(warnings, onWarning);
        return new MigrationResult(true, moved, bak, failed, removed, kept);
    }

    // ==================== 枚举 ====================

    /// <summary>
    /// 逐层枚举 <paramref name="legacyDir"/> 下的所有**普通文件**绝对路径。
    /// 跳过链接 / 联接（含祖先联接）。返回**急切列表**——所有枚举异常
    /// 在搬任何文件之前就处理完，不会出现「搬了一半才发现枚举失败」。
    /// </summary>
    private static List<string> EnumerateFilesSafe(
        string trustedRoot, string legacyDir, List<string> warnings)
    {
        var files = new List<string>();

        if (!TryResolveTrustedPath(trustedRoot, legacyDir, warnings, out _))
            return files;

        var stack = new Stack<string>();
        stack.Push(legacyDir);

        while (stack.Count > 0)
        {
            string dir = stack.Pop();

            // 出栈后、进入前**重新确认**不是链接——防「入栈之后被并发替换」。
            FileAttributes dirAttr;
            try
            {
                dirAttr = File.GetAttributes(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"[history] 跳过目录 {dir}：{Describe(ex)}");
                continue;
            }

            if ((dirAttr & FileAttributes.Directory) == 0) continue;
            if ((dirAttr & FileAttributes.ReparsePoint) != 0) continue;

            // 单层快照：先整体取出本目录条目，包住「迭代本身」的异常。
            List<string> entries;
            try
            {
                entries = new List<string>(Directory.EnumerateFileSystemEntries(dir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"[history] 跳过无法枚举的目录 {dir}：{Describe(ex)}");
                continue;
            }

            foreach (string e in entries)
            {
                // 包住「逐项取属性」的异常。
                FileAttributes attr;
                try
                {
                    attr = File.GetAttributes(e);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warnings.Add($"[history] 跳过无法取属性的项 {e}：{Describe(ex)}");
                    continue;
                }

                if ((attr & FileAttributes.ReparsePoint) != 0) continue; // 链接：跳过，不动目标
                if ((attr & FileAttributes.Directory) != 0) stack.Push(e); // 普通目录才下钻
                else files.Add(e);
            }
        }

        return files;
    }

    /// <summary>
    /// 收集 <paramref name="legacyDir"/> 及其下所有**普通目录**，按深度倒序
    /// （子先于父）返回。
    ///
    /// 返回急切列表而不是迭代器：迭代器里 `yield break` 之后不能再
    /// `return 序列`（C# 语法错误）。
    /// </summary>
    private static List<string> EnumerateDirsBottomUp(
        string trustedRoot, string legacyDir, List<string> warnings)
    {
        var dirs = new List<(string Path, int Depth)>();

        if (!TryResolveTrustedPath(trustedRoot, legacyDir, warnings, out _))
            return new List<string>();

        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((legacyDir, 0));

        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();

            FileAttributes dirAttr;
            try
            {
                dirAttr = File.GetAttributes(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"[history] 跳过目录 {dir}：{Describe(ex)}");
                continue;
            }

            if ((dirAttr & FileAttributes.Directory) == 0) continue;
            if ((dirAttr & FileAttributes.ReparsePoint) != 0) continue;

            // 根目录也进列表——清理循环里只删一次，不会「循环内 + 循环外」重复删。
            dirs.Add((dir, depth));

            List<string> entries;
            try
            {
                entries = new List<string>(Directory.EnumerateFileSystemEntries(dir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"[history] 跳过目录 {dir}：{Describe(ex)}");
                continue;
            }

            foreach (string e in entries)
            {
                FileAttributes attr;
                try
                {
                    attr = File.GetAttributes(e);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warnings.Add($"[history] 跳过 {e}：{Describe(ex)}");
                    continue;
                }

                if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                if ((attr & FileAttributes.Directory) != 0) stack.Push((e, depth + 1));
            }
        }

        return dirs
            .OrderByDescending(d => d.Depth)
            .Select(d => d.Path)
            .ToList();
    }

    // ==================== 路径可信检查 ====================

    /// <summary>
    /// 从 <paramref name="trustedRoot"/> 逐段走到 <paramref name="target"/>，
    /// 任一路径段是重解析点 / 取属性失败 / 越出根 -> 返回 false。
    ///
    /// 不存在的段不算失败——留给调用方 <see cref="TryEnsureSafeDir"/> 去建，
    /// 建完再复核。
    /// </summary>
    private static bool TryResolveTrustedPath(
        string trustedRoot, string target, List<string> warnings, out string resolved)
    {
        resolved = trustedRoot;

        try
        {
            // 根本身先判（根也必须是普通目录）。
            if ((File.GetAttributes(trustedRoot) & FileAttributes.ReparsePoint) != 0)
            {
                warnings.Add($"[history] 可信根是链接：{trustedRoot}");
                return false;
            }

            string rel = Path.GetRelativePath(trustedRoot, target);
            if (rel == ".") return true; // 同一路径

            string cur = trustedRoot;
            foreach (string seg in rel.Split(
                         Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == "..")
                {
                    warnings.Add($"[history] 路径越出可信根：{target}");
                    return false;
                }

                cur = Path.Combine(cur, seg);
                if (Directory.Exists(cur) || File.Exists(cur))
                {
                    if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                    {
                        warnings.Add($"[history] 路径段是链接：{cur}");
                        return false;
                    }
                }
                // 不存在的段：留给 TryEnsureSafeDir 创建，建后复核。
            }

            resolved = cur;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"[history] 路径不可信 {target}：{Describe(ex)}");
            return false;
        }
    }

    /// <summary>
    /// 确保 <paramref name="targetDir"/> 存在且从 <paramref name="trustedRoot"/>
    /// 到它的**每一段**都不是链接。
    ///
    /// 关键：**从外部可信根起算**，不是拿目标根自己当起点（那等于没检查）。
    /// 新建的目录要**建后复核**，缩小「建完被并发替换成链接」的窗口。
    /// </summary>
    private static bool TryEnsureSafeDir(
        string trustedRoot, string targetDir, List<string> warnings)
    {
        if (!TryResolveTrustedPath(trustedRoot, trustedRoot, warnings, out _))
            return false;

        string rel = Path.GetRelativePath(trustedRoot, targetDir);
        if (rel == ".") return true;

        string cur = trustedRoot;
        foreach (string seg in rel.Split(
                     Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == "..")
            {
                warnings.Add($"[history] 目标越出根目录：{targetDir}");
                return false;
            }

            cur = Path.Combine(cur, seg);
            try
            {
                if (Directory.Exists(cur))
                {
                    if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                    {
                        warnings.Add($"[history] 目标父目录是链接：{cur}");
                        return false;
                    }
                }
                else
                {
                    Directory.CreateDirectory(cur);
                    // 新建后复核（竞争窗口）。
                    if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                    {
                        warnings.Add($"[history] 新建目标目录后又成链接：{cur}");
                        return false;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"[history] 目标目录不可信 {cur}：{Describe(ex)}");
                return false;
            }
        }

        return true;
    }

    // ==================== .bak 命名 ====================

    /// <summary>
    /// 把 <paramref name="legacyFile"/> 搬成 <paramref name="targetFile"/> 的
    /// 同相对路径 <c>.bak</c>，编号被占就试下一个。
    ///
    /// 只被「已确认是普通文件同名」驱动——同名目录不走到这里。
    /// 编号耗尽抛 <see cref="IOException"/>，由调用方的 per-file catch 接住留源。
    /// </summary>
    private static void MoveToBak(string legacyFile, string targetFile, int maxAttempts)
    {
        if (maxAttempts <= 0)
            throw new IOException($".bak 编号上限非法（{maxAttempts}）：{targetFile}");

        for (int n = 0; n < maxAttempts; n++)
        {
            string candidate = n == 0
                ? targetFile + ".bak"
                : $"{targetFile}.{n}.bak";

            try
            {
                File.Move(legacyFile, candidate);
                return;
            }
            catch (IOException ex) when (IsConfirmedFileAlreadyExists(ex, candidate))
            {
                // 已确认是普通文件同名 -> 试下一号
            }
            // 其它异常（共享占用 / 权限）冒到 per-file catch -> 留源
        }

        throw new IOException(
            $".bak 编号尝试 {maxAttempts} 次均被占名：{targetFile}");
    }

    /// <summary>
    /// 判断 <paramref name="ex"/> 是否「**已确认**是普通文件同名」。
    ///
    /// **只看 HResult 不够**——实测同名目录抛的也是 183，据此切 .bak 会把
    /// 目录当文件处理。必须再确认候选路径：①存在；②不是目录；③不是链接。
    /// </summary>
    private static bool IsConfirmedFileAlreadyExists(IOException ex, string candidatePath)
    {
        // ① 完整 HResult 匹配（不是低 16 位）。
        if (ex.HResult != ErrorFileExists && ex.HResult != ErrorAlreadyExists)
            return false;

        // ② ③ 显式确认候选路径是普通文件。
        try
        {
            FileAttributes attr = File.GetAttributes(candidatePath);
            if ((attr & FileAttributes.Directory) != 0) return false;     // 同名目录 -> 留源
            if ((attr & FileAttributes.ReparsePoint) != 0) return false;   // 链接 -> 留源
            return true;
        }
        catch (FileNotFoundException) { return false; }         // 不存在：不是「已存在」错误
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return false; }                    // 取属性失败 -> 保守留源
        catch (UnauthorizedAccessException) { return false; }
    }

    // ==================== 清理 ====================

    /// <summary>
    /// 自底向上删**空**目录。含剩余文件 / 权限不足 / 意外 I/O 都保留并记原因。
    ///
    /// 根目录也在枚举列表里，**只删一次**（不在循环外再删一遍）。
    /// </summary>
    private static void DeleteEmptyDirsBottomUp(
        string trustedRoot, string legacyDir, List<string> warnings,
        ref int removed, ref int kept)
    {
        // 可信起点不成立就不枚举（不能「根被拒绝后再枚举」）。
        if (!TryResolveTrustedPath(trustedRoot, legacyDir, warnings, out _))
            return;

        foreach (string dir in EnumerateDirsBottomUp(trustedRoot, legacyDir, warnings))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false); // 只删空
                    removed++;
                }
                else
                {
                    kept++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 非空 / 占用 / 权限：保留并记原因（不静默吞）。
                kept++;
                warnings.Add($"[history] 保留目录 {dir}：{Describe(ex)}");
            }
        }
    }

    // ==================== 工具 ====================

    private static string Describe(Exception ex) =>
        $"{ex.GetType().Name}(0x{ex.HResult:X8}): {ex.Message}";

    private static void Emit(List<string> warnings, Action<string>? onWarning)
    {
        foreach (string w in warnings)
        {
            try
            {
                (onWarning ?? RunLog.Warn)(w);
            }
            catch
            {
                // 记日志失败绝不影响迁移主流程。
            }
        }
    }
}
