using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TuPigVNC.Wpf.Services;

internal static partial class SftpTransfer
{
    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex UserPattern();

    internal static string? Validate(string host, string user, int port, string remotePath)
    {
        if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4) &&
            !(IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
              !host.Contains('%')))
            return "请输入 SSH 主机名或 IP 地址。";
        if (host.Length == 0 || host[0] == '-' || !UserPattern().IsMatch(user))
            return "请输入有效的 SSH 主机和用户名。";
        if (port is < 1 or > 65535) return "SSH 端口必须在 1 到 65535 之间。";
        // OpenSSH 批处理有独立的分词和通配规则；只接收一个明确的绝对路径。
        if (!remotePath.StartsWith('/') || remotePath.EndsWith('/') ||
            remotePath.Any(c => char.IsControl(c) || c is '"' or '\'' or '\\' or '*' or '?' or '[' or ']'))
            return "请输入远端文件的绝对路径（以 / 开头，不使用引号、反斜杠或通配符）。";
        return null;
    }

    /// <summary>
    /// 传输单个文件。
    ///
    /// 不变量：<b>本方法里的正式 sftp 进程是主机身份的唯一安全屏障</b>。取钥预检
    /// （<see cref="SftpHostTrust"/>）只为了把指纹展示给用户并提前发现换钥；两次连接
    /// 之间服务器可能换钥，所以这里必须对着产品持久库做严格校验：
    /// <c>StrictHostKeyChecking=yes</c> + 显式 <c>UserKnownHostsFile</c>/<c>GlobalKnownHostsFile</c>
    /// + <c>HostKeyAlias</c> 与信任库存储格式一致。任何非零退出都按失败处理（fail-closed）。
    /// </summary>
    internal static Task TransferAsync(bool upload, string host, string user, int port,
        string remotePath, string localPath, string knownHostsDir, CancellationToken token)
        => TransferAsync(upload, host, user, port, remotePath, localPath, knownHostsDir,
            RealSftpProcessRunner.Instance, tempRoot: null, token);

    /// <summary>
    /// 可测重载：进程启动与临时根目录都可注入。
    /// <paramref name="tempRoot"/> 为 null 时走上传分支原有的
    /// <c>Directory.CreateTempSubdirectory</c>（生产行为一字不改）；
    /// 测试传项目内隔离目录，避免写系统 TEMP。
    ///
    /// 取消契约（如实声明，不夸大）：runner 返回后本方法**不再检查取消**。
    /// 某些交错下（取消恰好发生在 runner 返回成功之后）文件仍会落地 —— 这是
    /// **该时序下的现行行为**，不是「取消后一定落盘」的产品承诺；其他交错下
    /// 的行为由 runner 自己决定（真实实现会在返回前检查一次）。
    /// 要消除这个窗口得让取消与提交共享同一把锁，成本不值，本轮不做。
    /// </summary>
    internal static async Task TransferAsync(bool upload, string host, string user, int port,
        string remotePath, string localPath, string knownHostsDir,
        ISftpProcessRunner runner, string? tempRoot, CancellationToken token)
    {
        if (Validate(host, user, port, remotePath) is { } error) throw new ArgumentException(error);

        // 早检查客户端存在性：生产走系统 sftp.exe 时必须在这里就失败。
        // 放到 runner 里才发现的话，用户要先等完整的上传源复制（大文件几分钟）
        // 才收到「没装 OpenSSH」——错误优先级倒退（审查发现）。
        // 测试注入假 runner 时不拼系统路径，因此跳过（runner 自己负责）。
        string client = "";
        if (runner is RealSftpProcessRunner)
        {
            client = Path.Combine(Environment.SystemDirectory, "OpenSSH", "sftp.exe");
            if (!File.Exists(client)) throw new IOException("未安装 Windows OpenSSH 客户端。");
        }

        // 信任库必须已经由确认流程准备好；这里只做「存在性 + 不可被替换」的 fail-closed 检查。
        string trustDir = Path.Combine(Path.GetFullPath(knownHostsDir), "ssh-trust");
        string knownHosts = Path.Combine(trustDir, "known_hosts");
        string globalEmpty = Path.Combine(trustDir, "global_empty");
        if (!File.Exists(knownHosts))
            throw new IOException("尚未建立这台主机的信任记录。");
        // 老用户的信任库里可能只有 known_hosts、还没有 global_empty（本功能第一版
        // 只在 SaveConfirmed 路径建它）。这里补建一次，否则那些用户每次传输都会被
        // 下面的 fail-closed 检查挡住。补建是幂等的，失败不吞。
        SftpKnownHosts.EnsureGlobalEmpty(trustDir, knownHostsDir);
        // 全局库必须是空文件：存在但非空、或不可读，都不能放行——否则 ssh 可能会
        // 回落到别处的信任来源。检查与 OpenSSH 打开之间存在窗口（同用户进程可替换），
        // 这一点无法彻底消除，只能靠独立 ACL 目录降低。
        try
        {
            if (!File.Exists(globalEmpty) || new FileInfo(globalEmpty).Length != 0)
                throw new IOException("全局信任库占位文件不可用，已停止传输。");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException)
        {
            throw new IOException("无法检查全局信任库占位文件，已停止传输。", ex);
        }
        localPath = Path.GetFullPath(localPath);
        if (!upload && File.Exists(localPath)) throw new IOException("本地目标已存在，请另选文件名。");

        // 下载与目标同盘，只有完整成功后才改名；不覆盖并发创建的目标。
        // 上传分支：生产保持原样用系统临时目录；测试注入 tempRoot 时改到项目内。
        // 下载分支的临时目录天然在目标文件旁，与 tempRoot 无关，不受影响。
        string work = upload
            ? (tempRoot is null
                ? Directory.CreateTempSubdirectory("tupig-sftp-").FullName
                : Directory.CreateDirectory(Path.Combine(
                    tempRoot, "tupig-sftp-" + Guid.NewGuid().ToString("N"))).FullName)
            : Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(localPath)!,
                $".tupig-sftp-{Guid.NewGuid():N}")).FullName;
        string stagedFile = Path.Combine(work, "payload");
        try
        {
            if (upload)
            {
                await using var input = File.OpenRead(localPath);
                await using var output = new FileStream(stagedFile, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, useAsync: true);
                await input.CopyToAsync(output, token);
            }

            token.ThrowIfCancellationRequested();
            // 参数构造保留在这里（不搬进 runner）：这是「用什么参数调用 sftp」的
            // 产品决策，包含主机身份校验的四个安全相关选项，必须能被测试直接观察。
            var arguments = new List<string> { "-b", "-", "-F", "NUL",
                "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
                "-o", $"UserKnownHostsFile={knownHosts}",
                "-o", $"GlobalKnownHostsFile={globalEmpty}",
                // 查库身份与信任库存储格式严格一致，不依赖 OpenSSH 对默认端口的隐式行为。
                "-o", $"HostKeyAlias=[{host.ToLowerInvariant()}]:{port}",
                "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3", "-P",
                port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--",
                $"{user}@{(host.Contains(':') ? $"[{host}]" : host)}" };

            string command = upload ? $"put payload \"{remotePath}\"\n" : $"get \"{remotePath}\" payload\n";
            var result = await runner.RunAsync(client, arguments, work, command, token).ConfigureAwait(false);

            // 不变量：退出码非零即失败（fail-closed），绝不因为「文件好像传了」而放行。
            if (result.ExitCode != 0)
                throw new IOException("传输失败。请检查 SSH 连通性、已信任的主机密钥、登录密钥及文件权限。");
            if (!upload) File.Move(stagedFile, localPath, overwrite: false);
        }
        finally
        {
            try { File.Delete(stagedFile); Directory.Delete(work); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
