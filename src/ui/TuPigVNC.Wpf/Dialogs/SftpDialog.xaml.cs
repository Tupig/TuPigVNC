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
            await SftpTransfer.TransferAsync(upload, host, user, port, remote, picker.FileName, transfer.Token);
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

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_transfer is null) Close();
        else _transfer.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        // 会话窗口关闭时，WPF 会直接关掉它拥有的窗口，不一定触发 Closing。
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
