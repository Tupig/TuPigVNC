using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 远程剪贴板与 Windows 剪贴板的双向同步。
///
/// 语义对照原版 <c>Viewport::handleClipboardChange</c> /
/// <c>handleClipboardAnnounce</c> / <c>handleClipboardData</c>：
/// <list type="bullet">
/// <item>仅查看模式完全不参与剪贴板。</item>
/// <item>只处理纯文本；非文本内容忽略，不当作空文本发出去。</item>
/// <item>会话窗口失焦时本地变化不同步到远端，避免后台复制的敏感内容泄露。</item>
/// <item>远端写入本机剪贴板后的一小段时间内，本地变化不再回传（防回环）。</item>
/// <item>断线时只清空「本次会话确实收到过远端内容」的剪贴板，
///       不会无故清掉用户自己复制的东西。</item>
/// </list>
/// WPF 没有跨进程的剪贴板变更事件，所以用 Win32 的
/// <c>AddClipboardFormatListener</c> 监听 <c>WM_CLIPBOARDUPDATE</c>；
/// 所有 Windows 剪贴板访问都必须回到 UI 线程（STA）。
/// </summary>
internal sealed class ClipboardBridge : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    /// <summary>远端写入本机后，这段时间内的本地变化视为回环。</summary>
    private static readonly TimeSpan LoopbackWindow = TimeSpan.FromMilliseconds(500);

    private readonly VncSession _session;
    private readonly bool _viewOnly;
    private readonly bool _accept;
    private readonly bool _send;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _loopbackTimer;
    private HwndSource? _source;
    private bool _remoteWrite;
    private bool _receivedRemote;
    private bool _hasFocus = true;
    // Dispose 在 UI 线程写，OnRemoteAnnounce/OnRemoteRequest 在网络线程读。
    // volatile 保证读到最新值，省得最坏情况下多投递一次 BeginInvoke
    // （lambda 里还会再查一次，不会出错，但严格说是 data race）。
    private volatile bool _disposed;

    /// <summary>
    /// 最近一次由远端写入本机剪贴板的内容哈希。
    ///
    /// 为什么不能只靠 <c>_remoteWrite</c> 时间窗：
    /// 某些程序（Office、部分输入法）不是同步写剪贴板，而是延迟几百毫秒
    /// 后才真正落地，此时时间窗早已关闭，系统补发的 <c>WM_CLIPBOARDUPDATE</c>
    /// 会让这份内容被当作「用户复制」再发回远端，形成 A→B→A 无限循环。
    /// 用内容哈希做第二道闸门：只要当前剪贴板内容与上次远端写入的一致，
    /// 就认定是回环，无论隔了多久。
    /// </summary>
    private byte[]? _lastRemoteHash;

    public ClipboardBridge(VncSession session, bool viewOnly, bool accept, bool send,
        Dispatcher dispatcher)
    {
        _session = session;
        _viewOnly = viewOnly;
        _accept = accept && !viewOnly;
        _send = send && !viewOnly;
        _dispatcher = dispatcher;
        // 用局部变量而不是字段避免"可能为空"的警告：定时器回调只在自己活着时触发。
        DispatcherTimer? timer = null;
        timer = new DispatcherTimer(LoopbackWindow, DispatcherPriority.Background,
            (_, _) => { timer?.Stop(); _remoteWrite = false; }, dispatcher);
        _loopbackTimer = timer;
    }

    /// <summary>
    /// 开始监听。必须在 UI 线程上、且窗口已有 HWND 时调用。
    /// </summary>
    public void Start(Window window)
    {
        if (_viewOnly || _disposed) return;
        _source = PresentationSource.FromVisual(window) as HwndSource;
        if (_source is not null)
        {
            _source.AddHook(WndProc);
            AddClipboardFormatListener(_source.Handle);
        }

        if (_accept)
        {
            _session.ClipboardReceived += OnRemoteClipboard;
            // 扩展剪贴板：服务器通知远端内容有变化 → 主动拉取。
            // 没有这两条订阅，新版 TigerVNC 的剪贴板完全不通。
            _session.ClipboardAnnounced += OnRemoteAnnounce;
            _session.ClipboardRequested += OnRemoteRequest;
            // 告知服务器我们的剪贴板为空，让它有机会推送当前内容。
            _session.AnnounceClipboard(false);
        }
    }

    /// <summary>远端剪贴板有变化：有内容就拉取，清空则什么都不做（不覆盖本地）。</summary>
    private void OnRemoteAnnounce(bool available)
    {
        if (_disposed || !_accept || !available) return;
        try { _session.RequestClipboard(); }
        catch (Exception) { /* 连接刚断时可能失败，不算错误。 */ }
    }

    /// <summary>服务器要求我们发送本地剪贴板，语义同 <see cref="PushLocalClipboard"/>。</summary>
    private void OnRemoteRequest()
    {
        // 必须切回 Dispatcher：本回调由原生核心在网络线程（MTA）触发，
        // 而 PushLocalClipboard → GetLocalText → Clipboard.GetDataObject
        // 要求 STA，MTA 线程直接调会抛 ThreadStateException，被
        // PushLocalClipboard 的 catch 吞成静默 no-op——服务器主动索取
        // 剪贴板（TigerVNC 新版默认走这条路）永远推不上去且无日志。
        // 和 OnRemoteClipboard 保持一致。
        if (_disposed || !_accept) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            // 服务器主动要，说明它确实需要这份数据，焦点检查仍需遵守——
            // 失焦期间不能把用户后来复制的内容泄露出去。
            PushLocalClipboard();
        });
    }

    /// <summary>会话窗口获得/失去焦点。失焦期间本地变化不同步到远端。</summary>
    public void SetFocus(bool focused)
    {
        if (_viewOnly) return;
        _hasFocus = focused;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE) PushLocalClipboard();
        return IntPtr.Zero;
    }

    /// <summary>本地剪贴板变化 → 远端。失焦、仅查看、关闭发送时都不回传。</summary>
    private void PushLocalClipboard()
    {
        if (_disposed || _viewOnly || !_send || !_hasFocus)
        {
            // 排查「本机复制没发出去」：到底是哪个开关挡住了。
            RunLog.Debug($"剪贴板→远端 跳过：disposed={_disposed} viewOnly={_viewOnly} "
                + $"send={_send} hasFocus={_hasFocus}");
            return;
        }
        // 这次变化是远端写入触发的，不能再回传，否则会无限循环。
        if (_remoteWrite) return;

        string? text;
        try { text = GetLocalText(); }
        catch (Exception ex)
        {
            RunLog.Warn($"剪贴板→远端 读取本机失败：{ex.GetType().Name}: {ex.Message}");
            return;
        }
        if (text is null || text.Length == 0) return;

        // 第二道闸门：内容哈希与上次远端写入一致 → 是延迟落盘补发的回环，吞掉。
        // 时间窗之外的这层判断，专门挡「异步写剪贴板」的循环。
        if (_lastRemoteHash is { } hash && HashEquals(hash, text))
            return;

        // 先发纯文本：这是任何对端都能消费的兜底。
        // 为什么不能只发富格式：标准 TigerVNC 服务端的 clipboardProvide
        // 开头就 `if (!(flags & clipboardUTF8)) return;`——只带 HTML/RTF
        // 位的 Provide 会被整条丢弃，连纯文本都进不了对端剪贴板，
        // 往 Notepad 粘贴是空的。所以文本必须单独发，富格式只当增强。
        //
        // 换行必须规范成 LF：Windows 剪贴板（CF_UNICODETEXT）按约定用 CRLF，
        // 而 CMsgWriter::writeClientCutText 第一行就是
        //   if (strchr(str, '\r')) throw std::invalid_argument(...)
        // ——「不支持扩展剪贴板」的服务器（ARD、老 TightVNC）走这条 else 分支，
        // 复制任意多行文本就抛异常 → 核心 reportError(fatal) → 直接断线。
        // 单行文本不触发，所以很容易漏测。
        // 注意：支持 clipboardProvide 的服务器走 convertCRLF（要 CRLF），
        // 这里只规范化送进 SendClipboard 的这份，两条路径互不影响。
        text = NormalizeLineEndings(text);
        RunLog.Debug($"剪贴板→远端 发送 {text.Length} 字符："
            + (text.Length > 40 ? text[..40] + "…" : text));
        _session.SendClipboard(text);

        // 再尝试富格式：对不支持的对端是无害 no-op（不覆盖已发的文本）。
        TryPushRichFormat();
    }

    /// <summary>
    /// 尝试把本地剪贴板的富格式发到远端。
    /// 注意：标准 TigerVNC 服务端只消费 UTF8 段，富格式段会被忽略；
    /// 这里只对能识别富格式的对端有意义，纯文本已在调用方单独发过。
    /// </summary>
    private void TryPushRichFormat()
    {
        try
        {
            var data = Clipboard.GetDataObject();
            if (data is null) return;

            // HTML 优先（网页复制最常见的富格式）。
            //
            // 必须取原始字节，不能先取 string 再编码回去：CF_HTML 是带
            // 版本头的字节流（StartFragment/EndFragment 是**字节**偏移），
            // WPF 把 string 还给你时已经用某种编码解过一次，再按 UTF-8
            // 编回去就是双重编码——中文 HTML 直接乱码，偏移也错位。
            // MemoryStream / byte[] 才是原样字节，两种类型都要认。
            if (data.GetDataPresent(DataFormats.Html)
                && TryGetRawBytes(data, DataFormats.Html) is { Length: > 0 } html)
            {
                _session.SendClipboardData(VncSession.ClipboardHtml, html);
            }

            // RTF 次之（Word 等办公软件）。同样取原始字节：RTF 里可能有
            // 原始高位字节（é、带重音的拉丁字母），走 string 往返会被
            // 转码破坏。取不到字节时才退回 Latin1（原样保留 0..255）。
            if (data.GetDataPresent(DataFormats.Rtf))
            {
                if (TryGetRawBytes(data, DataFormats.Rtf) is { Length: > 0 } rtf)
                    _session.SendClipboardData(VncSession.ClipboardRtf, rtf);
                else if (data.GetData(DataFormats.Rtf) is string rtfText && rtfText.Length > 0)
                    _session.SendClipboardData(VncSession.ClipboardRtf, Encoding.Latin1.GetBytes(rtfText));
            }
        }
        catch (Exception ex)
        {
            // 剪贴板被占用或格式读取失败时跳过（纯文本已发过）。
            // 记进日志而不是只写 Debug：发布版排查「富格式没同步」时
            // Debug 输出根本看不到。
            RunLog.Warn($"剪贴板→远端 富格式发送失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 从剪贴板数据对象取某格式的原始字节。WPF 对 CF_HTML / RTF 这类
    /// 「自定义格式」可能返回 <c>MemoryStream</c>、<c>byte[]</c> 或
    /// <c>string</c>；前两者是原样字节，后者已经过一次编码转换。
    /// 取不到原样字节时返回 null，调用方自行决定怎么降级。
    /// </summary>
    private static byte[]? TryGetRawBytes(IDataObject data, string format)
    {
        object? raw = data.GetData(format);
        return raw switch
        {
            MemoryStream ms => ms.ToArray(),
            byte[] bytes => bytes,
            _ => null,
        };
    }

    private void OnRemoteClipboard(string text)
    {
        if (_disposed || !_accept)
        {
            RunLog.Debug($"剪贴板←远端 跳过：disposed={_disposed} accept={_accept}");
            return;
        }
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            // 空文本代表服务器剪贴板被清空，不覆盖本地内容。
            // 也不能把它算作「本会话同步过远端内容」——否则断开时会清掉
            // 用户自己复制的、与会话无关的东西。
            if (text.Length == 0) return;
            if (!_hasFocus)     // 失焦时收到也不写本机，避免后台篡改用户剪贴板。
            {
                RunLog.Debug("剪贴板←远端 跳过：会话窗口未获焦点（_hasFocus=false）");
                return;
            }
            RunLog.Debug($"剪贴板←远端 收到 {text.Length} 字符："
                + (text.Length > 40 ? text[..40] + "…" : text));

            _remoteWrite = true;
            _loopbackTimer.Stop();
            _loopbackTimer.Start();
            try
            {
                SetLocalText(text);
                // 只有确实写进了本机剪贴板，断开时才该清空它。
                _receivedRemote = true;
                // 记下这份内容的哈希，供时间窗之外的延迟回环判断用。
                _lastRemoteHash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            }
            catch (Exception) { _remoteWrite = false; _loopbackTimer.Stop(); }
        });
    }

    /// <summary>比较当前文本的 SHA-256 与记录的远端哈希是否一致。</summary>
    private static bool HashEquals(byte[] hash, string text)
    {
        byte[] current = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return CryptographicOperations.FixedTimeEquals(hash, current);
    }

    /// <summary>
    /// 只清空「本次会话确实同步过远端内容」的剪贴板。
    /// 先置位回环标记，防止这次清空被当成用户复制再发回远端。
    /// </summary>
    public void ClearOnDisconnect()
    {
        if (_disposed || _viewOnly || !_receivedRemote) return;
        _remoteWrite = true;
        try { SetLocalText(""); }
        catch (Exception) { /* 别的程序占着剪贴板时放弃清空，但会话结束不受影响。 */ }
        finally
        {
            _remoteWrite = false;
            // 会话结束，远端哈希不再有意义。不清掉的话，用户下次
            // 恰好复制了和上次远端相同的内容会被误判成回环而吞掉。
            _lastRemoteHash = null;
        }
    }

    /// <summary>
    /// 把 CRLF / 单独 CR 统一成 LF。
    ///
    /// Windows 剪贴板（CF_UNICODETEXT）按约定用 CRLF，而
    /// <c>CMsgWriter::writeClientCutText</c> 第一行就拒绝任何 '\r'
    /// （抛 std::invalid_argument）。「不支持扩展剪贴板」的服务器走
    /// 这条 else 分支，不规范化就是复制多行文本必定断线。
    ///
    /// 单独 CR（老 Mac 风格）也一并转成 LF：协议层只认 LF，留 CR
    /// 一样会触发上面的异常。
    /// </summary>
    internal static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>OpenClipboard 被别的程序占用（ERROR_ACCESS_DENIED）的 HRESULT。</summary>
    /// 用 static readonly 而非 const：const 会被内联进调用方程序集，
    /// 测试工程引用的发布 DLL 里就查不到这个符号（CS0117）。
    internal static readonly int ClipbrdCantOpen = unchecked((int)0x800401D0);

    /// <summary>
    /// 访问系统剪贴板，遇到「被别人占着」时退避重试。
    ///
    /// Windows 的剪贴板是全局单例资源：只要任意进程调了 OpenClipboard
    /// 还没 CloseClipboard，其他进程就会拿到 ERROR_ACCESS_DENIED。剪贴板
    /// 管理器、RDP 客户端、杀毒软件都会短暂持有它。不重试的话，用户在这
    /// 种时刻复制/粘贴就是直接失败——这不是理论问题，实机必现。
    ///
    /// 总等待时间控制在 ~150ms：够跨过一次典型的短暂占用，又不会让
    /// UI 线程卡到用户能感知。长期被占用（例如剪贴板管理器死循环）时
    /// 仍然放弃，交给调用方决定怎么提示。
    /// </summary>
    internal static T WithClipboardRetry<T>(Func<T> access, int attempts = 5)
    {
        int delay = 10; // 10 + 20 + 30 + 40 = 100ms 退避
        for (int i = 0; ; i++)
        {
            try
            {
                return access();
            }
            catch (COMException ex) when (ex.HResult == ClipbrdCantOpen && i < attempts - 1)
            {
                Thread.Sleep(delay);
                delay += 10;
            }
        }
    }

    private static string? GetLocalText() => WithClipboardRetry(() =>
    {
        var data = Clipboard.GetDataObject();
        return data is not null && data.GetDataPresent(DataFormats.UnicodeText)
            ? data.GetData(DataFormats.UnicodeText) as string
            : null;
    });

    private static void SetLocalText(string text) => WithClipboardRetry(() =>
    {
        Clipboard.SetText(text);
        return true;
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loopbackTimer.Stop();
        if (_source is not null)
        {
            RemoveClipboardFormatListener(_source.Handle);
            _source.RemoveHook(WndProc);
            _source = null;
        }
        if (_accept)
        {
            _session.ClipboardReceived -= OnRemoteClipboard;
            _session.ClipboardAnnounced -= OnRemoteAnnounce;
            _session.ClipboardRequested -= OnRemoteRequest;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
