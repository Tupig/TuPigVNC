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

    internal static async Task TransferAsync(bool upload, string host, string user, int port,
        string remotePath, string localPath, CancellationToken token)
    {
        if (Validate(host, user, port, remotePath) is { } error) throw new ArgumentException(error);
        string client = Path.Combine(Environment.SystemDirectory, "OpenSSH", "sftp.exe");
        if (!File.Exists(client)) throw new IOException("未安装 Windows OpenSSH 客户端。");
        localPath = Path.GetFullPath(localPath);
        if (!upload && File.Exists(localPath)) throw new IOException("本地目标已存在，请另选文件名。");

        // 下载与目标同盘，只有完整成功后才改名；不覆盖并发创建的目标。
        string work = upload
            ? Directory.CreateTempSubdirectory("tupig-sftp-").FullName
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
            var info = new ProcessStartInfo(client)
            {
                WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
            };
            foreach (string arg in new[] { "-b", "-", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
                "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3", "-P",
                port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--",
                $"{user}@{(host.Contains(':') ? $"[{host}]" : host)}" })
                info.ArgumentList.Add(arg);

            using var process = Process.Start(info) ?? throw new IOException("无法启动 SFTP 客户端。");
            Task stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            Task stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                string command = upload ? $"put payload \"{remotePath}\"\n" : $"get \"{remotePath}\" payload\n";
                try
                {
                    await process.StandardInput.WriteAsync(command.AsMemory(), token);
                    process.StandardInput.Close();
                }
                catch (IOException) { /* 连接提前失败：以下面的进程退出码为准。 */ }
                await process.WaitForExitAsync(token);
                await Task.WhenAll(stdout, stderr).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                    throw new IOException("传输失败。请检查 SSH 连通性、已信任的主机密钥、登录密钥及文件权限。");
                if (!upload) File.Move(stagedFile, localPath, overwrite: false);
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync();
                }
            }
        }
        finally
        {
            try { File.Delete(stagedFile); Directory.Delete(work); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
