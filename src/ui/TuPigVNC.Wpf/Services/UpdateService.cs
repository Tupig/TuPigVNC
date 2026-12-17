using System.Runtime.InteropServices;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>远程发行版信息。</summary>
internal sealed record ReleaseInfo(
    string Version, string Name, string PublishedAt, string HtmlUrl,
    string DownloadUrl, string ChecksumUrl, long Size, string Notes)
{
    /// <summary>安装包大小，用来显示"48.0 MB"这类文本；未知时为 0。</summary>
    public double SizeMegabytes => Size > 0 ? Size / 1024.0 / 1024.0 : 0;

    public bool HasUpdate(string currentVersion) =>
        UpdateService.CompareVersions(Version, currentVersion) > 0;
}

/// <summary>
/// 自动更新。所有网络和安装操作都是阻塞的（原生走 WinHTTP），
/// 调用方必须放到后台线程；本类只负责把 C ABI 包成托管类型。
///
/// 安全边界由原生侧保证：下载地址必须是 GitHub 官方域名，
/// 必须有 SHA-256 校验文件且校验通过才安装。缺校验文件时原生直接拒绝，
/// 托管侧不会绕过。
/// </summary>
internal static class UpdateService
{
    /// <summary>查询最新发行版。失败时抛 <see cref="UpdateException"/>。</summary>
    public static ReleaseInfo FetchLatest()
    {
        const int notesCapacity = 64 * 1024;
        IntPtr notes = Marshal.AllocHGlobal(notesCapacity);
        try
        {
            // 必须清零：原生侧只保证写满它要写的内容，不保证 NUL 终止。
            // 不清零时 PtrToStringUTF8 会读到未初始化内存，甚至越过缓冲区。
            Marshal.Copy(new byte[notesCapacity], 0, notes, notesCapacity);

            // 6 个定长字段现在是 byte[]（原生写的是原始 UTF-8 字节），
            // 必须分配缓冲，否则封送层没法写入。
            var info = new VncInterop.VncReleaseInfo
            {
                version = new byte[64],
                name = new byte[256],
                publishedAt = new byte[64],
                htmlUrl = new byte[1024],
                downloadUrl = new byte[1024],
                checksumUrl = new byte[1024],
                notes = notes, notesCapacity = (UIntPtr)notesCapacity,
            };
            var error = new byte[1024];
            int rc = VncInterop.vnc_check_update(ref info, error, (UIntPtr)error.Length);
            if (rc != 0)
                throw new UpdateException(DecodeError(error));

            return new ReleaseInfo(
                VncInterop.ReadFixedUtf8(info.version),
                VncInterop.ReadFixedUtf8(info.name),
                VncInterop.ReadFixedUtf8(info.publishedAt),
                VncInterop.ReadFixedUtf8(info.htmlUrl),
                VncInterop.ReadFixedUtf8(info.downloadUrl),
                VncInterop.ReadFixedUtf8(info.checksumUrl),
                info.size, Marshal.PtrToStringUTF8(notes) ?? "");
        }
        finally
        {
            Marshal.FreeHGlobal(notes);
        }
    }

    /// <summary>下载、校验并静默安装。失败抛异常，错误信息可直接展示。</summary>
    public static void DownloadAndInstall(ReleaseInfo release)
        => DownloadAndInstall(release, null, "");

    /// <summary>
    /// 实测哪条线路下载快，返回可用的镜像前缀（空串=直连）。
    ///
    /// 不变量：返回值一定是「刚刚真的拿到了官方校验文件」的线路之一；
    /// 全部不可达时返回空串走直连——直连是唯一不依赖第三方的选择，
    /// 即使慢也比连一个死掉的镜像强。
    ///
    /// 为什么不再写死一个镜像：2026-12-18 实测 ghproxy.com 已完全超时，
    /// 写死它等于每次更新先白等一轮超时再回退。逐条并发探测、取最快，
    /// 才是「默认走最快线路」的实际实现。
    /// 安全：只影响下载安装包的速度；SHA-256 仍从官方地址取并校验，
    /// 镜像投毒过不了校验。
    /// </summary>
    internal static string PickFastestMirror(string checksumUrl, IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return "";
        var gate = new object();
        var best = "";
        double bestSeconds = double.MaxValue;
        // 并发探测，每条最多等 3 秒：慢线路不该拖住整个流程。
        Parallel.ForEach(candidates, candidate =>
        {
            var url = string.IsNullOrEmpty(candidate) ? checksumUrl : candidate + checksumUrl;
            var seconds = ProbeSeconds(url);
            if (seconds < 0) return;
            lock (gate)
            {
                if (seconds < bestSeconds)
                {
                    bestSeconds = seconds;
                    best = candidate;
                }
            }
        });
        return best;
    }

