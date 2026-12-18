using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace TuPigVNC.Wpf.Services;

/// <summary>产品独立的 SSH 主机信任库；不读取或修改系统 SSH 信任库。</summary>
internal static class SftpKnownHosts
{
    internal enum SaveResult { Added, AlreadyTrusted, KeyChanged }
    internal enum TrustStatus { Trusted, NotFound, Invalid }
    internal readonly record struct TryGetResult(TrustStatus Status, string? KeyEncoded);

    // 不变量：读取与保存使用同一跨进程锁；无法解析的库绝不能当成首次信任。
    internal static Task<TryGetResult> TryGetAsync(string directory, string host, int port) =>
        Task.Run(() => TryGet(directory, host, port));

    private static TryGetResult TryGet(string root, string host, int port)
    {
        string identity = FormatHost(host, port);
        using var mutex = new Mutex(false, MutexNameForTest);
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new TimeoutException("等待主机信任库锁超时。");
            try
            {
                string directory = Path.Combine(Path.GetFullPath(root), "ssh-trust");
                string path = Path.Combine(directory, "known_hosts");
                RejectReparseChain(path, root);
                string content;
                try { content = File.ReadAllText(path, new UTF8Encoding(false, true)); }
                catch (FileNotFoundException) { return new(TrustStatus.NotFound, null); }
                catch (DirectoryNotFoundException) { return new(TrustStatus.NotFound, null); }
                var entries = Parse(content);
                return entries.TryGetValue(identity, out string? key)
                    ? new(TrustStatus.Trusted, key)
                    : new(TrustStatus.NotFound, null);
            }
            catch (IOException) { return new(TrustStatus.Invalid, null); }
            catch (UnauthorizedAccessException) { return new(TrustStatus.Invalid, null); }
            catch (DecoderFallbackException) { return new(TrustStatus.Invalid, null); }
            catch (ArgumentException) { return new(TrustStatus.Invalid, null); }
            catch (NotSupportedException) { return new(TrustStatus.Invalid, null); }
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    }
    // 默认值也是生产锁名；测试仅在隔离作用域内替换并恢复。
    internal static string MutexNameForTest { get; set; } = @"Local\TuPigVNC-known-hosts";
    private static readonly Regex HostPattern = new(@"\A[A-Za-z0-9._:-]+\z", RegexOptions.CultureInvariant);
    // TODO：非 Ed25519 主机密钥提示随连接流程接入一起实现。
    // 接入前须先决定是否支持多算法；当前模块仅支持 Ed25519，
    // 不得承诺本次连接仍可继续或下次重新确认即可连接。
    private const string Algorithm = "ssh-ed25519";
    internal static Action<string>? SetDirectoryAclForTest { get; set; }

