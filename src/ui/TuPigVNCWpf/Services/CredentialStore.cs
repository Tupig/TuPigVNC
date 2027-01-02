using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 「记住密码」的本地存储。对照 <c>src/vncviewer/Credentials.cxx</c>：
/// Windows 上用 DPAPI 按**当前用户**加密，密文再 base64 写进 JSON。
/// 不是明文，也不能跨用户/跨机器解密——换用户或拷到别的机器都解不开。
///
/// 设计约束：
/// <list type="bullet">
/// <item>文件位置：安装目录的 <c>User\</c>（和历史记录同目录；安装目录
///       不可写时回退 %LOCALAPPDATA%）。密码是 DPAPI 密文，安装目录
///       即使全局可读也看不到明文，换用户也解不开。</item>
/// <item>原子替换：先写临时文件再改名，中途失败不会破坏已有凭据。</item>
/// <item>解密失败返回 null 而不是抛异常：凭据文件损坏或换了用户时，
///       应该退回「重新输入密码」，不能让程序起不来。</item>
/// </list>
/// </summary>
internal static class CredentialStore
{
    private const string FileName = "credentials.json";

    /// <summary>
    /// 进程内互斥：Save / Load / Forget 都是「读整个文件 → 改 → 原子写回」，
    /// 并发执行时后写的会覆盖先写的（丢失更新），读也可能撞上 File.Replace
    /// 的瞬时窗口。多个连接同时握手、或界面操作与后台下载线程同时读写凭据
    /// 时都会走到这里，必须串行化。
    /// 用 static readonly 对象而不是 lock(this)/typeof：私有锁对象能杜绝外部代码
    /// 误锁同一定义而引发的意外等待。
    /// </summary>
    private static readonly object Gate = new();

    /// <summary>
    /// 跨**进程**互斥量。
    ///
    /// <see cref="Gate"/> 只在单个进程内有效。两个 TuPigVNC 实例同时
    /// 给不同服务器记住密码时，可能都从相同旧文件读入、各自原子替换
    /// 整个文件，后提交的一方把另一方的新凭据覆盖掉。原子替换只保证
    /// 「不会写出半个文件」，拦不住「整份覆盖丢更新」。
    ///
    /// 名字用 Local\ 前缀（只在当前登录会话内可见）——凭据是每用户的，
    /// 跨会话共享既没必要也扩大攻击面。
    ///
    /// 为什么是 <c>static</c> 而不是 <c>const</c>：测试需要在进程内换成独立
    /// 锁名（见 <see cref="SetMutexNameForTest"/>），避免和正在运行的真实
    /// 实例抢同一个互斥量、把测试挂满 10 秒等待。生产路径永远走默认值。
    /// </summary>
    private static string MutexName { get; set; } = @"Local\TuPigVNC-credentials";

    /// <summary>
    /// 仅供测试：把跨进程锁名换成独立值，隔离测试与真实实例。
    /// 传 null / 空串恢复默认（防误用把生产锁名清空）。
    /// </summary>
    internal static void SetMutexNameForTest(string? name)
    {
        MutexName = string.IsNullOrEmpty(name) ? @"Local\TuPigVNC-credentials" : name;
    }

    /// <summary>
    /// 仅供测试：把「旧版本凭据目录」换成项目内的临时目录。
    ///
    /// 为什么必须能换：生产代码的旧目录是 <c>%LOCALAPPDATA%\TuPigVNC</c>，
    /// 属于项目外。测试一旦真的走到迁移分支就会读写宿主文件——这不是
    /// 「测试脆弱」，是越界。换成本地目录后，迁移逻辑本身一行不改。
    ///
    /// 传 null / 空串恢复生产默认（<c>%LOCALAPPDATA%\TuPigVNC</c>）。
    /// </summary>
    internal static void SetLegacyRootForTest(string? legacyRoot)
    {
        _legacyRootOverride = string.IsNullOrEmpty(legacyRoot) ? null : legacyRoot;
    }

    /// <summary>测试注入的旧目录；null 表示走 %LOCALAPPDATA%\TuPigVNC。</summary>
    private static string? _legacyRootOverride;

