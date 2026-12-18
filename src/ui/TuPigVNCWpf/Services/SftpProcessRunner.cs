using System.Diagnostics;
using System.IO;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>一次 sftp 进程运行的结果。</summary>
/// <param name="ExitCode">进程退出码；0 表示成功。</param>
internal readonly record struct SftpRunResult(int ExitCode);

/// <summary>
/// 跑一次 sftp 进程并等它结束。
///
/// 抽这个接口的唯一目的是**可测**：真实的 sftp 进程需要一台能连的 SSH 服务端，
/// 而主机身份校验（HostKeyAlias / 用户库隔离）和「非零退出即失败」这两条不变量
/// 恰恰要在没有服务端的环境下被验证。生产实现原样搬运原有逻辑。
///
/// 不变量（**尽力保证**，不是绝对保证——见下方真实实现的已知限制）：
/// 1. 返回前进程**应当已经退出**（正常结束或被杀），尽力不留孤儿进程。
/// 2. 取消时抛 <see cref="OperationCanceledException"/>，并尽力杀进程。
/// 3. 标准输入/输出/错误**尽力排空**，避免子进程因管道满而挂住。
///
/// ⚠️ 已知限制（不承诺消除，如实记录）：
/// - `Kill` 自身也可能失败（权限、进程已消失等），此时无法保证进程退出。
/// - 取消路径下排空任务可能来不及 await，存在短暂未排空窗口。
/// - 建立标准流时若抛异常，清理路径的覆盖不完整（沿用原实现结构）。
/// </summary>
internal interface ISftpProcessRunner
{
    /// <param name="client">sftp 可执行文件路径（存在性由实现负责检查）。</param>
    /// <param name="arguments">完整命令行参数。</param>
    /// <param name="workingDirectory">工作目录（批处理文件里的相对路径以它为基准）。</param>
    /// <param name="standardInput">写进 stdin 的批处理命令。</param>
    /// <param name="token">取消令牌。</param>
    Task<SftpRunResult> RunAsync(string client, IReadOnlyList<string> arguments,
        string workingDirectory, string standardInput, CancellationToken token);
}

/// <summary>
/// 生产实现：真实启动 sftp 进程。
///
/// ⚠️ 本类是把原先内联在 <see cref="SftpTransfer.TransferAsync"/> 里的逻辑
/// **原样搬过来的**。代码搬迁不构成行为等价的证明——取消、杀进程树、
/// 输出排空这几条语义**未经独立测试验证**（要验就得真跑 sftp，受限于
/// 可用的 SSH 服务端）。改动这里时按「未验证代码」对待。
/// </summary>
internal sealed class RealSftpProcessRunner : ISftpProcessRunner
{
    internal static readonly RealSftpProcessRunner Instance = new();

    public async Task<SftpRunResult> RunAsync(string client, IReadOnlyList<string> arguments,
        string workingDirectory, string standardInput, CancellationToken token)
    {
        // 存在性检查放在这里：这样测试注入替身时完全不会碰到系统路径。
        if (!File.Exists(client)) throw new IOException("未安装 Windows OpenSSH 客户端。");

        var info = new ProcessStartInfo(client)
        {
            WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (string arg in arguments) info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new IOException("无法启动 SFTP 客户端。");
        Task stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        Task stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            try
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), token);
                process.StandardInput.Close();
            }
            catch (IOException) { /* 连接提前失败：以下面的进程退出码为准。 */ }
            await process.WaitForExitAsync(token);
            await Task.WhenAll(stdout, stderr).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return new SftpRunResult(process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                // Kill 可能失败（权限不足、进程刚消失等）。**不能**靠 catch Exception
                // 然后无界 await——进程若还活着，那个等待会永久挂住。
                // 这里给等待加硬上限：超时就如实报告「未能终止」，不假装清理成功。
                try { process.Kill(entireProcessTree: true); }
                catch (Exception) { /* 下面用 HasExited 复查，不靠这个异常 */ }

                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 5 秒内没退出：进程可能仍然存活。如实抛出，让调用方知道
                    // 「有孤儿进程风险」，而不是静默返回一个看起来干净的结果。
                    throw new IOException(
                        "SFTP 客户端进程未能在超时内终止，可能残留后台进程。");
                }
            }
        }
    }
}
