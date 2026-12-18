using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using TuPigVNC.Wpf.Services;

namespace TuPigVNC.Wpf.Dialogs;

public partial class SftpDialog : Window
{
    private CancellationTokenSource? _transfer;
    /// <summary>等待用户核对主机指纹的确认；取消/关窗时置 false（取消不等于接受）。</summary>
    private TaskCompletionSource<bool>? _trust;

    public SftpDialog()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => App.ApplyDarkTitleBar(this);
    }

    private async void Upload_Click(object sender, RoutedEventArgs e) => await StartAsync(upload: true);
    private async void Download_Click(object sender, RoutedEventArgs e) => await StartAsync(upload: false);

    private async Task StartAsync(bool upload)
    {
        if (_transfer is not null) return;
        string host = HostBox.Text.Trim();
        string user = UserBox.Text.Trim();
        string remote = RemoteBox.Text;
        if (!int.TryParse(PortBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
        {
            StatusText.Text = "请输入有效的 SSH 端口。";
            return;
        }
        if (SftpTransfer.Validate(host, user, port, remote) is { } error)
        {
            StatusText.Text = error;
            return;
        }
        if (upload && AllowUpload.IsChecked != true)
        {
            StatusText.Text = "上传可能覆盖远端同名文件；确认后请勾选许可。";
            return;
        }

        FileDialog picker = upload ? new OpenFileDialog() : new SaveFileDialog
        {
            OverwritePrompt = false,
            AddExtension = false,
        };
        if (picker.ShowDialog(this) != true) return;
        using var transfer = new CancellationTokenSource();
        _transfer = transfer;
        Fields.IsEnabled = UploadButton.IsEnabled = DownloadButton.IsEnabled = false;
        CancelButton.Content = "取消传输";
        BusyBar.Visibility = Visibility.Visible;
        StatusText.Text = upload ? "正在上传…" : "正在下载…";
        try
        {
            // 先确认主机身份：首次连接要用户核对指纹，换钥直接拒绝。
            var outcome = await SftpHostTrust.EnsureTrustedAsync(
                UserDataDir.Resolved, host, port, user, ShowTrustAsync, transfer.Token);
            if (outcome != SftpHostTrust.TrustOutcome.Proceed)
            {
                StatusText.Text = SftpHostTrust.Describe(outcome);
                return;
            }
            StatusText.Text = upload ? "正在上传…" : "正在下载…";
            await SftpTransfer.TransferAsync(
                upload, host, user, port, remote, picker.FileName, UserDataDir.Resolved, transfer.Token);
            StatusText.Text = upload ? "上传完成。" : "下载完成。";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = upload ? "已取消。远端可能留下未传完的文件。" : "已取消，未写入本地目标文件。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception or InvalidOperationException)
        {
            StatusText.Text = "传输失败。请检查 SSH 服务、主机信任、登录密钥和文件路径。本地下载不会覆盖已有文件。";
        }
        finally
        {
            _transfer = null;
            if (upload) AllowUpload.IsChecked = false;
            Fields.IsEnabled = UploadButton.IsEnabled = DownloadButton.IsEnabled = true;
            CancelButton.Content = "关闭";
            BusyBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 把指纹展示给用户并等核对结果。取消（关窗/点取消）按「不接受」处理，
    /// 绝不把取消当成默许。面板每次重新确认，不沿用上次的勾选。
    /// </summary>
    private async Task<bool> ShowTrustAsync(string fingerprint, CancellationToken token)
    {
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // _ = 明确表达「投递到 UI 线程就不管了」的意图。
        // 这里本来就该 fire-and-forget：等的是 response.Task（用户点确认），
        // 不是等 UI 线程执行完这段 lambda。写成 await 反而会多一次无谓的
        // 状态机跳转，也不该因为 lambda 抛异常而影响等待流程。
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested) { response.TrySetResult(false); return; }
            _trust?.TrySetResult(false);
            _trust = response;
            TrustFingerprintText.Text = fingerprint;
            TrustCheck.IsChecked = false;      // 每次重新确认
            TrustAccept.IsEnabled = false;
            TrustPanel.Visibility = Visibility.Visible;
            TrustCheck.Focus();
        });
        // 取消时结束等待，避免 UI 卡在一个永远不会有人点的确认上。
        // ⚠ 必须等 response.Task 完成后再 Dispose 注册，不能用 using：
        //   用 using 的话方法一返回注册就没了，点主取消按钮只 Cancel token
        //   而确认任务永远不完成，整个流程卡死。
        using var registration = token.Register(() => response.TrySetResult(false));
        try
        {
            return await response.Task.ConfigureAwait(true);
        }
        finally
        {
            // 无论怎么结束（用户点了继续/取消、还是外面取消了 token），
            // 都要把确认区收掉并摘掉等待——否则取消后面板还挂在界面上，
            // 用户会看到一个已经失效的「继续」按钮（审查发现）。
            // 收尾投递到 UI 线程，同样 fire-and-forget（见上面说明）。
            _ = Dispatcher.InvokeAsync(() =>
            {
                TrustPanel.Visibility = Visibility.Collapsed;
                if (ReferenceEquals(_trust, response)) _trust = null;
            });
        }
    }

    private void TrustCheck_Changed(object sender, RoutedEventArgs e) =>
        TrustAccept.IsEnabled = TrustCheck.IsChecked == true;   // 只有用户自己勾选才解锁

    private void TrustAccept_Click(object sender, RoutedEventArgs e)
    {
        TrustPanel.Visibility = Visibility.Collapsed;
        _trust?.TrySetResult(true);
        _trust = null;
    }

    private void TrustReject_Click(object sender, RoutedEventArgs e)
    {
        TrustPanel.Visibility = Visibility.Collapsed;
        _trust?.TrySetResult(false);
        _trust = null;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_transfer is null) Close();
        else _transfer.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        // 会话窗口关闭时，WPF 会直接关掉它拥有的窗口，不一定触发 Closing。
        _trust?.TrySetResult(false);   // 正在等核对时关窗：按「不接受」收尾
        _transfer?.Cancel();
        base.OnClosed(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_transfer is null) return;
        _transfer.Cancel();
        e.Cancel = true;
    }
}
