using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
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
    private readonly Func<string?> _getText;
    private readonly Action<string> _setText;
    private Func<uint>? _clipboardSequence;
    private Func<IDataObject?>? _getRichData;
    internal event Action<string>? UnsupportedLocalContent;
    private uint? _sequenceAtBlur;
    private uint? _remoteSequence;
    private string? _textAtBlur;
    private bool _blurSnapshotValid;
    private sealed record ClipboardOffer(string Text, uint? Sequence);
    private volatile ClipboardOffer? _offer;
    private readonly DispatcherTimer _loopbackTimer;
    private HwndSource? _source;
    private bool _remoteWrite;
    private readonly bool _systemClipboard;
    private WindowsClipboard.Ownership? _ownership;
    private bool _hasFocus = true;

    /// <summary>
    /// 失焦暂存的远端富格式（RTF / HTML 字节），与 <c>_pendingRemoteText</c> 配套。
    /// null = 远端没给富格式（纯文本）。
    /// </summary>
    private (byte[]? Rtf, byte[]? Html)? _pendingRemoteRich;

    /// <summary>
    /// 远端「一次复制」的文本与富格式配对状态（#48）。
    ///
    /// 不变量：纯文本与富格式必须同属一次复制；配对取走后待配对区清空。
    /// 详见 <see cref="RemoteRichPairing"/>。
    /// </summary>
    private readonly Services.RemoteRichPairing _pairing = new();

    /// <summary>
    /// Apple 通道暂存的富格式（RTF / HTML），等待与纯文本配对。
    ///
    /// 不变量：取走后必须清空，否则会被下一次复制误用。
    /// 详见 <see cref="Services.RemoteRichPairing"/>。
    /// </summary>
    private Services.RemoteRichPairing.Rich? _pendingAppleRich;

    /// <summary>取走暂存的 Apple 富格式（取走后清空）。</summary>
    private Services.RemoteRichPairing.Rich? TakePendingAppleRich()
    {
        var rich = _pendingAppleRich;
        _pendingAppleRich = null;
        return rich;
    }

    /* 不变量（可判定，活 2）：本机剪贴板变化因「会话窗口不在前台」被跳过
       时，此标志必须被置位且到下次成功推送前保持置位；任何其它跳过原因
       （viewOnly/关发送/disposed）不得置位它。UI 用它提示「复制了但没发
       过去」，静默丢弃=用户以为产品坏了（2026-12-14 实测撞到）。 */
    private bool _skippedPushWhileBlurred;

    /// <summary>失焦期间本机复制被跳过后置位；UI 读取并显示提示。
    /// 成功推送或重置焦点状态后清零。只读诊断面。</summary>
    internal bool SkippedPushWhileBlurred => _skippedPushWhileBlurred;

    /// <summary>
    /// UI 展示过「失焦期间复制未发送」的提示后调用，把标志清掉，
    /// 避免每次切回前台都重复提示。
    ///
    /// 不变量（可判定）：调用后 <see cref="SkippedPushWhileBlurred"/> 必须为 false，
    /// 且在同一次失焦周期内重复调用是幂等的（不会重新置 true）。
    /// </summary>
    internal void ClearSkippedPushNotice() => _skippedPushWhileBlurred = false;

    /// <summary>
    /// 剪贴板同步状态报告（活 2，UI 状态栏消费）。
    /// 措辞纪律：只陈述观察（「未收到」「已发出」），不说「不支持」。
    ///
    /// 2026-12-18 删除：这里原来是个 event Action&lt;string&gt; ClipboardStatusReport，
    /// 但全项目没有任何订阅者、也没有任何触发点——实际的状态报告走的是
    /// UnsupportedLocalContent 委托（见 ReportUnsupportedLocalContent）。
    /// 留着它只会让编译器报 CS0067（事件从未使用）。
    /// </summary>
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

    /// <summary>
    /// 最近一次「本机 → 远端」发送的内容哈希。
    ///
    /// 为什么需要：窗口重新获得焦点时会主动补推一次本机剪贴板（见
    /// <see cref="SetFocus"/>），但大多数时候剪贴板内容没变——不判重的话
    /// 每次 Alt+Tab 回来都往远端重发一遍同样的文本，白占带宽。
    /// </summary>
    private byte[]? _lastSentHash;

    /// <summary>
    /// 最近一次由远端写入本机剪贴板的图片（PNG 字节）哈希。
    ///
    /// 图片防回环的第二道闸门（与文本 <see cref="_lastRemoteHash"/> 对应）：
    /// 远端图片写进本机剪贴板后，若剪贴板没被用户改动又触发一次发送，
    /// 同一张图不得原样发回去。原生侧另有指纹回环判定兜底，
    /// 这里在托管层提前挡住，省一次无用的入队。
    /// </summary>
    private byte[]? _lastRemoteImageHash;

    /// <summary>
    /// 失焦期间收到的远端剪贴板内容，等窗口回到前台再落地。
    ///
    /// 为什么不能像原来那样直接丢弃：用户最主流的操作是「在别的程序里
    /// 复制 → 切回 VNC 窗口 → Ctrl+V 粘贴到远端」，而远端推内容时
    /// 窗口往往正是失焦状态。原来 `if (!_hasFocus) return;` 把这条
    /// 内容直接扔掉，切回来也拿不到——表现为「远端复制的东西粘不过来」。
    /// 暂存最新一份（旧的被覆盖），回到前台时补写。
    /// </summary>
    private string? _pendingRemoteText;

    public ClipboardBridge(VncSession session, bool viewOnly, bool accept, bool send,
        Dispatcher dispatcher)
        : this(session, viewOnly, accept, send, dispatcher,
            getText: GetLocalText, setText: SetLocalText)
    {
        _systemClipboard = true;
        _clipboardSequence = GetClipboardSequenceNumber;
        _getRichData = Clipboard.GetDataObject;
    }

    /// <summary>
    /// 可注入剪贴板后端的构造函数。
    ///
    /// 存在的理由：系统剪贴板是全局独占资源，机器上随便一个剪贴板管理器
    /// （Evernote、Ditto、RDP 客户端）就能让 <c>OpenClipboard</c> 一直
    /// 返回 ACCESS_DENIED。测试要是直接依赖它，这类用例只能「跳过」——
    /// 跳过的用例什么都没验证，等于没写。
    /// 注入一对内存实现就能把「失焦暂存 / 回焦落地 / 防回环」这些
    /// 纯逻辑跑起来，和系统剪贴板可用与否无关。
    /// </summary>
    internal ClipboardBridge(VncSession session, bool viewOnly, bool accept, bool send,
        Dispatcher dispatcher, Func<string?> getText, Action<string> setText)
    {
        _session = session;
        _viewOnly = viewOnly;
        _accept = accept && !viewOnly;
        _send = send && !viewOnly;
        _dispatcher = dispatcher;
        _getText = getText;
        _setText = setText;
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
        // 排查剪贴板不同步时看这条：确认 Start 真的被调用、两个开关的状态。
        RunLog.Debug($"ClipboardBridge.Start: viewOnly={_viewOnly} accept={_accept} "
                     + $"send={_send} disposed={_disposed}");
        if (_viewOnly || _disposed) return;
        _source = PresentationSource.FromVisual(window) as HwndSource;
        if (_source is not null)
        {
            // 真正创建窗口时不一定已经在前台，等激活后再通告已有文本。
            if (!window.IsActive) SetFocus(false);
            _source.AddHook(WndProc);
            AddClipboardFormatListener(_source.Handle);
        }

        if (_accept)
        {
            _session.ClipboardReceived += OnRemoteClipboard;
            // 扩展剪贴板：服务器通知远端内容有变化 → 主动拉取。
            // 没有这两条订阅，新版 TigerVNC 的剪贴板完全不通。
            _session.ClipboardAnnounced += OnRemoteAnnounce;
            // Apple 图片剪贴板（实验性）：远端 PNG 到达时写本机剪贴板。
            // 回调在事件循环线程触发，OnRemoteImage 内部切回 UI 线程。
            _session.SetAppleImageCallback(OnRemoteImage);
            // Apple 富文本剪贴板（#48）：远端 RTF 到达时暂存，等纯文本
            // 一起落地。Apple 通道的纯文本走传统 ServerCutText、RTF 走
            // 私有 pasteboard 回调，两条路到达顺序不保证——所以不能
            // 「谁先到谁写」，要等齐了再写。
            _session.SetAppleRtfCallback(OnRemoteRtf);
            _session.SetAppleHtmlCallback(OnRemoteHtml);
            // 告知服务器我们的剪贴板为空，让它有机会推送当前内容。
            _session.AnnounceClipboard(false);
            RunLog.Debug("ClipboardBridge.Start: 已订阅并发出 Announce(false)");
        }
        if (_send) _session.ClipboardRequested += OnRemoteRequest;
    }

    /// <summary>远端剪贴板有变化：有内容就拉取，清空则什么都不做（不覆盖本地）。</summary>
    private void OnRemoteAnnounce(bool available)
    {
        if (_disposed || !_accept || !available) return;
        try { _session.RequestClipboard(); }
        catch (Exception) { /* 连接刚断时可能失败，不算错误。 */ }
    }

    private void OnRemoteRequest()
    {
        if (_disposed || !_send || _offer is not { } offer) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !ReferenceEquals(_offer, offer)) return;
            if (!_hasFocus)
            {
                // 被焦点保护挡下的请求，回到前台时允许重新通告。
                _lastSentHash = null;
                return;
            }
            // 请求只针对已经通告的内容，不读取后来才复制的文本。
            if (offer.Sequence is > 0 && _clipboardSequence?.Invoke() != offer.Sequence) return;
            _session.SendClipboard(offer.Text);
            if (offer.Sequence is > 0)
                TryPushRichFormat(offer.Sequence.Value);
        });
    }

    /// <summary>
    /// 会话窗口获得/失去焦点。
    ///
    /// 失焦期间不做任何同步（不能在后台偷传用户复制的敏感内容），但
    /// **回到前台时补同步一次**——用户切回会话窗口，说明他此刻就是要
    /// 拿这个窗口当剪贴板源/目标用。
    /// </summary>
    public void SetFocus(bool focused)
    {
        if (_viewOnly) return;
        if (focused == _hasFocus) return;
        _hasFocus = focused;
        if (focused)
        {
            /* 回到前台时**不清** _skippedPushWhileBlurred —— UI 要靠它
               告诉用户「刚才在别的窗口复制的内容没发过去，点一下手动发送」。
               清除交给 ClearSkippedPushNotice()，由 UI 在真正展示提示后
               显式调用。
               【2027-01-01】上一版在这里直接置 false，UI 永远读不到，
               属性形同虚设（定义了但没有任何消费者能拿到 true）。 */
            FlushOnActivate();
            return;
        }

        _sequenceAtBlur = _clipboardSequence?.Invoke();
        _blurSnapshotValid = false;
        if (_clipboardSequence is null)
        {
            try { _textAtBlur = _getText(); _blurSnapshotValid = true; }
            catch (Exception) { /* 读不到时不冒险覆盖本机剪贴板。 */ }
        }
    }

    private bool ClipboardUnchangedSinceBlur()
    {
        if (_clipboardSequence is { } sequence)
            return _sequenceAtBlur is > 0 && sequence() == _sequenceAtBlur;
        if (!_blurSnapshotValid) return false;
        try { return string.Equals(_textAtBlur, _getText(), StringComparison.Ordinal); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// 窗口回到前台时的补同步。
    ///
    /// 仅当失焦期间本机剪贴板未变化时，才落地暂存的远端文本；
    /// 否则保留本机新内容，并按发送设置通告远端。
    /// </summary>
    private void FlushOnActivate()
    {
        if (_disposed) return;

        if (_pendingRemoteText is { } pending)
        {
            _pendingRemoteText = null;
            // 富格式和文本配套暂存，一起落地（或一起丢掉）。
            var rich = _pendingRemoteRich;
            _pendingRemoteRich = null;
            if (_systemClipboard
                ? ApplyRemoteText(pending, _sequenceAtBlur ?? 0, rich)
                : ClipboardUnchangedSinceBlur() && ApplyRemoteText(pending, null, rich))
                return;
        }

        // _hasFocus 此刻已经是 true，PushLocalClipboard 会正常执行；
        // 内容与上次发送相同时它自己会提前返回，不会重复占用带宽。
        PushLocalClipboard();
    }

    /// <summary>
    /// 把远端文本写进本机剪贴板，并打好防回环标记。
    /// 失焦暂存后的补写和正常接收共用这一份逻辑。
    ///
    /// <para><paramref name="rich"/> 是远端提供的富格式（可空）。
    /// 为 null 时按纯文本落地（回退路径）。</para>
    /// </summary>
    private bool ApplyRemoteText(string text, uint? expectedSequence = null,
        (byte[]? Rtf, byte[]? Html)? rich = null)
    {
        try
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeLineEndings(text)));
            if (_systemClipboard)
            {
                if (_source is null || !WindowsClipboard.TryWrite(_source.Handle, text,
                        rich?.Rtf, rich?.Html, expectedSequence, out var ownership))
                    return false;
                _ownership = ownership;
                _remoteSequence = ownership?.Sequence;
            }
            else
            {
                _setText(text);
                _remoteSequence = _clipboardSequence?.Invoke();
            }

            _offer = null;
            _lastSentHash = null;
            _lastRemoteHash = hash;
            _remoteWrite = true;
            _loopbackTimer.Stop();
            _loopbackTimer.Start();
            return true;
        }
        catch (Exception) { return false; }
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
            // 活 2：只对「唯一原因=失焦」置提示标志——其它原因（viewOnly/
            // 关发送/disposed）是用户自己关的，提示反而添乱。
            if (!_disposed && !_viewOnly && _send && !_hasFocus)
                _skippedPushWhileBlurred = true;
            return;
        }
        PushLocalClipboardCore();
    }

    /// <summary>发送主体（活 2 抽出）：自动路径与手动路径共用。
    /// 焦点检查在调用方——手动发送不受焦点限制。
    /// 返回 true=真的发出去了（offer 建立并通告）；false=被任何闸门
    /// 挡下（判重/防回环/空内容/序列变化）。手动发送的 UI 反馈以这个
    /// 返回值为单一事实来源——判据不分叉（大脑审核②）。</summary>
    private bool PushLocalClipboardCore()
    {
        uint? sequence = _clipboardSequence?.Invoke();
        if (_remoteWrite && (sequence is not > 0 || sequence == _remoteSequence)) return false;

        string? text;
        try { text = _getText(); }
        catch (Exception ex)
        {
            RunLog.Warn($"剪贴板→远端 读取本机失败：{ex.GetType().Name}");
            return false;
        }
        if (sequence is > 0 && _clipboardSequence?.Invoke() != sequence) return false;
        if (string.IsNullOrEmpty(text))
        {
            // #35：纯图片剪贴板没有文本。原来这里直接退出，图片永远走不到
            // 下面的富格式推送。现在先试一次图片通路——发成功就算发出去了；
            // 发不出去（非 Apple 对端/通道未激活/无图片）才按「不支持」处理，
            // 保持原有提示语义不变。
            if (TryPushImageOnly(sequence))
                return true;
            WithdrawLocalOffer();
            ReportUnsupportedLocalContent();
            return false;
        }

        // 比较与发送共用同一份 LF 文本。传统服务器不接受 CR。
        text = NormalizeLineEndings(text);
        if ((sequence is not > 0 || sequence == _remoteSequence) &&
            _lastRemoteHash is { } hash && HashEquals(hash, text)) return false;
        if (_lastSentHash is { } sent && HashEquals(sent, text) && sequence == _offer?.Sequence) return false;

        _offer = new ClipboardOffer(text, sequence);
        _lastSentHash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        RunLog.Debug($"剪贴板→远端 通告 {text.Length} 字符");
        // 原生层按对端能力选择 Notify 或触发本地请求回调（旧式文本）。
        _session.AnnounceClipboard(true);
        return true;
    }

    private void ReportUnsupportedLocalContent()
    {
        if (UnsupportedLocalContent is not { } report || _getRichData is null) return;
        try
        {
            var data = _getRichData();
            if (data?.GetDataPresent(DataFormats.FileDrop) == true)
                report(FilePasteUnsupportedText());
            else if (data?.GetDataPresent(DataFormats.Bitmap) == true || data?.GetDataPresent("PNG") == true)
                report("此会话不支持直接粘贴图片，可先保存为文件，再用「传文件」。");
        }
        catch (COMException) { /* 剪贴板被占用，不影响会话。 */ }
    }

    /// <summary>
    /// 「不支持粘贴文件」该怎么说（#47 的能力探测）。
    ///
    /// 不变量（可判定）：**只陈述可观测的事实**——
    /// 探测结论是 Unknown（还没探测到）时，**不得说「不支持」**，
    /// 因为那是没有依据的断言；只有明确探测到 NotSupported 才这么说。
    /// Unknown 时说「暂时无法粘贴文件」，是诚实的降级。
    ///
    /// 依据：<see cref="VncSession.GetFilePasteCapability"/> 的三态结论
    /// （对端在 promises 里声明了什么），不是「我们能不能传」的承诺。
    /// </summary>
    private string FilePasteUnsupportedText() =>
        FilePasteCapabilityText.UnsupportedText(_session.GetFilePasteCapability());

    /// <summary>
    /// 手动发送本机剪贴板到远端（活 2D，2026-12-14；活 10 诚实反馈改版）。
    ///
    /// 不变量（可判定）：手动发送不受 _hasFocus 限制——只要 !_disposed &amp;&amp;
    /// !_viewOnly &amp;&amp; _send 就执行与自动同步**完全相同**的发送逻辑（含
    /// 防回环与 _lastSentHash 判重）；自动路径的焦点保护原样保留。
    /// 隐私边界由用户主动点击表达，不是后台偷发。
    ///
    /// 活 10 不变量（可判定）：**反馈文案必须与可观测事实一致，不得
    /// 承诺送达**。传统 ClientCutText 是单向无确认协议，写进输出流
    /// 不等于对端收到——「已发出」是唯一可承诺的事实；对端能力
    /// （CapsReceived）是另一个可观测事实，两者组合决定文案分类
    /// （见 <see cref="SendFeedback"/>，纯函数可穷举测试）。
    ///
    /// 返回 UI 反馈：null=没东西可发；其余见 <see cref="SendFeedback"/>。
    /// 调用方须在 UI 线程（与 PushLocalClipboard 同线程约束）。
    /// </summary>
    internal string? SendClipboardNow()
    {
        if (_disposed || _viewOnly || !_send) return null;
        string? current = _getText();
        if (string.IsNullOrEmpty(current)) return null;
        bool sent = PushLocalClipboardCore();
        // 可观测事实①：本次会话是否收到过对端的 ClipboardCaps 通告。
        // 旧核心无此符号时退回 false（诚实降级：显示「无回应」而非谎报送达）。
        bool capsReceived = false;
        try { capsReceived = _session.GetClipboardReception().CapsReceived; }
        catch (Exception) { /* 会话已断等场景按无能力处理。 */ }

        // 可观测事实②：对端是不是 Apple 私有剪贴板通道。
        // **必须单独判定**：Apple 对端从不发扩展 caps，capsReceived 恒为
        // false——只看它会说成「服务器可能不支持」，而实际是走私有通道
        // （活 10 审核发现的文案说反）。通道状态真源是通道状态机，
        // 不是 capsReceived。
        ClipboardChannel channel = ClipboardChannel.Extension;
        try
        {
            var (state, _) = _session.GetAppleChannel();
            // 1 = Active（已握手）。降级(2)说明私有通道没通，回标准路径。
            if (state == 1) channel = ClipboardChannel.Apple;
        }
        catch (Exception) { /* 旧核心/已断开：按标准扩展通道处理。 */ }

        return SendFeedback(sent, channel, capsReceived, current.Length);
    }

    /// <summary>
    /// 手动发送的反馈文案分类（活 10，纯函数——穷举测试的判据面）。
    ///
    /// 输入只有两个可观测事实：
    ///   sent         —— PushLocalClipboardCore 返回值（真发出=通告已写入流）；
    ///   capsReceived —— 对端是否通告过 ClipboardCaps（扩展剪贴板能力）。
    /// 约束：a) 「已发出」与「送达」是两回事，文案不得承诺送达；
    ///       b) 对端无能力迹象时须提示「可能不支持」，但不断言
    ///          （服务端可能只是慢，单次无回应不能永久判定）；
    ///       c) 未发出（判重/防回环挡）时如实说未发送。
    /// </summary>
    /// <summary>
    /// 对端剪贴板通道类型（活 10 反馈文案的判据之一）。
    ///
    /// 为什么要单独分「Apple 私有通道」：Apple Screen Sharing **从不发**
    /// 扩展剪贴板能力通告（ClipboardCaps）——它走自己的私有 pasteboard
    /// 消息。所以对 Mac 时 capsReceived **永远是 false**，
    /// 只看 capsReceived 会把「走私有通道、其实支持」误报成
    /// 「服务器没有回应、可能不支持」——**文案说反**，比不说更糟。
    /// </summary>
    internal enum ClipboardChannel
    {
        /// <summary>标准 RFB 扩展剪贴板（TigerVNC 系服务端）。</summary>
        Extension,
        /// <summary>Apple 私有 pasteboard 通道（macOS 屏幕共享）。</summary>
        Apple,
    }

    /// <summary>
    /// 手动发送的反馈文案分类（活 10，纯函数——穷举测试的判据面）。
    ///
    /// 输入三个可观测事实：
    ///   sent         —— PushLocalClipboardCore 返回值（真发出=通告已写入流）；
    ///   channel      —— 对端通道类型（Apple 私有 / 标准扩展）；
    ///   capsReceived —— 对端是否通告过 ClipboardCaps（**仅对 Extension 有意义**）；
    ///   charCount    —— 本次发出的字符数。
    ///
    /// 约束：
    ///   a) 「已发出」与「送达」是两回事，文案不得承诺送达；
    ///   b) Apple 通道下**不得**拿 capsReceived 判定能力——那里它恒为 false，
    ///      据此说「可能不支持」是**说反**（活 10 审核发现）；
    ///   c) 扩展通道无能力迹象时提示「可能不支持」，但不断言
    ///      （服务端可能只是慢，单次无回应不能永久判定）；
    ///   d) 未发出（判重/防回环挡）时如实说未发送。
    /// </summary>
    internal static string SendFeedback(bool sent, ClipboardChannel channel,
                                        bool capsReceived, int charCount)
    {
        if (!sent)
            return "内容未发送（与上次发送相同或被防回环机制挡下）。";

        // Apple 私有通道：能力与 capsReceived 无关，不能说「可能不支持」。
        if (channel == ClipboardChannel.Apple)
            return $"已提交 {charCount} 字符的发送请求（Apple 私有剪贴板通道）。";

        // 标准扩展通道：capsReceived 才是有效的能力证据。
        return capsReceived
            ? $"已提交 {charCount} 字符的发送请求（服务器已通告剪贴板扩展）。"
            : $"已提交 {charCount} 字符的发送请求；尚未收到服务器的剪贴板扩展能力通告。";
    }

    private void WithdrawLocalOffer()
    {
        if (_offer is null) return;
        _offer = null;
        _lastSentHash = null;
        _session.AnnounceClipboard(false);
    }

    /// <summary>
    /// 把剪贴板里的图片发到 Apple 私有通道。返回是否真的入队成功。
    ///
    /// 不变量（可判定）：
    /// ① 交给 SendAppleImage 的字节必须以 PNG 魔数 89 50 4E 47 0D 0A 1A 0A 开头；
    /// ② 回环判断只能拿「图片对图片」比——_lastRemoteImageHash 是 SHA256，
    ///    不能与原始 PNG 字节做 SequenceEqual（那是拿 32 字节比几万字节，
    ///    永远不相等，等于回环防护完全失效，见 #36）；
    /// ③ 返回 true 当且仅当 SendAppleImage 接受入队。
    /// </summary>
    private bool PushImageFrom(IDataObject data)
    {
        /* 取字节顺序（#48 多格式）：
           1. 现成的 "PNG" 原始字节优先（Chrome 等直接放 PNG 字节流，零转码）；
           2. 其它已知格式的原始字节（TIFF/JPEG/GIF/BMP）——WPF 的
              DataFormats 里 TIFF/JPEG 是标准格式，BMP 有 "Bitmap"；
           3. 最后用 DataFormats.Bitmap（DIB）解码再转 PNG。

           为什么不直接把 DIB 发出去：macOS 的 pasteboard 图片标准是
           PNG/TIFF，其它格式 Mac 端未必认；统一转 PNG 兼容性最好。 */
        // 格式名用 Win32 剪贴板标准名（WPF 的 DataFormats 没有
        // JPEG/GIF/BMP 常量，但格式名在剪贴板里就是这些）。
        byte[]? png = TryGetRawBytes(data, "PNG");
        if (png is null || !HasPngSignature(png))
            png = TryGetRawBytes(data, DataFormats.Tiff);
        if (png is null || !HasPngSignature(png))
            png = TryGetRawBytes(data, "JPEG");
        if (png is null || !HasPngSignature(png))
            png = TryGetRawBytes(data, "GIF");
        if (png is null || !HasPngSignature(png))
            png = TryGetRawBytes(data, "Bitmap");
        if (png is null || !HasPngSignature(png))
            png = EncodeBitmapAsPng(data);
        if (png is not { Length: > 0 } || !HasPngSignature(png)) return false;

        // 回环防护：与「刚收到的远端图片」比 SHA256 哈希（同类型比较）。
        if (_lastRemoteImageHash is { } remoteHash
            && HashEquals(remoteHash, png))
        {
            RunLog.Debug("剪贴板→远端 图片与刚收到的相同，防回环挡下");
            return false;
        }

        if (_session.SendAppleImage(png))
        {
            RunLog.Debug($"剪贴板→远端 图片 {png.Length} 字节已入队");
            return true;
        }
        // 返回 0：非 Apple 对端 / Apple 通道未激活 / 旧核心无此符号。
        RunLog.Warn("剪贴板→远端 图片未发出（Apple 图片通路返回 0）");
        return false;
    }

    /// <summary>
    /// 纯图片剪贴板（没有文本）的发送入口（#35）。
    /// 自动推送和手动发送都经由 PushLocalClipboardCore，那里文本为空时
    /// 会走到这里。能被 Apple 通道接受才算发出；否则返回 false，
    /// 由调用方按原有「不支持的内容」语义处理。
    /// </summary>
    private bool TryPushImageOnly(uint? sequence)
    {
        try
        {
            var data = _getRichData?.Invoke();
            if (data is null) return false;
            if (sequence is > 0 && _clipboardSequence?.Invoke() != sequence) return false;
            if (!data.GetDataPresent("PNG") && !data.GetDataPresent(DataFormats.Bitmap))
                return false;
            return PushImageFrom(data);
        }
        catch (Exception ex)
        {
            RunLog.Warn($"剪贴板→远端 图片读取失败：{ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// 尝试把本地剪贴板的富格式发到远端。
    /// 注意：标准 TigerVNC 服务端只消费 UTF8 段，富格式段会被忽略；
    /// 这里只对能识别富格式的对端有意义，纯文本已在调用方单独发过。
    /// </summary>
    private void TryPushRichFormat(uint sequence)
    {
        try
        {
            var data = _getRichData?.Invoke();
            if (data is null || _clipboardSequence?.Invoke() != sequence) return;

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
                {
                    _session.SendClipboardData(VncSession.ClipboardRtf, rtf);
                    /* Apple 对端走私有 pasteboard 通道，标准扩展剪贴板对它
                       不可用（发了会断连）——所以要单独发一份 public.rtf
                       flavour，Mac 端才能粘出带格式的内容（#48 双向）。 */
                    if (_session.SendAppleRtf(rtf))
                        RunLog.Debug($"剪贴板→远端 RTF {rtf.Length} 字节已入队（Apple 通道）");
                }
                else if (data.GetData(DataFormats.Rtf) is string rtfText && rtfText.Length > 0)
                {
                    byte[] latin1 = Encoding.Latin1.GetBytes(rtfText);
                    _session.SendClipboardData(VncSession.ClipboardRtf, latin1);
                    if (_session.SendAppleRtf(latin1))
                        RunLog.Debug($"剪贴板→远端 RTF {latin1.Length} 字节已入队（Apple 通道）");
                }
            }

            // 图片（实验性，Apple 私有通道专用）。
            //
            // 不变量（可判定）：交给 SendAppleImage 的字节必须以 PNG 魔数
            // 89 50 4E 47 0D 0A 1A 0A 开头——非 PNG 一律不发（原生侧也
            // 会拒，这里先挡住，避免把编码器异常产出当图片发出去）。
            //
            // 取字节顺序：剪贴板里现成的 "PNG" 原始字节优先（Chrome 等
            // 直接放 PNG 字节流，零转码）；只有 Bitmap 格式时才走 PNG
            // 编码器转一次。最后比对远端图片指纹防回环。
            if (data.GetDataPresent("PNG") || data.GetDataPresent(DataFormats.Bitmap))
                PushImageFrom(data);
        }
        catch (Exception ex)
        {
            // 剪贴板被占用或格式读取失败时跳过（纯文本已发过）。
            // 记进日志而不是只写 Debug：发布版排查「富格式没同步」时
            // Debug 输出根本看不到。
            RunLog.Warn($"剪贴板→远端 富格式发送失败：{ex.GetType().Name}");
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
            if (!_hasFocus)
            {
                // 失焦时不写本机剪贴板（避免后台篡改用户正在用的内容），
                // 但也不能扔——用户很可能正要从远端粘到别的程序去。
                // 暂存最新一份，等窗口回到前台再落地。
                //
                // 不变量：暂存的富格式必须与**这份**文本配对，
                // 回到前台时一起落地（配对规则见 RemoteRichPairing）。
                _pendingRemoteText = text;
                var remoteRich = TakeRemoteRichFormats();
                var appleRich = TakePendingAppleRich();
                var pendingRtf = appleRich?.Rtf ?? remoteRich?.Rtf;
                var pendingHtml = appleRich?.Html ?? remoteRich?.Html;
                _pendingRemoteRich = pendingRtf is null && pendingHtml is null
                    ? null : (pendingRtf, pendingHtml);
                RunLog.Debug("剪贴板←远端 暂存待落地：会话窗口未获焦点（_hasFocus=false）");
                return;
            }
            RunLog.Debug($"剪贴板←远端 收到 {text.Length} 字符");
            /* 远端纯文本与富格式（RTF / HTML）走两条路到达，顺序不保证。
               统一交给配对状态机（RemoteRichPairing）决定：
               富格式先到 → 文本与它一起落地；
               文本先到 → 文本先落地，富格式后到时再补写。 */
            var result = _pairing.OnText(text);
            var pendingRich = TakePendingAppleRich();
            var rich = result.Rich ?? pendingRich;
            byte[]? finalRtf = rich?.Rtf;
            byte[]? finalHtml = rich?.Html;
            ApplyRemoteText(text, null,
                (finalRtf is null && finalHtml is null) ? null : (finalRtf, finalHtml));
        });
    }

    /// <summary>
    /// 取远端提供的富格式（RTF / HTML）。
    ///
    /// <para><b>不变量（可判定）：</b>返回的每一份字节都必须是从
    /// <c>vnc_get_clipboard_data</c> 完整读出的、长度与核心报告的一致
    /// 的原始字节——**不做任何转码、不截断、不拼接**。
    /// 理由：RTF 和 HTML 都有严格的格式约定，转码会破坏格式头
    /// （HTML Format 格式要求以 <c>&lt;html&gt;</c> 开头、
    /// 以版本标记结尾，截断会让 Word/浏览器解析失败）。</para>
    ///
    /// <para><b>纯文本回退</b>：远端没提供某种格式时返回 null，
    /// 由调用方按纯文本落地。绝不用「猜」的内容补齐。</para>
    ///
    /// <para><b>边界</b>：只有<b>系统剪贴板</b>后端能写多格式
    /// （注入式测试后端只有文本接口）。</para>
    /// </summary>
    private (byte[]? Rtf, byte[]? Html)? TakeRemoteRichFormats()
    {
        if (!_systemClipboard) return null;
        try
        {
            uint mask = _session.GetClipboardFormats();
            // mask 为 0 = 旧协议，只支持纯文本。
            if (mask == 0) return null;
            byte[]? rtf = null, html = null;
            if ((mask & VncSession.ClipboardRtf) != 0)
                rtf = _session.GetClipboardData(VncSession.ClipboardRtf);
            if ((mask & VncSession.ClipboardHtml) != 0)
                html = _session.GetClipboardData(VncSession.ClipboardHtml);
            if (rtf is null && html is null) return null;
            RunLog.Debug($"剪贴板←远端 富格式: rtf={rtf?.Length ?? 0} html={html?.Length ?? 0}");
            return (rtf, html);
        }
        catch (Exception ex)
        {
            // 取富格式失败不能连带纯文本一起失败——纯文本是保底。
            RunLog.Warn($"[剪贴板] 取远端富格式失败，回退纯文本：{ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// 远端 PNG 图片到达（事件循环线程触发）→ 写本机剪贴板（UI 线程执行）。
    ///
    /// 不变量（可判定）：写进本机剪贴板的图片字节必须以 PNG 魔数
    /// 89 50 4E 47 0D 0A 1A 0A 开头——非法字节只记日志，绝不写剪贴板
    /// （防止把任意字节当图片落地，用户粘出来是坏图）。
    ///
    /// 边界：仅系统剪贴板路径处理图片（注入式测试后端只有文本接口）；
    /// 窗口失焦时直接丢弃并记日志——图片不做失焦暂存（文本有
    /// _pendingRemoteText，图片暂存要双份状态机，实验阶段从简，
    /// 不在后台动用户剪贴板是底线）。
    /// </summary>
    /// <summary>
    /// 远端 RTF 到达（Apple 私有通道，事件循环线程触发）。
    ///
    /// <para><b>不变量（可判定）：</b>暂存的 RTF 字节必须是原生给的
    /// **原样**内容——不转码、不截断、不加壳。RTF 头
    /// <c>{\rtf1</c> 是 Word/浏览器的格式判据，动了就解析失败。</para>
    ///
    /// <para><b>为什么暂存而不是立刻写</b>：Apple 通道的纯文本走传统
    /// ServerCutText、RTF 走私有回调，两条路到达顺序不保证。立刻写
    /// RTF 会先写出一个「只有 RTF、没有纯文本」的剪贴板，纯文本随后
    /// 到达再写一次又会把 RTF 冲掉——最终用户拿到的还是纯文本。
    /// 所以：RTF 暂存，等纯文本到达时一起落地。</para>
    /// </summary>
    private void OnRemoteRtf(byte[] rtf)
    {
        if (_disposed || !_accept) return;
        if (rtf.Length == 0) return;
        /* 不变量：RTF 必须以 "{\rtf1" 开头才算合法——不合法就拒绝，
           免得把乱七八糟的字节写进本机剪贴板。 */
        if (rtf.Length < 6 || rtf[0] != (byte)'{' || rtf[1] != (byte)'\\' ||
            rtf[2] != (byte)'r' || rtf[3] != (byte)'t' || rtf[4] != (byte)'f')
        {
            RunLog.Warn("剪贴板←远端 RTF 头不合法，拒绝写入");
            return;
        }
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_accept) return;
            // 不变量：失焦期间不得写本机剪贴板（避免后台篡改用户正在用的内容）。
            if (!_hasFocus)
            {
                _pendingAppleRich = MergeRich(_pendingAppleRich, rtf: rtf);
                RunLog.Debug($"剪贴板←远端 RTF {rtf.Length} 字节已暂存（失焦，未落地）");
                return;
            }
            var result = _pairing.OnRich(new Services.RemoteRichPairing.Rich(rtf, null));
            if (result.LandRichOnly && result.Text is { } text)
            {
                // 纯文本已落地：用**同一份**文本补写富格式（不变量 3）。
                ApplyRemoteText(text, null, (result.Rich?.Rtf, result.Rich?.Html));
                RunLog.Debug($"剪贴板←远端 RTF {rtf.Length} 字节已补写");
            }
            else
            {
                // 纯文本还没到：先暂存，等纯文本一起落地（不变量 4）。
                _pendingAppleRich = MergeRich(_pendingAppleRich, rtf: rtf);
                RunLog.Debug($"剪贴板←远端 RTF {rtf.Length} 字节已暂存");
            }
        });
    }

    /// <summary>
    /// 远端 HTML 到达（#48）：Mac 网页复制声明 public.html，
    /// 原生已转成 Windows CF_HTML 格式（含版本头与字节偏移）。
    ///
    /// <para>不变量（可判定）：写进本机剪贴板的 HTML 必须以 CF_HTML 的
    /// 版本头开头（<c>Version:</c>）——不合法就拒绝，免得把乱七八糟的字节
    /// 写进剪贴板（Word/浏览器解析失败会显示为空白）。</para>
    ///
    /// <para>暂存与 RTF 同理：HTML 可能先到也可能后到，先到就暂存，
    /// 等纯文本到达时一起落地（否则纯文本会把富格式冲掉）。</para>
    /// </summary>
    private void OnRemoteHtml(byte[] html)
    {
        if (_disposed || !_accept) return;
        if (html.Length == 0) return;
        /* CF_HTML 的头是 ASCII 的 "Version:" 开头；不是就拒绝。 */
        if (html.Length < 8 || html[0] != (byte)'V' || html[1] != (byte)'e' ||
            html[2] != (byte)'r' || html[3] != (byte)'s' || html[4] != (byte)'i' ||
            html[5] != (byte)'o' || html[6] != (byte)'n' || html[7] != (byte)':')
        {
            RunLog.Warn("剪贴板←远端 HTML 头不合法，拒绝写入");
            return;
        }
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_accept) return;
            if (!_hasFocus)
            {
                _pendingAppleRich = MergeRich(_pendingAppleRich, html: html);
                RunLog.Debug($"剪贴板←远端 HTML {html.Length} 字节已暂存（失焦，未落地）");
                return;
            }
            var result = _pairing.OnRich(new Services.RemoteRichPairing.Rich(null, html));
            if (result.LandRichOnly && result.Text is { } text)
            {
                ApplyRemoteText(text, null, (result.Rich?.Rtf, result.Rich?.Html));
                RunLog.Debug($"剪贴板←远端 HTML {html.Length} 字节已补写");
            }
            else
            {
                _pendingAppleRich = MergeRich(_pendingAppleRich, html: html);
                RunLog.Debug($"剪贴板←远端 HTML {html.Length} 字节已暂存");
            }
        });
    }

    /// <summary>
    /// 合并两份富格式：同一种格式**先到的优先**（后来的不覆盖）。
    ///
    /// 不变量：合并结果里每种格式至多一份；已有值不被后来的覆盖。
    /// </summary>
    private static Services.RemoteRichPairing.Rich MergeRich(
        Services.RemoteRichPairing.Rich? existing, byte[]? rtf = null, byte[]? html = null)
    {
        return new Services.RemoteRichPairing.Rich(
            existing?.Rtf ?? rtf,
            existing?.Html ?? html);
    }

    private void OnRemoteImage(byte[] image)
    {
        if (_disposed || !_accept) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_accept) return;
            if (!_systemClipboard)
            {
                RunLog.Debug("剪贴板←远端 图片跳过：非系统剪贴板后端");
                return;
            }
            if (!_hasFocus)
            {
                RunLog.Debug("剪贴板←远端 图片丢弃：会话窗口未获焦点");
                return;
            }
            try
            {
                /* 不变量（可判定）：写进本机剪贴板的图片字节必须以
                   **PNG 魔数**开头——远端可能是 TIFF/JPEG/GIF（macOS 截图
                   默认 TIFF，网页复制常是 JPEG），这里统一解码再转成 PNG。
                   为什么统一转 PNG：Windows 剪贴板的 DataFormats.Bitmap
                   只认 DIB 形式，各家程序对原始格式支持不一；PNG 字节流
                   兼容性最好（Chrome/WPS/Word 都认）。
                   WPF 自带的 BitmapDecoder 能读 TIFF/JPEG/GIF/BMP/PNG，
                   不需要新增任何依赖。 */
                byte[]? png = ConvertToPngIfNeeded(image);
                if (png is null)
                {
                    RunLog.Warn("剪贴板←远端 图片解码失败（不受支持的格式），丢弃");
                    return;
                }

                var source = new BitmapImage();
                source.BeginInit();
                // OnLoad：读进内存即完成，不持有流（MemoryStream 用完即弃）。
                source.CacheOption = BitmapCacheOption.OnLoad;
                source.StreamSource = new MemoryStream(png);
                source.EndInit();
                source.Freeze();

                var obj = new DataObject();
                obj.SetImage(source);          // DataFormats.Bitmap（WPF/Office 认）
                obj.SetData("PNG", png);       // 原始 PNG 字节（Chrome 等认）
                if (!WithClipboardRetry(() =>
                    {
                        Clipboard.SetDataObject(obj, true);
                        return true;
                    }))
                {
                    RunLog.Warn("剪贴板←远端 图片写入失败（剪贴板被占用）");
                    return;
                }

                // 防回环三件套，与 ApplyRemoteText 同款：
                // 内容哈希（第二道闸门）+ 序列号（挡住紧随其后的
                // WM_CLIPBOARDUPDATE 文本推送）+ 500ms 时间窗。
                _lastRemoteImageHash = SHA256.HashData(png);
                _remoteSequence = _clipboardSequence?.Invoke();
                _remoteWrite = true;
                _loopbackTimer.Stop();
                _loopbackTimer.Start();
                RunLog.Debug($"剪贴板←远端 图片 {png.Length} 字节已写入（Bitmap+PNG 双格式）");
            }
            catch (Exception ex)
            {
                RunLog.Warn($"剪贴板←远端 图片写入失败：{ex.GetType().Name}");
            }
        });
    }

    /// <summary>
    /// 把任意受支持的图片格式转成 PNG 字节。已经是 PNG 的原样返回
    /// （零转码）。解码失败返回 null（调用方丢弃该图片）。
    ///
    /// <para><b>不变量（可判定）</b>：返回值非 null 时**必须**以 PNG 魔数
    /// 开头；传入的字节非 PNG 时**必须**经过解码器（不能原样返回——
    /// 那会把 TIFF 当 PNG 写进剪贴板，粘出来是坏图）。</para>
    ///
    /// <para>支持的输入格式：PNG（直通）、TIFF、JPEG、GIF、BMP——
    /// WPF 的 <see cref="BitmapDecoder"/> 内置支持，不需要额外依赖。
    /// 解码时按「原格式优先」试，失败再按已知头逐个试（有些程序
    /// 放在剪贴板里的字节流没有扩展名信息）。</para>
    /// </summary>
    private static byte[]? ConvertToPngIfNeeded(byte[]? image)
    {
        if (image is not { Length: > 0 }) return null;
        /* 已经是 PNG 的**也要解码验证**：只看魔数会把「截断的 PNG」
           （魔数完整但数据不全）当成好图写进剪贴板，粘出来是坏图
           （属性测试 M-3 实测抓到）。所以统一走解码器，
           解不开就返回 null。 */
        BitmapSource? source = null;
        try
        {
            // 先按内容自动识别（不信任外部给的扩展名）。
            var stream = new MemoryStream(image, writable: false);
            var decoder = BitmapDecoder.Create(
                stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            source = decoder.Frames.Count > 0 ? decoder.Frames[0] : null;
        }
        catch (Exception ex)
        {
            RunLog.Debug($"剪贴板←远端 图片自动解码失败：{ex.GetType().Name}");
            source = null;
        }
        if (source is null) return null;

        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            byte[] png = ms.ToArray();
            return HasPngSignature(png) ? png : null;
        }
        catch (Exception ex)
        {
            RunLog.Warn($"剪贴板←远端 图片转 PNG 失败：{ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>PNG 魔数校验（不变量：只有合法 PNG 才允许发出/写入剪贴板）。</summary>
    private static bool HasPngSignature(byte[]? png) =>
        png is { Length: >= 8 }
        && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47
        && png[4] == 0x0D && png[5] == 0x0A && png[6] == 0x1A && png[7] == 0x0A;

    /// <summary>
    /// 把剪贴板里的 Bitmap 格式转成 PNG 字节。取不到位图或编码失败返回
    /// null（调用方按「没有图片」处理，不发）。
    /// </summary>
    private static byte[]? EncodeBitmapAsPng(IDataObject data)
    {
        if (data.GetData(DataFormats.Bitmap) is not BitmapSource source)
            return null;
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// 当前系统剪贴板是否仍是「本会话从远端写进来的那份内容」。
    ///
    /// 用于断开连接时决定要不要清空剪贴板：只有确实是远端内容才清，
    /// 用户后来自己复制的东西必须原样保留。
    ///
    /// 读不到内容时返回 false（不清）——这是保守方向：多留一份远端文本
    /// 只在断开后让用户多粘一次旧内容，而误清用户的剪贴板是实打实的数据丢失。
    /// </summary>
    private bool StillHoldsRemoteText()
    {
        if (_lastRemoteHash is not { } remoteHash) return false;

        string? current;
        try { current = _getText(); }
        catch (Exception)
        {
            // 剪贴板被别的程序独占、或内容不是文本：无法确认，按「不是」处理。
            return false;
        }
        if (current is null || current.Length == 0) return false;

        /* 归一化之后才能比：ApplyRemoteText 写进剪贴板的是 LF 版
           （发送侧 NormalizeLineEndings 的结果），但 Windows 剪贴板
           （CF_UNICODETEXT）取回来时会变成 CRLF。不归一会让多行文本
           永远比不相等，等于这层判断对多行内容完全失效。 */
        return HashEquals(remoteHash, NormalizeLineEndings(current));
    }

    /// <summary>比较当前文本的 SHA-256 与记录的远端哈希是否一致。</summary>
    private static bool HashEquals(byte[] hash, string text)
    {
        byte[] current = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return CryptographicOperations.FixedTimeEquals(hash, current);
    }

    /// <summary>
    /// 比较一段原始字节（如图片 PNG）的 SHA-256 与记录的哈希是否一致。
    /// 图片回环判断必须走这里：不能拿 32 字节的哈希去 SequenceEqual
    /// 几万字节的原始数据（#36）。
    /// </summary>
    private static bool HashEquals(byte[] hash, byte[] content)
    {
        byte[] current = SHA256.HashData(content);
        return CryptographicOperations.FixedTimeEquals(hash, current);
    }

    /// <summary>
    /// 只清空「本次会话确实同步过远端内容」的剪贴板。
    /// 先置位回环标记，防止这次清空被当成用户复制再发回远端。
    /// </summary>
    public void ClearOnDisconnect()
    {
        if (_disposed || _viewOnly) return;

        try
        {
            if (_systemClipboard)
            {
                if (_ownership is { } ownership) WindowsClipboard.ClearIfOwned(ownership);
            }
            else if (_remoteSequence is > 0 && _clipboardSequence?.Invoke() == _remoteSequence &&
                StillHoldsRemoteText() && _clipboardSequence?.Invoke() == _remoteSequence)
            {
                _setText("");
            }
        }
        catch (Exception) { /* 无法确认或清空时不影响会话结束。 */ }
        finally
        {
            _loopbackTimer.Stop();
            _remoteWrite = false;
            _ownership = null;
            _remoteSequence = null;
            _lastRemoteHash = null;
            _lastSentHash = null;
            _pendingRemoteText = null;
            _offer = null;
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
    /// </summary>
    /// 转发到 <see cref="LineEndings.Normalize"/>。
    ///
    /// 为什么不直接把实现放这里：<c>WindowsClipboard</c> 只依赖这一个方法，
    /// 但本类依赖 <c>VncSession</c>（另一个程序集）——把实现独立出去，
    /// 「只测剪贴板写入」的测试工程就能只编译真正要测的部分，
    /// **不必复制逻辑**。
    /// </summary>
    internal static string NormalizeLineEndings(string text) => LineEndings.Normalize(text);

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

    /// <summary>默认后端：真实系统剪贴板（带占用退避重试）。</summary>
    internal static string? GetLocalText() => WithClipboardRetry(() =>
    {
        var data = Clipboard.GetDataObject();
        return data is not null && data.GetDataPresent(DataFormats.UnicodeText)
            ? data.GetData(DataFormats.UnicodeText) as string
            : null;
    });

    /// <summary>默认后端：真实系统剪贴板（带占用退避重试）。</summary>
    internal static void SetLocalText(string text) => WithClipboardRetry(() =>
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
            // 取消原生图片回调，防止事件循环线程再往已释放的桥上派发。
            _session.SetAppleImageCallback(null);
            _session.SetAppleRtfCallback(null);
            _session.SetAppleHtmlCallback(null);
        }
        if (_send) _session.ClipboardRequested -= OnRemoteRequest;
        _offer = null;
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