    // 只检查数据目录及其下路径；数据目录上层的安装位置不在检查范围。
    // 不保证检查后到使用前不被并发替换；ACL 不隔离同用户其他进程。
    private static void RejectReparseChain(string path, string root)
    {
        string boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string? current = Path.GetFullPath(path);
        while (current is not null)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("信任库路径包含链接，已拒绝使用。");
            }
            // 仅允许路径尚未创建；其余属性读取错误均抛出，无法确认就拒绝。
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            if (string.Equals(current, boundary, StringComparison.OrdinalIgnoreCase)) return;
            current = Path.GetDirectoryName(current);
        }
        throw new IOException("信任库路径超出数据目录。");
    }

    private static string PrepareDirectory(string root)
    {
        string directory = Path.Combine(Path.GetFullPath(root), "ssh-trust");
        RejectReparseChain(directory, root);
        Directory.CreateDirectory(directory);
        RejectReparseChain(directory, root);
        if (SetDirectoryAclForTest is { } setAcl) setAcl(directory);
        else
        {
            var sid = WindowsIdentity.GetCurrent().User ?? throw new IOException("无法确定当前用户，拒绝使用信任目录。");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(sid);
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(security);
        }
        RejectReparseChain(directory, root);

        // 正式传输要求显式指定 GlobalKnownHostsFile（禁止回落到系统/用户的全局库），
        // 但 OpenSSH 不接受空值，必须给一个真实存在的空文件。放在同一个受保护目录里。
        EnsureGlobalEmpty(directory, root);
        return directory;
    }

    /// <summary>
    /// 保证 ssh-trust 目录下有一个空的 global_empty。幂等：已存在且为空就什么都不做。
    ///
    /// 为什么单独抽出来：除了 SaveConfirmed 路径，**正式传输前也要调一次**——
    /// 老用户可能已有 known_hosts 但还没有 global_empty（本功能第一版没建它），
    /// 那条路径不经过 SaveConfirmed，只在传输前补就会被 fail-closed 挡住。
    /// 并发安全：用 CreateNew 捕获 IOException 后复查，绝不覆盖已有的非空文件。
    /// </summary>
    internal static void EnsureGlobalEmpty(string trustDirectory, string root)
    {
        string globalEmpty = Path.Combine(trustDirectory, "global_empty");
        RejectReparseChain(globalEmpty, root);
        try
        {
            using var stream = new FileStream(globalEmpty, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException)
        {
            // 已存在（或另一个进程刚创建）：只要它确实是空文件就接受；
            // 非空/不可读都交给调用方的 fail-closed 检查去拒绝，这里不掩盖。
            if (!File.Exists(globalEmpty)) throw;
        }
        RejectReparseChain(globalEmpty, root);
    }

    // 不变量：未确认的密钥不能写入；无法安全解析或已有密钥不同，原文件保持不变。
    // 同一跨进程锁内完成读取、比对、写入；调用方通过 Task.Run 将等待移出 UI 线程。
    internal static Task<SaveResult> SaveConfirmedAsync(string directory, string host, int port,
        string encodedKey, bool confirmed) =>
        SaveConfirmedAsync(directory, host, port, encodedKey, confirmed, CancellationToken.None);

    internal static Task<SaveResult> SaveConfirmedAsync(string directory, string host, int port,
        string encodedKey, bool confirmed, CancellationToken token) =>
        Task.Run(() => SaveConfirmed(directory, host, port, encodedKey, confirmed, token));

    private static SaveResult SaveConfirmed(string directory, string host, int port, string encodedKey, bool confirmed, CancellationToken token)
    {
        if (!confirmed) throw new InvalidOperationException("用户尚未确认主机指纹。");
        string identity = FormatHost(host, port);
        ValidateKey(encodedKey);
        using var mutex = new Mutex(false, MutexNameForTest);
        bool acquired = false;
        try
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (!acquired)
            {
                token.ThrowIfCancellationRequested();
                var remaining = TimeSpan.FromSeconds(10) - deadline.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("等待主机信任库锁超时。");
                try { acquired = mutex.WaitOne(remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100)); }
                catch (AbandonedMutexException) { acquired = true; }
            }
            token.ThrowIfCancellationRequested();
            string root = directory;
            directory = PrepareDirectory(root);
            string path = Path.Combine(directory, "known_hosts");
            RejectReparseChain(path, root);
            string content;
            try { content = File.ReadAllText(path, new UTF8Encoding(false, true)); }
            catch (FileNotFoundException) { content = ""; }
            var entries = Parse(content);
            if (entries.TryGetValue(identity, out string? existing))
                return existing == encodedKey ? SaveResult.AlreadyTrusted : SaveResult.KeyChanged;
            string line = $"{identity} {Algorithm} {encodedKey}\n";
            string updated = content + (content.Length > 0 && !content.EndsWith('\n') ? "\n" : "") + line;
            // 提交点：此检查通过后的取消不撤销写入，也不保证 Cancel 返回后不再写盘。
            token.ThrowIfCancellationRequested();
            WriteAtomic(path, updated);
            return SaveResult.Added;
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    }

    private static string FormatHost(string host, int port)
    {
        if (port is < 1 or > 65535 || string.IsNullOrEmpty(host) || !HostPattern.IsMatch(host))
            throw new ArgumentException("无效的 SSH 主机或端口。");
        if (host.Contains(':') && (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6))
            throw new ArgumentException("无效的 SSH 主机地址。");
        if (!host.Contains(':') && Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            throw new ArgumentException("无效的 SSH 主机地址。");
        return $"[{host.ToLowerInvariant()}]:{port}";
    }

    private static Dictionary<string, string> Parse(string content)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string raw in content.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            string[] fields = line.Split(' ');
            if (fields.Length != 3 || fields[1] != Algorithm || !fields[0].StartsWith('['))
                throw InvalidStore();
            int end = fields[0].LastIndexOf("]:" , StringComparison.Ordinal);
            if (end <= 1 || !int.TryParse(fields[0][(end + 2)..], out int port)) throw InvalidStore();
            string identity;
            try { identity = FormatHost(fields[0][1..end], port); ValidateKey(fields[2]); }
            catch (ArgumentException) { throw InvalidStore(); }
            if (identity != fields[0] || !entries.TryAdd(identity, fields[2])) throw InvalidStore();
        }
        return entries;
    }

    private static IOException InvalidStore() => new("信任库内容无法安全解析，已停止使用，请人工检查。");

    /// <summary>
    /// 计算 Ed25519 主机密钥的 SHA-256 指纹，格式与 <c>ssh-keygen -lf</c> 完全一致
    /// （<c>SHA256:</c> + 44 字符无填充 base64），用户可直接与服务器上打印的指纹逐字比对。
    /// 哈希输入是同一段 51 字节 wire 数据（uint32 长度 + 算法名 + uint32 长度 + 32 字节公钥）。
    /// </summary>
    internal static string ComputeSha256Fingerprint(string encodedKey)
    {
        ValidateKey(encodedKey);   // 非法密钥在这里抛 ArgumentException，不返回可疑指纹
        byte[] digest = System.Security.Cryptography.SHA256.HashData(Convert.FromBase64String(encodedKey));
        return "SHA256:" + Convert.ToBase64String(digest).TrimEnd('=');
    }

    /// <summary>
    /// 为一次性取钥预检准备独立目录：与持久库同等的「禁继承 ACL + 仅当前用户」隔离。
    /// 预检目录里会被 ssh 直接写入采集到的密钥，隔离强度不能比持久库弱。
    /// </summary>
    internal static void PrepareIsolatedDirectoryForProbe(string directory)
    {
        Directory.CreateDirectory(directory);
        if (SetDirectoryAclForTest is { } setAcl) { setAcl(directory); return; }
        var sid = WindowsIdentity.GetCurrent().User ?? throw new IOException("无法确定当前用户，拒绝使用预检目录。");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(sid);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
    }

    private static void ValidateKey(string value)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value); }
        catch (FormatException) { throw new ArgumentException("无效的主机密钥。"); }
        // SSH wire 格式：uint32 长度 + 算法名 + uint32 长度 + 32 字节公钥。
        byte[] prefix = { 0, 0, 0, 11, 115, 115, 104, 45, 101, 100, 50, 53, 53, 49, 57, 0, 0, 0, 32 };
        if (bytes.Length != 51 || !bytes.AsSpan(0, 19).SequenceEqual(prefix) || Convert.ToBase64String(bytes) != value)
            throw new ArgumentException("无效的 Ed25519 主机密钥。");
    }

    private static void WriteAtomic(string path, string content)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            { writer.Write(content); writer.Flush(); stream.Flush(true); }
            for (int attempt = 1; ; attempt++)
            {
                try { if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path); return; }
                catch (IOException) when (attempt < 5) { Thread.Sleep(100 << (attempt - 1)); }
                catch (UnauthorizedAccessException) when (attempt < 5) { Thread.Sleep(100 << (attempt - 1)); }
            }
        }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
