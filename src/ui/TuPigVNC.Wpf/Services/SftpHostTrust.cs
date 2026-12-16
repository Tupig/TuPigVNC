using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// SFTP 首次连接的主机身份编排：取钥预检 → 与产品信任库比对 → 需要时让用户确认 → 交给正式传输。
///
/// 不变量（改这块代码前先读）：
/// 1. <b>取钥预检不是安全屏障，正式 sftp 进程才是</b>。两次连接之间服务器可能换钥，
///    所以正式传输必须自己对着持久库做严格校验（StrictHostKeyChecking=yes +
///    UserKnownHostsFile 指持久库），不能因为预检通过就放行。
/// 2. <b>安全判据只认「非零退出 → fail-closed」</b>。stderr 文案仅用于给用户更可读的
///    提示，且只在内存里分类、用完即弃：原文不显示在界面上、不写进日志
///    （可能含主机名等环境信息，且会随系统语言/版本变化，不能当契约）。
/// 3. <b>预检的 ssh 退出码非零不代表失败</b>：认证方式全禁后，KEX 完成就必然以
///    认证失败退出。成功判据是「临时采集库里出现了恰好一条 ed25519 主机密钥，
///    且身份与请求一致」。
/// 4. 临时采集目录用完必删（含异常与取消路径），绝不残留。
/// </summary>
internal static partial class SftpHostTrust
{
    /// <summary>编排结果。调用方只在 <see cref="Proceed"/> 时允许进入正式传输。</summary>
    internal enum TrustOutcome
    {
        /// <summary>身份已确认（首次信任刚写入，或本来就已信任），可以传。</summary>
        Proceed,
        /// <summary>用户拒绝或取消了首次信任确认。</summary>
        RejectedByUser,
        /// <summary>持久库已有这台主机但密钥不同——拒绝连接，不覆盖、不自动转首次。</summary>
        KeyChanged,
        /// <summary>取钥预检失败，或信任库无法安全解析。</summary>
        ProbeFailed,
    }

    /// <summary>给用户的固定提示文案；不拼接 stderr 原文。</summary>
    internal static string Describe(TrustOutcome outcome) => outcome switch
    {
        TrustOutcome.RejectedByUser => "已取消：没有确认这台主机，未进行传输。",
        TrustOutcome.KeyChanged =>
            "这台主机的密钥已改变，已拒绝连接。产品当前不支持在界面内重新信任，请通过可信渠道人工核对主机身份。",
        TrustOutcome.ProbeFailed => "取钥失败，请检查主机地址与网络后重试。",
        _ => "",
    };

    /// <summary>确认回调：给出待核对的指纹，用户同意返回 true。</summary>
    internal delegate Task<bool> ConfirmHostKey(string sha256Fingerprint, CancellationToken token);

