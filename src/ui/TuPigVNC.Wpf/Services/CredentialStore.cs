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
    /// </summary>
    private const string MutexName = @"Local\TuPigVNC-credentials";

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
    /// 凭据文件路径：和 <c>history.json</c> 一样放在安装目录的
    /// <c>User\</c> 下（安装目录不可写时才回退到 %LOCALAPPDATA%）。
    ///
    /// 为什么必须和历史记录放一起：以前这里硬编码 <c>%LOCALAPPDATA%</c>，
    /// 而 <see cref="HistoryStore"/> 用的是 <see cref="AppPaths.UserDir"/>。
    /// 后果是安装目录整个搬走（绿色版、换盘）时，连接历史跟着走、记住的
    /// 密码却不跟——用户换个位置就得重输所有密码，卸载时也要记着清两处。
    /// 目录归属应该只有 <see cref="AppPaths"/> 一处事实来源。
    ///
    /// 安全性：<c>User\</c> 里的密码仍然是 DPAPI 密文（当前用户才能解），
    /// 所以「安装目录可能全局可读」不构成泄露——看不到明文，换用户也解不开。
    /// </summary>
    public static string FilePath => Path.Combine(AppPaths.UserDir, FileName);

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
    /// </summary>
    private static MigrationStatus MigrateLegacyLocalAppData()
    {
        try
        {
            string target = FilePath;
            if (File.Exists(target)) return MigrationStatus.NotNeeded;

            string legacy = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TuPigVNC", FileName);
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
            File.Move(legacy, target);
            RunLog.Warn($"[credentials] 已把旧位置凭据迁移到 {target}");
            return MigrationStatus.Migrated;
        }
        catch (Exception ex)
        {
            // 旧文件存在但搬不动（被独占 / 权限不足）：不能当成功。
            // 调用方必须拒绝创建目标，否则会「遮住」还没迁移的旧数据。
            RunLog.Warn($"[credentials] 迁移旧凭据失败：{ex.GetType().Name}");
            return MigrationStatus.SourceUnavailable;
        }
    }

    /// <summary>
    /// 保存凭据。密码为空时删除该服务器的记录（等价于「不记住」）。
    /// 返回 null 成功，否则返回中文错误说明。
    /// </summary>
    public static string? Save(string server, string username, string password)
    {
        if (string.IsNullOrEmpty(server)) return "服务器地址为空，无法保存凭据。";
        try
        {
            // Protect 会多花一次 DPAPI 往返，放在锁外：加解密不依赖文件内容，
            // 提前做能缩短持有锁的时间。
            string? encrypted = null;
            if (password.Length > 0)
            {
                encrypted = Protect(password);
                if (encrypted is null) return "加密密码失败；未保存。";
            }

            // 先拿跨进程锁，再拿进程内锁：两个实例才不会被对方的
            // 「读旧文件 → 改 → 整份写回」覆盖掉。
            using var crossProcess = EnterCrossProcessLock();
            lock (Gate)
            {
                string path = FilePath;
                string? directory = Path.GetDirectoryName(path);
                if (directory is null) return "无法确定凭据目录。";
                // 旧凭据还在、只是暂时读不到时，绝不能创建目标文件——
                // 一旦创建，下次 Load 会因「目标已存在」跳过迁移，
                // 旧数据永远搬不过来（遮住旧数据）。先迁移，再落盘。
                if (MigrateLegacyLocalAppData() == MigrationStatus.SourceUnavailable)
                    return "旧凭据暂时读不到（可能被其他程序占用），请稍后重试。";
                Directory.CreateDirectory(directory);

                var records = LoadAll();
                records.RemoveAll(r => string.Equals(r.Server, server, StringComparison.OrdinalIgnoreCase));
                if (encrypted is not null)
                    records.Add(new Record(server, username, encrypted));

                string json = JsonSerializer.Serialize(records,
                    new JsonSerializerOptions { WriteIndented = true });
                WriteAtomic(path, json);
            }
            return null;
        }
        catch (Exception ex)
        {
            return $"保存凭据失败：{ex.Message}";
        }
    }

    /// <summary>读取某服务器记住的用户名和密码。没有记录或解密失败返回 null。</summary>
    public static (string Username, string Password)? Load(string server)
    {
        if (string.IsNullOrEmpty(server)) return null;
        try
        {
            using var crossProcess = EnterCrossProcessLock();
            lock (Gate)
            {
                foreach (var record in LoadAll())
                {
                    if (!string.Equals(record.Server, server, StringComparison.OrdinalIgnoreCase))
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
    {
        if (string.IsNullOrEmpty(server)) return "服务器地址为空，无法清除凭据。";
        try
        {
            using var crossProcess = EnterCrossProcessLock();
            lock (Gate)
            {
                if (MigrateLegacyLocalAppData() == MigrationStatus.SourceUnavailable)
                    return "旧凭据暂时无法访问，未清除密码，请稍后重试。";
                var records = LoadAll();
                if (records.RemoveAll(r => string.Equals(r.Server, server, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    string json = JsonSerializer.Serialize(records,
                        new JsonSerializerOptions { WriteIndented = true });
                    WriteAtomic(FilePath, json);
                }
            }
            return null;
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[credentials] {ex.GetType().Name}");
            return "清除已记住的密码失败，请稍后重试。";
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
        _ = MigrateLegacyLocalAppData();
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