    /// <summary>
    /// 探测一次真实下载耗时（秒）；连不上、超时或状态码非 2xx 返回 -1。
    /// 计的是「建连 + 拿到第一批数据」的墙钟时间，这才是用户感知的等待。
    /// </summary>
    private static double ProbeSeconds(string url)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var handler = new System.Net.Http.HttpClientHandler { AllowAutoRedirect = true };
            using var client = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
            using var response = client.Send(request, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode) return -1;
            using var stream = response.Content.ReadAsStream();
            var buffer = new byte[512];
            if (stream.Read(buffer, 0, buffer.Length) <= 0) return -1;
            clock.Stop();
            return clock.Elapsed.TotalSeconds;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// 带进度的下载安装。
    /// downloadMirror：可选的下载镜像前缀（如 "https://ghproxy.com/"），
    /// 为空表示直连 GitHub；镜像只加速下载，SHA-256 仍用官方校验文件。
    /// progress：进度回调（在下载线程调用，UI 侧需自己切 Dispatcher）。
    /// </summary>
    public static void DownloadAndInstall(ReleaseInfo release,
                                          Action<DownloadProgress>? progress,
                                          string downloadMirror)
    {
        ArgumentNullException.ThrowIfNull(release);
        // 原生侧也会拒绝空 checksumUrl；这里提前拦一次，给出更清楚的中文说明。
        if (string.IsNullOrWhiteSpace(release.ChecksumUrl))
            throw new UpdateException("该版本未提供 SHA-256 校验文件，为安全起见不自动安装；请前往发布页手动下载。");

        // 进度回调委托必须保活到原生调用返回，否则被 GC 回收后回调野指针。
        VncInterop.DownloadProgressFn? cb = null;
        if (progress is not null)
        {
            cb = (downloaded, total, phase, _) =>
                progress(new DownloadProgress(downloaded, total, phase));
        }

        var error = new byte[1024];
        int rc = VncInterop.vnc_download_and_install_ex(
            release.DownloadUrl, release.ChecksumUrl, release.Version,
            string.IsNullOrWhiteSpace(downloadMirror) ? null : downloadMirror,
            cb, IntPtr.Zero,
            error, (UIntPtr)error.Length);
        GC.KeepAlive(cb);
        if (rc != 0)
            throw new UpdateException(DecodeError(error));
    }

    /// <summary>下载进度快照。Phase：0=下载 1=校验 2=安装。Total=0 表示服务器未给总大小。</summary>
    public readonly record struct DownloadProgress(ulong Downloaded, ulong Total, int Phase)
    {
        /// <summary>百分比（0-100）；总大小未知时返回 -1（UI 显示不确定进度）。</summary>
        /// <remarks>
        /// 必须先把 Downloaded 转成 double 再乘：ulong 乘法在 Downloaded
        /// 超过 ulong.MaxValue / 100（约 184 PB）时溢出——虽然现实中到不了，
        /// 但这里更实际的问题是整数除法会把 99.9% 截成 99 而不是四舍五入，
        /// 且大数相乘容易出难查的偏差。用浮点算完再取整。
        /// </remarks>
        public int Percent => Total == 0
            ? -1
            : (int)Math.Clamp((double)Downloaded * 100.0 / Total, 0, 100);
    }

    /// <summary>语义化版本比较：a&lt;b 返回 -1，相等 0，a&gt;b 返回 1。</summary>
    public static int CompareVersions(string a, string b) =>
        VncInterop.vnc_compare_versions(a, b);

    private static string DecodeError(byte[] buffer)
    {
        int end = Array.IndexOf(buffer, (byte)0);
        if (end < 0) end = buffer.Length;
        string text = Encoding.UTF8.GetString(buffer, 0, end);
        return string.IsNullOrWhiteSpace(text) ? "更新操作失败，原因未知。" : text;
    }
}

internal sealed class UpdateException : Exception
{
    public UpdateException(string message) : base(message) { }
}