    /// <summary>拿到跨进程锁；失败（超时/异常）时返回 null，调用方退回进程内锁。</summary>
    private static IDisposable? EnterCrossProcessLock()
    {
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(false, MutexName);
            if (mutex.WaitOne(TimeSpan.FromSeconds(10)))
                return new MutexReleaser(mutex);
            RunLog.Warn("[credentials] 等待跨进程互斥量超时，退回进程内锁");
        }
        catch (AbandonedMutexException)
        {
            // 上个持有者崩溃，系统把所有权交给本次调用——我们**已经**拿到了。
            RunLog.Warn("[credentials] 接手上个实例遗留的互斥量");
            return new MutexReleaser(mutex!);
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[credentials] 获取跨进程互斥量失败：{ex.GetType().Name}");
        }
        mutex?.Dispose();
        return null;
    }

    private sealed class MutexReleaser : IDisposable
    {
        private Mutex? _mutex;
        public MutexReleaser(Mutex mutex) => _mutex = mutex;
        public void Dispose()
        {
            if (_mutex is null) return;
            try { _mutex.ReleaseMutex(); } catch { }
            _mutex.Dispose();
            _mutex = null;
        }
    }

    private sealed record Record(string Server, string Username, string Password);

    /// <summary>
    /// 凭据文件路径：和 <c>history.json</c> 一样放在用户数据目录的
    /// <c>User\</c> 下（安装目录不可写时回退到 %LOCALAPPDATA%\TuPigVNC）。
    ///
    /// 为什么不能直接写 <c>AppPaths.UserDir</c>：那是**安装目录**，装在
    /// <c>C:\Program Files\</c> 且当前用户没有管理员权限时根本不可写。
    /// 以前这里写死它、<see cref="HistoryStore"/> 却会回退，结果是
    /// 「连接历史能存、记住密码必然失败」，而且用户看不到任何提示。
    ///
    /// 现在两边都走 <see cref="UserDataDir.Resolved"/>——**唯一一处实现**，
    /// 行为天然一致。目录整个搬走（绿色版、换盘）时历史和密码一起跟。
    ///
    /// 安全性：<c>User\</c> 里的密码仍然是 DPAPI 密文（当前用户才能解），
    /// 所以「安装目录可能全局可读」不构成泄露——看不到明文，换用户也解不开。
    /// </summary>
    public static string FilePath => Path.Combine(UserDataDir.Resolved, FileName);

    /// <summary>迁移结果：调用方据此决定能不能安全创建/修改目标文件。</summary>
    private enum MigrationStatus
    {
        /// <summary>不需要迁移（目标已存在、旧文件不存在、或本来就同一路径）。</summary>
        NotNeeded,
        /// <summary>迁移完成，旧文件已搬到目标位置。</summary>
        Migrated,
        /// <summary>旧文件存在但暂时读不到（被别的进程独占等），不能创建目标，否则遮住旧数据。</summary>
        SourceUnavailable,
    }

    /// <summary>
    /// 旧版本把凭据写在 <c>%LOCALAPPDATA%\TuPigVNC\credentials.json</c>。
    /// 升级后要并回 <c>{app}\User\</c>，否则用户的「记住密码」凭空消失。
    ///
    /// 冲突策略：新位置已存在就**不覆盖**（新位置是程序当前在用的，
    /// 说明已经是迁移后或全新安装）。
    ///
    /// 返回状态而不是 void：旧文件存在但暂时读不到（被独占 / 权限不足）时，
    /// 调用方绝不能创建目标文件——一旦创建，下次 Load 会因「目标已存在」
    /// 跳过迁移，旧数据永远搬不过来（遮住旧数据）。
    ///
    /// <paramref name="retry"/> 控制 <c>File.Move</c> 是否退避重试：
    ///   · 写路径（Save/Forget）传 true——旧文件被杀毒/索引器短暂占用时，
    ///     100/200/400/800ms 退避等它松手，用户不用手动重按（拍板策略）。
    ///   · 读路径（LoadAll）传 false——只做单次尝试。写路径已经迁移过一次，
    ///     这里再重试只会叠加等待；目标已存在时立即 NotNeeded 返回。
    /// </summary>
    private static MigrationStatus MigrateLegacyLocalAppData(bool retry)
    {
        try
        {
            string target = FilePath;
            if (File.Exists(target)) return MigrationStatus.NotNeeded;

            // 测试可把旧目录换成项目内临时目录（见 SetLegacyRootForTest）；
            // 生产走默认 %LOCALAPPDATA%\TuPigVNC，行为一行不变。
            string legacyRoot = _legacyRootOverride
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TuPigVNC");
            string legacy = Path.Combine(legacyRoot, FileName);
            try
            {
                _ = File.GetAttributes(legacy);
            }
            catch (FileNotFoundException) { return MigrationStatus.NotNeeded; }
            catch (DirectoryNotFoundException) { return MigrationStatus.NotNeeded; }

            // 同一路径（安装目录不可写、回退到 LocalAppData 时）不用搬。
            if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(target),
                    StringComparison.OrdinalIgnoreCase))
                return MigrationStatus.NotNeeded;

            string? directory = Path.GetDirectoryName(target);
            if (directory is null) return MigrationStatus.NotNeeded;
            Directory.CreateDirectory(directory);

            // 重试退避只针对「旧文件被短暂独占」这一种（共享冲突，错误码
            // 32/33）。别把「目标已存在」和「权限不足」也机械等满：
            //   · 目标已存在（别人先迁移了）→ 重查后 NotNeeded，不覆盖；
            //   · 权限不足（UnauthorizedAccessException）→ 等待不会变好，直接失败；
            //   · 其它 IOException → 不是短占用，直接失败。
            // 写路径退避 100/200/400/800ms；持续占用（>1.5 秒）重试耗尽
            // 后落外层 catch → SourceUnavailable，不建目标、旧字节不动。
            const int maxAttempts = 5;
            int attempts = retry ? maxAttempts : 1;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(legacy, target);
                    RunLog.Warn($"[credentials] 已把旧位置凭据迁移到 {target}");
                    return MigrationStatus.Migrated;
                }
                catch (IOException ex) when (IsSharingViolation(ex) && attempt < attempts)
                {
                    // 旧文件被独占：退避等占用它的进程松手。
                    Thread.Sleep(100 << (attempt - 1));
                }
                catch (IOException ex) when (IsAlreadyExists(ex))
                {
                    // 我们检查后、Move 前，另一个实例已把旧文件搬到目标：
                    // 以新位置为准，不覆盖、不算失败。
                    RunLog.Warn("[credentials] 迁移时目标已存在，按已迁移处理");
                    return MigrationStatus.NotNeeded;
                }
            }
        }
        catch (Exception ex)
        {
            // 旧文件存在但搬不动（被独占 / 权限不足）：不能当成功。
            // 调用方必须拒绝创建目标，否则会「遮住」还没迁移的旧数据。
            RunLog.Warn($"[credentials] 迁移旧凭据失败：{ex.GetType().Name}");
            return MigrationStatus.SourceUnavailable;
        }
    }

    /// <summary>是不是「文件被独占」类的共享冲突（Win32 错误码 32/33）。</summary>
    private static bool IsSharingViolation(IOException ex)
    {
        int code = ex.HResult & 0xFFFF;
        return code is 32 or 33; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
    }

    /// <summary>是不是「目标已存在」（Win32 错误码 183），File.Move 不覆盖时抛。</summary>
    private static bool IsAlreadyExists(IOException ex) => (ex.HResult & 0xFFFF) is 183;

    /// <summary>
    /// 全局操作序号：用户每发起一次「写盘意图」（保存密码 / 删除记录清密码 /
    /// 撤销作废），就取一个新号。
    ///
    /// 为什么必须有它：光有「连接代次」和「删除代次」两套各自独立的计数器，
    /// 拦不住**跨体系**的乱序。典型时序：
    ///   ① 删除记录 X → 后台 Forget(X) 排队等锁；
    ///   ② 用户重连 X、输新密码 → Save(X) 拿到锁 → 新密码写盘；
    ///   ③ 旧的 Forget(X) 拿到锁 → 它检查的两个代次**从头到尾没变过**
    ///      → 判定「仍有效」→ 把用户刚存好的新密码删掉。
    /// 两套代次之间没有关联，怎么加 Volatile 都修不住——这是逻辑漏洞，
    /// 不是可见性问题。
    ///
    /// 修法：给每个地址记「最后生效的操作序号」。写盘前在**持锁之后**比较：
    /// 本次序号小于该地址已生效的序号，说明期间有更晚发起的操作先完成了，
    /// 本次作废。这样两个操作的先后完全由「谁先拿到锁」决定，不靠时序假设。
    ///
    /// 用 <see cref="Interlocked"/> 自增：取号在 UI 线程，但保险起见用原子
    /// 自增（将来若有多处取号也安全）。
    /// </summary>
    private static long _operationSequence;

    /// <summary>取一个新的操作序号。在发起写盘**之前**调用（UI 线程）。</summary>
    internal static long NextOperationSequence() => Interlocked.Increment(ref _operationSequence);

    /// <summary>
    /// 每个地址「最后生效的操作序号」。**只在 <see cref="Gate"/> 锁内访问。**
    ///
    /// 键用 <see cref="HistoryStore.TryParseHostPort"/> 规范化——和历史记录
    /// 判定「同一台服务器」的口径完全一致，否则会出现「同一条记录被判成
    /// 两个地址」，序号表各记各的，等于没做。
    /// </summary>
    private static readonly Dictionary<string, long> AppliedSequence =
        new(StringComparer.Ordinal);

    private static string SequenceKey(string server) =>
        HistoryStore.TryParseHostPort(server, out string host, out int port)
            ? $"{host.ToLowerInvariant()}:{port}"
            : server.ToLowerInvariant();

    /// <summary>
    /// 判断一条已存记录是否属于 <paramref name="server"/> 这台服务器。
    ///
    /// <para><b>不变量（#67，可判定）：</b>对任意 input 与 record，若
    /// <see cref="HistoryStore.TryParseConnectionAddress"/> 把两者解析成
    /// 相同的 (host, port)——host 不区分大小写、端口补默认 5900、
    /// 兼容 <c>host</c>/<c>host:port</c>/<c>host::port</c> 三种写法——
    /// 则本方法必须返回 true；解析不出来时退回精确比较。</para>
    ///
    /// <para><b>为什么要归一化</b>：用户对同一台服务器可能写
    /// <c>主机</c>、<c>主机:端口</c> 或
    /// <c>主机::端口</c>。旧实现用原始字符串精确比较，
    /// 三种写法存成三条记录，「勾了记住密码、换个写法连又要输」
    /// （2026-12-22 实机验收时复现）。
    /// 与 <see cref="SequenceKey"/> 同一口径——序号表早就归一化了，
    /// 只有记录匹配没跟上。</para>
    ///
    /// <para><b>为什么读侧归一而不是迁移旧记录</b>：不写盘就能让
    /// 已有的旧写法记录被正确匹配到；迁移要动用户数据文件，
    /// 收益为零。保存时仍按**用户当时的写法**存（保持数据可读性），
    /// 匹配时归一。</para>
    /// </summary>
    private static bool MatchesServer(Record record, string server)
    {
        if (string.Equals(record.Server, server, StringComparison.OrdinalIgnoreCase))
            return true;
        /* 空串防御：TryParseHostPort("") 返回 true 且兜底 host=localhost ——
           不挡的话，一条空 Server 的坏记录会和真的 localhost 记录互相误配。
           两级调用方（Load/Forget/Save）虽已挡空 server，Record 侧的
           空 Server（手改的坏文件）也必须挡。

           【不变量 8（2026-01-02，issue #97）】两侧都必须是「非空白」才能进
           归一比较：任意只由空白字符组成的地址（" " / "\t" / "   "）都不得
           与任何真实地址匹配，尤其是不得与真 localhost 记录互相误配。
           为什么原写法不够：第一版只挡了 `Length == 0`，而 `" "` 长度是 1，
           穿过防御后 TryParseHostPort 跳过前导空白、发现没内容，兜底成
           host=localhost:5900 —— 于是 `Load("localhost")` 会命中一条
           空白 Server 的坏记录并返回它的用户名密码。
           用 IsNullOrWhiteSpace 而不是 Length==0：空白和空串在解析层等价
           （都兜底 localhost），防御边界必须跟着解析层的边界走。 */
        if (string.IsNullOrWhiteSpace(record.Server) || string.IsNullOrWhiteSpace(server))
            return false;
        // 任一侧解析失败（畸形地址）就不做归一匹配，退回精确比较的结果。
        if (!HistoryStore.TryParseHostPort(record.Server, out string recHost, out int recPort) ||
            !HistoryStore.TryParseHostPort(server, out string inHost, out int inPort))
            return false;
        // 解析失败时 TryParseHostPort 可能带默认值兜底（host=localhost / port=5900），
        // 这里要求「解析成功」才允许归一比较：用返回值而不是事后挑默认值。
        return string.Equals(recHost, inHost, StringComparison.OrdinalIgnoreCase)
            && recPort == inPort;
    }

    /// <summary>本次序号是否已被同地址更晚发起的操作超过（持锁调用）。</summary>
    private static bool IsStaleLocked(string server, long sequence) =>
        AppliedSequence.TryGetValue(SequenceKey(server), out long applied)
        && sequence < applied;

    /// <summary>登记「该地址已生效到某个序号」（持锁调用）。只前进，不后退。</summary>
    private static void MarkAppliedLocked(string server, long sequence)
    {
        string key = SequenceKey(server);
        if (!AppliedSequence.TryGetValue(key, out long current) || sequence > current)
            AppliedSequence[key] = sequence;
    }

    /// <summary>
    /// 被**显式作废**的操作序号集合（规则二）。**只在 <see cref="Gate"/> 锁内访问。**
    ///
    /// 为什么需要单独一套：上面 <see cref="AppliedSequence"/> 表达的是「该地址
    /// 已生效到某个序号」，只能做到「比它旧的一律作废」。而「撤销删除」要作废的
    /// 是**那一次特定的删除**，不是「该地址上所有更早的操作」。
    ///
    /// 反例（不用这个集合就会踩的坑）：用户删除 X（S1 排队）→ 重连 X 存新密码
    /// （S6 排队）→ 撤销删除。若撤销只是「给 X 记新号 S7」，那 S6 < S7 也会被
    /// 跳过——**用户刚输的新密码没存上**，界面却一切正常，下次连接又要重输。
    ///
    /// 用集合就没这个问题：撤销只把 S1 加进来，S6 不在集合里 → 照常执行。
    /// 集合只增不减（进程生命周期内）。
    ///
    /// ⚠️ **为什么用 <see cref="ConcurrentDictionary{TKey,TValue}"/> 而不是
    /// <c>lock (Gate)</c> + <c>HashSet</c>**：`CancelOperation` 在**界面线程**
    /// 同步调用（用户点「撤销」）。`Gate` 会被后台写盘长时间持有——`WriteAtomic`
    /// 和 `MigrateLegacyLocalAppData` 各自有 100/200/400/800ms 退避重试，
    /// **最长各 1.5 秒**。界面线程去等 `Gate` 就是把「界面不冻」这个本批目标
    /// 又破坏掉。改成无锁写入后，作废登记是 O(1) 立即返回。
    ///
    /// 为什么**不需要** `Gate` 保护：每个序号只会被 `Add` 一次（幂等），而
    /// `ConcurrentDictionary` 自己保证线程安全。它和 `Gate` 保护的「读-改-写
    /// 整个文件」不共享任何状态，两者互不干扰。
    /// </summary>
    private static readonly ConcurrentDictionary<long, bool> CancelledSequences = new();

    /// <summary>本次序号是否被显式作废（无锁读）。</summary>
    private static bool IsCancelledLocked(long sequence) => CancelledSequences.ContainsKey(sequence);

    /// <summary>
    /// 作废**指定的某一次**操作（规则二）。只影响那一个序号，不影响同地址
    /// 更晚发起的操作——后者该照常执行。
    ///
    /// 谁用：撤销删除。用户删了记录、后台正在清密码，此时点「撤销」——那次
    /// 清密码必须作废，否则记录都恢复了密码却没了。传的是**删除时记下的那个
    /// 序号**（<see cref="MainWindow"/> 存在 `_deletedSequence` 里），不是新取的号。
    ///
    /// 为什么不能只给地址记新号：那会把「删除之后用户重连同一台存的新密码」
    /// 一起作废（见 <see cref="CancelledSequences"/> 的注释）。
    ///
    /// **不取 `Gate`**：界面线程同步调用，等锁会冻界面。见字段注释。
    /// </summary>
    internal static void CancelOperation(long sequence)
    {
        if (sequence <= 0) return;
        CancelledSequences.TryAdd(sequence, true);
    }

    /// <summary>
    /// 仅供测试：清空作废集合，避免用例之间互相污染。
    /// 生产路径永不调用——集合只增不减是设计的一部分。
    /// </summary>
    internal static void ResetCancelledSequencesForTest()
    {
        CancelledSequences.Clear();
    }

    /// <summary>
    /// 条件写盘的结果。
    ///
    /// 为什么不能只返回 <c>string?</c>：调用方必须能区分「真的写成功了」和
    /// 「按条件跳过了」——两者的 <see cref="Error"/> 都是 null，但后续动作
    /// 完全不同。例如「服务器拒绝了记住的密码」那处清密码，跳过后绝不能把
    /// <c>_usedRememberedCredential</c> 置 false（那等于骗自己密码已清），
    /// 否则下次连接反而不去试记住的密码。
    ///
    /// 用 record struct 而不是 <c>out bool</c>：out 参数在调用点容易被忽略，
    /// 而且让「必须处理跳过」这件事没法被编译器提醒；具名属性读起来也清楚。
    /// </summary>
    public readonly record struct WriteOutcome(bool Skipped, string? Error)
    {
        /// <summary>真的写盘了。</summary>
        public static WriteOutcome Written => new(false, null);
        /// <summary>条件不成立，按约定跳过（不是错误，也不是成功）。</summary>
        public static WriteOutcome Skip => new(true, null);
        /// <summary>写盘失败，附中文说明。</summary>
        public static WriteOutcome Fail(string error) => new(false, error);
    }

    /// <summary>
    /// 保存凭据。密码为空时删除该服务器的记录（等价于「不记住」）。
    /// 返回 null 成功，否则返回中文错误说明。
    /// </summary>
    public static string? Save(string server, string username, string password)
        => SaveCore(server, username, password, stillValid: null).Error;

    /// <summary>
    /// 条件保存：只有在 <paramref name="stillValid"/> 返回 true 时才真正落盘。
    ///
    /// 为什么需要：写盘挪到后台线程后，同一地址可以出现两个并发的
    /// Save——用户点「继续」（后台保存进行中）→ 点取消 → 马上重连同一台
    /// → 再输密码 → 又一个后台 Save。后拿到锁的那个会后写；如果旧操作
    /// 因为在等跨进程互斥量而排到后面，它就会用**旧密码覆盖新密码**。
    /// 改动前 Save 在 UI 线程同步执行，不可能出现这种顺序倒置。
    ///
    /// 所以把「这次操作是否仍有效」的判断传进来，在**持锁之后、落盘之前**
    /// 调用：过期就放弃写盘。
    /// </summary>
    public static WriteOutcome SaveIf(string server, string username, string password,
        Func<bool> stillValid, long sequence)
        => SaveCore(server, username, password,
            stillValid ?? throw new ArgumentNullException(nameof(stillValid)),
            sequence);

    private static WriteOutcome SaveCore(string server, string username, string password,
        Func<bool>? stillValid, long? sequence = null)
    {
        if (string.IsNullOrWhiteSpace(server)) return WriteOutcome.Fail("服务器地址为空，无法保存凭据。");
        try
        {
            // Protect 会多花一次 DPAPI 往返，放在锁外：加解密不依赖文件内容，
            // 提前做能缩短持有锁的时间。
            string? encrypted = null;
            if (password.Length > 0)
            {
                encrypted = Protect(password);
                if (encrypted is null) return WriteOutcome.Fail("加密密码失败；未保存。");
            }

            // 先拿跨进程锁，再拿进程内锁：两个实例才不会被对方的
            // 「读旧文件 → 改 → 整份写回」覆盖掉。
            using var crossProcess = EnterCrossProcessLock();
            lock (Gate)
            {
                // 拿到锁之后再核对一次：排在我们前面的那次（可能已过期）
                // 已经写完，现在轮到我们。若本次操作已过期就放弃写盘，
                // 否则会用旧密码盖掉更新的那次。
                if (stillValid is not null && !stillValid()) return WriteOutcome.Skip;
                // 规则二：本次操作被**显式作废**（用户撤销了那次删除）。
                // 只作废那一个序号——同地址更晚发起的保存不受影响。
                if (sequence is { } cancelled && IsCancelledLocked(cancelled))
                    return WriteOutcome.Skip;
                // 规则一：跨体系乱序的最后一道闸——同地址若有更晚发起的操作
                // 已经写完了，本次作废。比较在锁内做，先后完全由「谁先拿到锁」
                // 决定。
                if (sequence is { } s && IsStaleLocked(server, s)) return WriteOutcome.Skip;
                string path = FilePath;
                string? directory = Path.GetDirectoryName(path);
                if (directory is null) return WriteOutcome.Fail("无法确定凭据目录。");
                // 旧凭据还在、只是暂时读不到时，绝不能创建目标文件——
                // 一旦创建，下次 Load 会因「目标已存在」跳过迁移，
                // 旧数据永远搬不过来（遮住旧数据）。先迁移，再落盘。
                // 写路径传 retry:true——短占用自动等，用户不用重按。
                if (MigrateLegacyLocalAppData(retry: true) == MigrationStatus.SourceUnavailable)
                    return WriteOutcome.Fail("旧凭据暂时读不到（可能被其他程序占用），请稍后重试。");
                Directory.CreateDirectory(directory);

                var records = LoadAll();
                records.RemoveAll(r => MatchesServer(r, server));
                if (encrypted is not null)
                    records.Add(new Record(server, username, encrypted));

                string json = JsonSerializer.Serialize(records,
                    new JsonSerializerOptions { WriteIndented = true });
                WriteAtomic(path, json);
                // 必须在**写盘之后**登记：若在写盘前登记，一个还没落盘的
                // 操作会把更晚的操作误判为过期——密码没存上、旧的删除也
                // 失效了，两边都丢。
                if (sequence is { } written) MarkAppliedLocked(server, written);
            }
            return WriteOutcome.Written;
        }
        catch (Exception ex)
        {
            return WriteOutcome.Fail($"保存凭据失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 读取某服务器记住的用户名和密码。没有记录或解密失败返回 null。
    ///
    /// <para><b>不变量 9（2026-01-02，issue #97）</b>：空白地址与空地址等价——
    /// 任意只由空白组成的 <paramref name="server"/> 都必须像空串一样被拒绝，
    /// 不得命中任何记录。</para>
    /// <para><b>为什么</b>：空白地址经 <c>TryParseHostPort</c> 兜底成
    /// localhost:5900，不挡就会让「地址框敲个空格」直接拿到 localhost 的密码。</para>
    /// </summary>
    public static (string Username, string Password)? Load(string server)
    {
        if (string.IsNullOrWhiteSpace(server)) return null;
        try
        {
            using var crossProcess = EnterCrossProcessLock();
            lock (Gate)
            {
                foreach (var record in LoadAll())
                {
                    if (!MatchesServer(record, server))
                        continue;
                    string? password = Unprotect(record.Password);
                    return password is null ? null : (record.Username, password);
                }
            }
        }
        catch (Exception ex)
        {
            // 凭据损坏不能让程序起不来；退回重新输入即可。
            RunLog.Warn($"[credentials] {ex.GetType().Name}");
        }
        return null;
    }

    /// <summary>删除某服务器的凭据。</summary>
    public static string? Forget(string server)
        => ForgetCore(server, stillValid: null).Error;

    /// <summary>
    /// 条件删除：只有 <paramref name="stillValid"/> 返回 true 时才真正写盘。
    /// 理由同 <see cref="SaveIf"/>——后台写盘会让同一地址的操作出现顺序倒置，
    /// 过期的那次必须放弃。
    ///
    /// 调用方必须看 <see cref="WriteOutcome.Skipped"/>：跳过时记录**没被删**，
    /// 不能当成「已清除」去更新界面状态。
    /// </summary>
    public static WriteOutcome ForgetIf(string server, Func<bool> stillValid, long sequence)
        => ForgetCore(server,
            stillValid ?? throw new ArgumentNullException(nameof(stillValid)), sequence);

    private static WriteOutcome ForgetCore(string server, Func<bool>? stillValid,
        long? sequence = null)
    {
        if (string.IsNullOrWhiteSpace(server)) return WriteOutcome.Fail("服务器地址为空，无法清除凭据。");
        try
        {
            using var crossProcess = EnterCrossProcessLock();
            lock (Gate)
            {
                if (stillValid is not null && !stillValid()) return WriteOutcome.Skip;
                // 规则二：本次删除被**显式作废**（用户撤销了它）。
                if (sequence is { } cancelled && IsCancelledLocked(cancelled))
                    return WriteOutcome.Skip;
                // 规则一：同地址若有更晚发起的操作已经写完，本次作废。这条正是
                // 「删除排队 → 同地址保存了新密码 → 旧删除后到」的正解：
                // 保存写盘时登记了更大的序号，旧删除拿到锁一看就跳过。
                if (sequence is { } s && IsStaleLocked(server, s)) return WriteOutcome.Skip;
                if (MigrateLegacyLocalAppData(retry: true) == MigrationStatus.SourceUnavailable)
                    return WriteOutcome.Fail("旧凭据暂时无法访问，未清除密码，请稍后重试。");
                var records = LoadAll();
                if (records.RemoveAll(r => MatchesServer(r, server)) > 0)
                {
                    string json = JsonSerializer.Serialize(records,
                        new JsonSerializerOptions { WriteIndented = true });
                    WriteAtomic(FilePath, json);
                }
                // 删除也登记序号：让「更早发起、还在排队」的同地址操作作废。
                if (sequence is { } done) MarkAppliedLocked(server, done);
            }
            return WriteOutcome.Written;
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[credentials] {ex.GetType().Name}");
            return WriteOutcome.Fail("清除已记住的密码失败，请稍后重试。");
        }
    }

    /// <summary>
    /// 原子写文件：先写同目录临时文件，再用 File.Replace 换过去。
    ///
    /// 为什么不能直接 File.WriteAllText：
    ///   写到一半崩溃/断电，整个凭据文件会损坏，所有服务器的密码一起丢。
    ///   为什么不用 File.Move(overwrite)：
    ///   Windows 上 Move 带覆盖不是原子操作（先删后建），
    ///   目标已存在时用 File.Replace 才是「要么全旧、要么全新」。
    ///
    /// 为什么必须重试：杀毒软件、Windows Search 索引器、OneDrive 同步
    /// 都可能在这一瞬间持有目标文件句柄，File.Replace 会抛 IOException。
    /// 之前这里失败被 finally 静默吞掉——Forget 看起来成功了，实际记录还在，
    /// 表现为「删除后还能读到」的偶发失败（测试连跑十几次撞一次）。现在
    /// 短暂退避重试几次，仍失败就把异常抛给调用方，绝不假装成功。
    /// </summary>
    private static void WriteAtomic(string path, string content)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // 必须显式 Flush(true) 刷盘：File.WriteAllText 只把数据交给
            // 操作系统缓存，紧接着 File.Replace 就把临时文件顶成正式文件。
            // 此时若断电，正式文件里是「已改名但内容还在缓存」——重启后
            // 可能是空文件或半截 JSON，LoadAll 解析失败 → 所有服务器密码
            // 一起丢。HistoryStore.SaveLocked 早就这么做了，这里之前漏了。
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write,
                       FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            const int maxAttempts = 5;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                        File.Replace(temp, path, null);
                    else
                        File.Move(temp, path);
                    return;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    // 100ms、200ms、400ms、800ms 退避，等占用文件的进程松手。
                    Thread.Sleep(100 << (attempt - 1));
                }
                catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(100 << (attempt - 1));
                }
            }
        }
        finally
        {
            // Replace/Move 成功后 temp 已不存在；失败时清掉残留。
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static List<Record> LoadAll()
    {
        // 只在读入口做一次迁移：所有读写都经过 LoadAll，放这里保证
        // 「升级后第一次用到凭据」就把旧位置的数据接过来。
        // 读路径拿不到目标文件就不能建，失败时自然退化为「没有凭据」，
        // 不会遮住旧数据；写路径（Save/Forget）会先看迁移状态再决定。
        // 读路径传 retry:false——写路径已经重试迁移过，这里再重试只会
        // 叠加等待；目标已存在时单次尝试立即 NotNeeded 返回。
        _ = MigrateLegacyLocalAppData(retry: false);
        string path = FilePath;
        if (!File.Exists(path)) return new List<Record>();
        string json = File.ReadAllText(path, Encoding.UTF8);
        if (json.Length == 0) return new List<Record>();
        return JsonSerializer.Deserialize<List<Record>>(json) ?? new List<Record>();
    }

    /// <summary>
    /// 附加熵（entropy）。DPAPI 的第二个保险：即使凭据文件被拷到
    /// 同一用户下的另一个程序，没有这段熵也解不开——把「同用户任意
    /// 程序都能读」收窄到「只有 TuPigVNC 能读」。熵本身不是密钥
    /// （是编译进程序的常量），只是加一层应用隔离。
    /// </summary>
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("TuPigVNC.Credentials.v1");

    /// <summary>DPAPI 加密后 base64。</summary>
    private static string? Protect(string plain)
    {
        byte[] raw = Encoding.UTF8.GetBytes(plain);
        var input = new DataBlob(raw);
        IntPtr entropy = IntPtr.Zero;
        try
        {
            entropy = AllocBlobPtr(Entropy);
            if (!CryptProtectData(ref input, "TuPigVNC", entropy, IntPtr.Zero,
                    IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output))
                return null;
            try { return Convert.ToBase64String(GetBytes(output)); }
            finally
            {
                // 密文本身不是秘密（解开要 DPAPI），但统一清零是习惯。
                ZeroNative(output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
        finally
        {
            // 明文先清零再释放——否则这块内存被 GC 回收后，明文密码
            // 可能长期残留在进程堆里，被内存转储/其他漏洞读走。
            CryptographicOperations.ZeroMemory(raw);
            Marshal.FreeHGlobal(input.Data);
            if (entropy != IntPtr.Zero) FreeBlobPtr(entropy);
        }
    }

    /// <summary>base64 解码后 DPAPI 解密。先试带熵（新格式），失败回退无熵（旧格式）。</summary>
    private static string? Unprotect(string encoded)
    {
        byte[] cipher;
        try { cipher = Convert.FromBase64String(encoded); }
        catch (FormatException) { return null; }

        try
        {
            // 新格式：带附加熵。
            string? withEntropy = UnprotectCore(cipher, useEntropy: true);
            if (withEntropy is not null) return withEntropy;
            // 旧格式（加熵之前存的）：无熵解密，保证老凭据还能用。
            return UnprotectCore(cipher, useEntropy: false);
        }
        finally { CryptographicOperations.ZeroMemory(cipher); }
    }

    private static string? UnprotectCore(byte[] cipher, bool useEntropy)
    {
        var input = new DataBlob(cipher);
        IntPtr entropy = IntPtr.Zero;
        try
        {
            // 旧格式 pOptionalEntropy 传 NULL（IntPtr.Zero）；新格式传
            // 指向 DATA_BLOB 结构体的指针。
            entropy = useEntropy ? AllocBlobPtr(Entropy) : IntPtr.Zero;
            if (!CryptUnprotectData(ref input, IntPtr.Zero, entropy, IntPtr.Zero,
                    IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output))
                return null;
            return TakePlain(output);
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            if (entropy != IntPtr.Zero) FreeBlobPtr(entropy);
        }
    }

    /// <summary>
    /// 把一段字节封装成非托管的 DATA_BLOB 结构体，返回其地址。
    /// 调用方负责用 <see cref="FreeBlobPtr"/> 释放。
    /// </summary>
    private static IntPtr AllocBlobPtr(byte[] data)
    {
        var blob = new DataBlob(data);
        IntPtr structPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
        Marshal.StructureToPtr(blob, structPtr, false);
        return structPtr;
    }

    /// <summary>释放 <see cref="AllocBlobPtr"/> 分配的 DATA_BLOB（先清零再释放）。</summary>
    private static void FreeBlobPtr(IntPtr structPtr)
    {
        var blob = Marshal.PtrToStructure<DataBlob>(structPtr);
        if (blob.Data != IntPtr.Zero)
        {
            // 熵本身不是秘密，但统一清零是好习惯，避免残留。
            ZeroNative(blob.Data, blob.Size);
        }
        Marshal.FreeHGlobal(structPtr);
    }

    /// <summary>
    /// 把一块非托管内存清零（不释放）。
    ///
    /// 为什么必须做：Windows 的堆管理器不负责擦除内容。DPAPI 解出来的
    /// **明文密码**就躺在这块内存里，直接还回去意味着它会在进程堆中
    /// 残留，直到被别的分配覆盖——内存转储、崩溃报告、其他越界读漏洞
    /// 都能捞到。清零是廉价的，残留是不可接受的。
    /// </summary>
    private static void ZeroNative(IntPtr ptr, uint size)
    {
        if (ptr == IntPtr.Zero || size == 0) return;
        for (uint i = 0; i < size; i++) Marshal.WriteByte(ptr, (int)i, 0);
    }

    /// <summary>从 DPAPI 输出 blob 取出明文字符串，取完立刻清零并释放。</summary>
    private static string TakePlain(DataBlob output)
    {
        try
        {
            byte[] plain = GetBytes(output);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally
        {
            // 先清零再 LocalFree：明文密码不能留在堆里。
            ZeroNative(output.Data, output.Size);
            LocalFree(output.Data);
        }
    }

    private static byte[] GetBytes(DataBlob blob)
    {
        var bytes = new byte[blob.Size];
        if (blob.Size > 0) Marshal.Copy(blob.Data, bytes, 0, (int)blob.Size);
        return bytes;
    }

    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint Size;
        public IntPtr Data;
        public DataBlob(byte[] data)
        {
            Size = (uint)data.Length;
            Data = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, Data, data.Length);
        }
    }

    // pOptionalEntropy 是 DATA_BLOB*（可为 NULL）。用 IntPtr 传
    // 「DataBlob 结构体的地址」；null 表示不带附加熵（旧格式）。
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved,
        IntPtr promptStruct, uint flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr promptStruct, uint flags, out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);
}