    /// <summary>与 ssh-keygen 一致的格式：SHA256: 前缀 + 43/44 字符无填充 base64。</summary>
    [GeneratedRegex(@"\ASHA256:[A-Za-z0-9+/]{43}=?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256FingerprintPattern();

    /// <summary>
    /// 确保 <paramref name="host"/>:<paramref name="port"/> 的身份可信。
    /// 阻塞部分（启动进程、等退出、读写磁盘）都在后台线程，UI 线程可直接 await。
    /// </summary>
    internal static async Task<TrustOutcome> EnsureTrustedAsync(
        string dataDir, string host, int port, string user,
        ConfirmHostKey confirm, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        if (string.IsNullOrWhiteSpace(dataDir)) throw new ArgumentException("缺少数据目录。", nameof(dataDir));
        if (port is < 1 or > 65535) throw new ArgumentException("SSH 端口必须在 1 到 65535 之间。", nameof(port));

        // 采集到的密钥必须是这个身份；与信任库的存储格式（端口总带括号）保持一致。
        string identity = FormatIdentity(host, port);
        string probeRoot = Path.Combine(Path.GetFullPath(dataDir), "ssh-trust", ".probe." + Guid.NewGuid().ToString("N"));
        try
        {
            var probe = await RunProbeAsync(probeRoot, host, port, user, identity, token).ConfigureAwait(false);
            if (probe is null) return TrustOutcome.ProbeFailed;
            (string encodedKey, string fingerprint) = probe.Value;

            var existing = await SftpKnownHosts.TryGetAsync(dataDir, host, port).ConfigureAwait(false);
            switch (existing.Status)
            {
                case SftpKnownHosts.TrustStatus.Invalid:
                    return TrustOutcome.ProbeFailed;
                case SftpKnownHosts.TrustStatus.Trusted:
                    // 已信任：密钥不同就是换钥，直接拒绝（不弹确认、不覆盖）。
                    return string.Equals(existing.KeyEncoded, encodedKey, StringComparison.Ordinal)
                        ? TrustOutcome.Proceed
                        : TrustOutcome.KeyChanged;
                default:
                    break;
            }

            // 首次信任：先让用户核对指纹，确认后才写库。
            bool accepted = await confirm(fingerprint, token).ConfigureAwait(false);
            if (!accepted) return TrustOutcome.RejectedByUser;

            // 取消可能发生在等待用户确认期间；保存前再看一眼最终状态，
            // 已取消就不写盘（提交点语义见 SaveConfirmed 的注释）。
            token.ThrowIfCancellationRequested();
            var saved = await SftpKnownHosts
                .SaveConfirmedAsync(dataDir, host, port, encodedKey, confirmed: true, token)
                .ConfigureAwait(false);
            return saved == SftpKnownHosts.SaveResult.KeyChanged
                ? TrustOutcome.KeyChanged
                : TrustOutcome.Proceed;
        }
        finally
        {
            TryDeleteDirectory(probeRoot);
        }
    }

    /// <summary>
    /// 跑一次「只取密钥」的握手，从临时采集库里读回唯一一条主机密钥。
    /// 返回 null 表示预检不可用（任何无法确证身份的情况）。
    /// </summary>
    private static async Task<(string EncodedKey, string Fingerprint)?> RunProbeAsync(
        string probeRoot, string host, int port, string user, string identity, CancellationToken token)
    {
        // 临时目录独立且受保护：采集库会被 ssh 直接写入，必须与持久库同等的隔离强度。
        SftpKnownHosts.PrepareIsolatedDirectoryForProbe(probeRoot);
        string knownHosts = Path.Combine(probeRoot, "known_hosts");
        string globalEmpty = Path.Combine(probeRoot, "global_empty");
        await File.WriteAllTextAsync(globalEmpty, string.Empty, token).ConfigureAwait(false);

        string ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (!File.Exists(ssh)) return null;

        var info = new ProcessStartInfo(ssh)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = probeRoot,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        // 显式隔离用户 ssh 配置与两个信任库；认证方式全禁，只走到 KEX。
        foreach (string arg in new[]
        {
            "-p", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-F", "NUL",
            "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=accept-new",
            "-o", $"UserKnownHostsFile={knownHosts}",
            "-o", $"GlobalKnownHostsFile={globalEmpty}",
            "-o", "HashKnownHosts=no",
            "-o", "UpdateHostKeys=no",
            "-o", "HostKeyAlgorithms=ssh-ed25519",
            "-o", "PreferredAuthentications=none",
            "-o", "PubkeyAuthentication=no",
            "-o", "PasswordAuthentication=no",
            "-o", "KbdInteractiveAuthentication=no",
            "-o", "ConnectTimeout=10",
            // 查库身份与持久库格式一致，不依赖 OpenSSH 对默认端口的隐式行为。
            "-o", $"HostKeyAlias={identity}",
            "--",
            $"{user}@{(host.Contains(':') ? $"[{host}]" : host)}",
            "exit",
        })
            info.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(info);
            if (process is null) return null;

            // 输出丢弃（stderr 只在内存里参与分类，绝不落盘）。
            Task stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            Task stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            try { process.StandardInput.Close(); }
            catch (IOException) { }

            try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
            }
            try { await Task.WhenAll(stdout, stderr).WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }

            // 退出码不作成功判据（认证全禁时必然非零）；只认临时库里的条目。
            return ReadProbeEntry(knownHosts, identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 从临时采集库读回唯一一条 ed25519 主机密钥，并校验身份与请求一致。
    /// 任何「多于一条 / 身份不符 / 算法不符 / 格式异常」都返回 null（fail-closed）。
    /// </summary>
    private static (string EncodedKey, string Fingerprint)? ReadProbeEntry(string knownHosts, string identity)
    {
        string content;
        try { content = File.ReadAllText(knownHosts, new UTF8Encoding(false, true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }

        string? found = null;
        int entries = 0;
        foreach (string raw in content.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            string[] fields = line.Split(' ');
            if (fields.Length != 3) return null;
            entries++;
            if (entries > 1) return null;                       // 多算法/重复写入：无法确证
            if (fields[1] != "ssh-ed25519") return null;        // 只接受与信任库相同的算法
            if (!string.Equals(fields[0], identity, StringComparison.Ordinal)) return null;
            found = fields[2];
        }
        if (found is null) return null;

        try
        {
            string fingerprint = SftpKnownHosts.ComputeSha256Fingerprint(found);
            return Sha256FingerprintPattern().IsMatch(fingerprint) ? (found, fingerprint) : null;
        }
        catch (FormatException) { return null; }
    }

    /// <summary>持久库的存储身份：端口总带括号（与 SftpKnownHosts 一致）。</summary>
    private static string FormatIdentity(string host, int port) => $"[{host.ToLowerInvariant()}]:{port}";

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
