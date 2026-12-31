using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TuPigVNC.Wpf.Services;
using ShapePath = System.Windows.Shapes.Path;

namespace TuPigVNC.Wpf;

public partial class MainWindow : Window
{
    private VncConfiguration _configuration = VncConfiguration.Create();
    private readonly HistoryStore _history = new();
    private readonly Dictionary<string, FrameworkElement> _settingControls = new();
    private readonly List<MonitorInfo> _monitors = new();
    private UiSettings _draft = new();
    private HistoryEntry? _selected;
    private HistoryEntry? _deleted;
    /// <summary>
    /// 被删除那条记录「清密码」操作的操作序号。撤销时用它**精确作废**
    /// 那一次操作。
    ///
    /// 为什么必须存下来、不能撤销时现取一个号：现取新号等于「作废该地址上
    /// 所有更早的操作」——包括用户在删除之后、重连同一台时刚存的新密码。
    /// 用户会看到提示一切正常，实际密码没存上。
    /// </summary>
    private long _deletedSequence;
    /// <summary>
    /// 删除代次：每次删除/撤销自增。清密码在后台跑、会晚返回，用代次判断
    /// 「这次结果是否仍属于最新一次删除」。
    ///
    /// 为什么必须用 <see cref="Volatile"/> 读写，而不是普通 int：
    /// <see cref="DeleteConfirmCoreAsync"/> 里把判断委托传给后台
    /// <c>CredentialStore.ForgetIf</c>，那个委托在 <c>Task.Run</c> 的**工作
    /// 线程**上读这个字段；而自增发生在 UI 线程。普通字段没有 release/acquire
    /// 配对，工作线程可能读到旧值。
    ///
    /// 风险方向和连接状态那条**相反，是危险侧**：读到旧值恰好等于捕获的
    /// <c>deleteGen</c> → 判「本次删除仍有效」→ 执行了一次已作废的删除 →
    /// 把用户后来重连同一台存下的新密码删掉。这正是这批要修的 bug 本身。
    /// （连接状态那条读到旧值只会保守地返回 false，方向安全。）
    ///
    /// 不需要原子自增：所有写方都在 UI 线程（单线程），不存在并发写；
    /// 要的只是「工作线程能看见最新值」，Volatile 的 release/acquire 就够。
    /// </summary>
    private int _deleteGeneration;

    /// <summary>读删除代次（工作线程安全）。</summary>
    private int ReadDeleteGeneration() => Volatile.Read(ref _deleteGeneration);

    /// <summary>
    /// 自增删除代次并返回新值（只在 UI 线程调用）。
    /// 不能写成 <c>Volatile.Write(ref x, ++x)</c>——那不是原子的读改写；
    /// 这里显式两步，靠「只有一个写线程」保证正确。
    /// </summary>
    private int NextDeleteGeneration()
    {
        int next = Volatile.Read(ref _deleteGeneration) + 1;
        Volatile.Write(ref _deleteGeneration, next);
        return next;
    }
    private string _page = "recent";
    private string _category = "压缩";
    /* 载入/保存配置对话框的初始目录：默认安装目录的 User\，
       用户选过别的目录后就记住那个。 */
    private string _usedDir = AppPaths.UserDir;
    private bool _refreshing;
    private bool _connecting;
    private bool _closeWhenIdle;
    /// <summary>
    /// 连接身份：代次 + 当前活动的取消源，**打包成一个不可变快照**。
    ///
    /// 为什么是一个字段而不是两个：<see cref="StillValidFor"/> 在 <c>Task.Run</c>
    /// 的工作线程上读，而它们在 UI 线程写。分别读两个普通字段，可能读到
    /// 不一致的组合（新代次配旧取消源），判断就不可靠。打包后用
    /// <see cref="Volatile"/> 整体换引用，工作线程读到的**一定是某个真实
    /// 存在过的一致快照**。
    ///
    /// Volatile 在这里保证的是**发布/获取顺序 + 快照内部一致性**：
    ///   · 写方（UI 线程）构造新 record 后 <c>Volatile.Write</c> 换引用，
    ///     这是 release 屏障——它之前所有内存写（含新对象字段初始化）对之后
    ///     读到该引用的线程可见。
    ///   · 读方（工作线程）<c>Volatile.Read</c> 是 acquire 屏障——只要那次
    ///     发布**发生过**，就不可能再读到发布之前的旧引用。
    ///   两者配对构成 happens-before，保证读到的快照是自洽的。
    ///
    /// ⚠️ **但它不保证「读到的一定是最新一次发布」**，也不保证「检查有效」
    /// 与「随后写盘」是不可分割的一步。`stillValid()` 返回 true 之后、真正
    /// 落盘之前，UI 线程仍可能取消或撤销——这次写盘照样会发生。这是**有意
    /// 接受**的：写盘一旦开始就做完（不做半截写），而触发取消的新操作会再
    /// 写一次，最终落盘的是新值。真正的先后保证由「持锁后才判断」提供
    /// （见 <see cref="CredentialStore"/> 的操作序号），不是由这里。
    ///
    /// 风险方向也要说清：读到旧引用**只可能**发生在「读取那一刻 UI 线程还
    /// 没发布任何新对象」——因为每次发布都 new 一个新对象，引用必然不同。
    /// 所以「读到旧引用」⟹「期间没有新发布」⟹「状态确实没变」⟹ 判「有效」
    /// 是对的。这条对连接状态成立；**对删除代次不成立**（那里跨了两套体系，
    /// 保存操作根本不碰它），所以那一处另用按地址的操作序号。
    /// </summary>
    private ConnectionState _connectionState = ConnectionState.Initial;

    /// <summary>连接身份的一致快照。不可变，整体替换（必须是引用类型，Volatile 只收引用）。</summary>
    private sealed record ConnectionState(
        int Generation, CancellationTokenSource? Cancellation)
    {
        public static ConnectionState Initial { get; } = new(0, null);
    }

    /// <summary>
    /// 发布新的连接身份，返回本次代次。
    /// 只能在 UI 线程调用（所有状态机变更都在 UI 线程）。
    /// </summary>
    private int PublishConnectionState(int generation, CancellationTokenSource? cancellation)
    {
        Volatile.Write(ref _connectionState, new ConnectionState(generation, cancellation));
        return generation;
    }

    /// <summary>
    /// 取当前连接身份的一致快照。UI 线程和工作线程都能安全调用。
    /// </summary>
    private ConnectionState ReadConnectionState() => Volatile.Read(ref _connectionState);
    /// <summary>
    /// 提示代次：每次 <see cref="Notice"/> 写入界面时自增。
    ///
    /// 为什么需要：删除记录后要在后台清密码（最多等 10 秒才返回），等待
    /// 期间用户可能重命名记录、载入配置、撤销删除——这些都会写一条新提示。
    /// 后台清完返回时若无条件写最终提示，就会用一条**更旧的**删除消息盖掉
    /// 用户刚看到的新信息。只判 <see cref="_deleteGeneration"/> 挡不住这种
    /// 情况（重命名等操作不递增删除代次），所以再记一个「提示版本号」：
    /// 期间没人写过新提示才更新最终态，写过就放弃。
    /// </summary>
    private int _noticeGeneration;
    private TaskCompletionSource<(string User, string Password)?>? _credentials;

    /// <summary>
    /// 认证等待超时（#85）。internal static 供测试注入短超时——
    /// 真实值 120 秒（对齐 TigerVNC），自动化等不了那么久。
    /// 不变量（可判定）：请求凭据的调用必须在有限时间内返回，
    /// 不允许无限期占用建连线程与 connectMutex_。
    /// </summary>
    internal static TimeSpan CredentialWaitTimeout { get; set; } = TimeSpan.FromSeconds(120);
    private TaskCompletionSource<bool>? _trust;
    private bool _needsUser;
    /* -via 建立的 SSH 隧道；窗口关闭时统一清理，不留孤儿进程。 */
    private SshTunnel? _tunnel;
    /* 是否已经用过记住的凭据。首次认证失败后必须让用户手动输入，
       否则会拿同一份错密码反复重试。 */
    private bool _credentialRetried;
    /* 本次连接是否真的自动用了「记住的密码」。
       和 _credentialRetried 的区别：后者在用户手输后也会置位，
       这里只表示「用户没输，是我们自己拿旧密码去试的」。
       认证失败时要靠它判断该不该清掉旧密码并重新弹框——
       用户手输错了就只报错，不该再弹一次框。 */
    private bool _usedRememberedCredential;
    /* 认证失败后要不要自动重连一次（重连时存储已空，会弹输入框）。
       不能在 catch 里直接调 ConnectAsync：那时 _connecting 还是 true，
       会被开头的守卫当成「用户点取消」处理。 */
    private bool _repromptAuthAfterFailure;
    /* 上一轮「记住的密码」被服务器拒绝了。只用于在认证面板上多写一句
       原因，让用户知道为什么要重新输入——否则弹框出现得莫名其妙。 */
    private bool _rememberedPasswordRejected;
    private bool _needsPassword;
    private SessionWindow? _sessionWindow;
    private string _connectedAddress = "";

    /// <summary>
    /// 「本次正在连的地址」，认证阶段就要用。
    ///
    /// 为什么不能直接用 <see cref="_connectedAddress"/>：
    /// 那个字段语义是「已经连上的地址」，要等握手成功才赋值；
    /// 而用户名密码是在握手**过程中**问的，那时它还是空串。
    /// 拿空串去查/存凭据的后果是「记住密码」永远存不上、也永远读不到。
    /// 所以连接一开始就单独记一份，断开时清掉。
    /// </summary>
    private string _authAddress = "";
    /* 本机共享（被控端）。整个窗口生命周期只有一个，关窗时统一停掉。 */
    private readonly SharingService _sharing = new();

    public MainWindow() : this(null) { }

    /// <summary>
    /// 带命令行参数启动。地址、配置文件、SSH 隧道都在这里落地；
    /// 参数为 null 表示正常启动（只用历史记录和已保存的配置）。
    /// </summary>
    public MainWindow(CommandLineOptions? options)
    {
        InitializeComponent();
        SetButton(ConnectButton, "连接", "connect");
        SetLabel(NavRecent, "最近连接", "history");
        SetLabel(NavAll, "全部记录", "all");
        SetLabel(NavShare, "本机共享", "share");
        SetLabel(NavSettings, "设置", "settings");
        SetLabel(NavAbout, "更新与关于", "info", withUpdateBadge: true);
        SetButton(LoadButton, "载入配置", "file");
        SetButton(DetailConnect, "连接此设备", "connect");
        SetButton(OptionsButton, "连接选项", "settings");
        SetButton(RenameButton, "重命名", "edit");
        SetButton(SaveButton, "另存为配置", "save");
        SetButton(DeleteButton, "删除记录…", "delete");
        SetButton(RenameSave, "保存", "check");
        SetButton(RenameCancel, "取消", "cancel");
        SetButton(DeleteConfirm, "删除", "delete");
        SetButton(DeleteCancel, "保留", "cancel");
        SetButton(UndoButton, "撤销", "refresh");
        SetButton(AuthContinue, "继续", "check");
        SetButton(AuthCancel, "取消", "cancel");
        SetButton(ApplySettings, "应用", "check");
        SetButton(ResetSettings, "恢复默认", "refresh");
        SetButton(CheckUpdate, "检查更新", "refresh");
        // 版本号只认程序集，不在 XAML 里硬编码，避免和实际构建不一致。
        AboutVersionText.Text = $"v{CurrentVersion} · Windows 64 位 · 基于 TigerVNC";
        CurrentVersionText.Text = $"当前版本 v{CurrentVersion} · 正在获取远端版本…";
        SetButton(TrustAccept, "仅本次继续", "check");
        SetButton(TrustReject, "停止连接", "cancel");
        // 下载默认走国内镜像加速，失败自动回退直连——不再让用户选。
        // 镜像前缀由 DownloadMirrorPrefix 提供，见下方实现说明。
        /* 设置读回（#68 补修）：此前设置只存在内存里，重启即丢。
           从用户数据目录的 settings.tigervnc 读回，读不到就用默认值
           （文件不存在/损坏都不影响启动）。 */
        _configuration = SettingsStore.Load();
        _history.Load();
        ReadMonitors();
        BuildSettingsTabs();
        SyncDraftFromConfiguration();
        NavRecent.IsChecked = true;
        RefreshHistory();
        // #69 更新通知：启动 8 秒后后台静默查一次更新（不挡使用、不弹窗打断），
        // 发现新版本才亮红点 + 闪任务栏。走 CheckUpdateAsync 复用它的
        // 注入点（测试可换假 fetcher）和 UI 状态机，不另写一套；区别只在
        // 检查结果的呈现由 _startupCheck 标记控制（亮红点/闪任务栏）。
        // 失败静默——没网/代理不通不该在启动时打扰用户。
        Loaded += (_, _) => { AdaptWindowHeight(); ServerInput.Focus(); };
        if (AutoCheckUpdateOnAbout)   // 复用现有开关：测试环境关掉，不打真网
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(8000);
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        RunLog.Info("[update] 启动后台检查更新开始");
                        _inStartupCheck = true;
                        try { await CheckUpdateAsync(token => Task.Run(UpdateService.FetchLatest, token)); }
                        finally { _inStartupCheck = false; }
                    });
                }
                catch (Exception ex) { RunLog.Warn("[update] 启动后台检查异常: " + ex.Message); }
            });
        }
        SizeChanged += (_, e) => { if (e.WidthChanged) QueueWindowFit(); };
        DpiChanged += (_, _) => QueueWindowFit();
        LocationChanged += (_, _) => QueueWindowFitIfWorkAreaChanged();
        StateChanged += (_, _) => QueueWindowFit();
        AddressBarRow.SizeChanged += (_, _) => QueueWindowFit();
        NoticePanel.SizeChanged += (_, _) => QueueWindowFit();
        InspectorContent.SizeChanged += (_, _) => QueueWindowFit();
        SettingFields.SizeChanged += (_, _) => QueueWindowFit();
        SettingsNotice.SizeChanged += (_, e) => { if (e.HeightChanged) QueueWindowFit(); };
        ShareAddressText.SizeChanged += (_, e) => { if (e.HeightChanged) QueueWindowFit(); };
        UpdateNotice.SizeChanged += (_, e) => { if (e.HeightChanged) QueueWindowFit(); };
        DownloadRemaining.SizeChanged += (_, e) => { if (e.HeightChanged) QueueWindowFit(); };
        // 可用空间变了才重算每页条数；翻页不重算，避免跳条。
        // 挂 RecordsPage 而不是 HistoryList：列表行是 Auto（高度=内容），
        // 它的 SizeChanged 只在条数变化时才触发，拿不到「窗口被拉高」。
        RecordsPage.SizeChanged += (_, _) =>
        {
            int before = _historyPageSize;
            UpdateHistoryPageSize();
            if (_historyPageSize != before) RefreshHistory();
        };
        // 更新说明的可用空间变了就重排（窗口缩放、下载区展开），
        // 按块序号恢复阅读位置。
        //
        // 还必须重算窗口高度：RichTextBox 的文档是**异步排版**的，首屏
        // 时 DesiredSize 只有头部高度（实测 AboutPage.Desired=273），
        // 文档真正排完才涨到 553。之前这里只重排页、不重算窗口，窗口
        // 停在矮的那一版，更新说明和分页器底部被裁掉一截（实测差 280
        // DIP，正好是 ReleaseNotesPanel 的高度）。
        //
        // 重入保护：RepaginateRelease 里会换新文档，换文档又会触发一次
        // SizeChanged。不挡住就会 RepaginateRelease → SizeChanged →
        // RepaginateRelease 转圈。
        ReleaseNotes.SizeChanged += (_, _) => RepaginateReleaseGuarded(refitWindow: true);
        // 下载区高度变化也要重排——它同样吃掉可用高度。
        //
        // 为什么不 refit 窗口：DownloadArea 的尺寸变化本身就是「窗口
        // 已经被 AdaptWindowHeight 收过一轮」的结果。再调一次
        // QueueWindowFit 会和正在进行的布局打架（RecursionGuard 之外的
        // 二次测量），而且这里没有新信息可量。
        DownloadArea.SizeChanged += (_, _) => RepaginateReleaseGuarded(refitWindow: false);
        if (options is not null) ApplyCommandLine(options);
    }

    /// <summary>
    /// 把命令行参数落到界面：载入配置文件、填地址、准备 SSH 隧道。
    /// 任何一步失败都明确提示，不静默忽略。
    /// </summary>
    private void ApplyCommandLine(CommandLineOptions options)
    {
        try
        {
            if (options.ConfigFile is { } configFile)
            {
                ApplyLoadedConfiguration(configFile);
                _usedDir = Path.GetDirectoryName(configFile) ?? _usedDir;
            }

            if (options.Server is { } server)
                ServerInput.Text = server;

            // 监听模式：窗口显示后开始等服务器反向连入。
            if (options.Listen)
            {
                int listenPort = options.ListenPort;
                Loaded += (_, _) => _ = ListenAsync(listenPort);
            }

            // 隧道必须等窗口真正显示后再建：建隧道会阻塞，
            // 在构造函数里做会让窗口迟迟不出现。
            if (options.Via is { } gateway)
            {
                Loaded += (_, _) => _ = StartTunnelAsync(gateway, ServerInput.Text.Trim());
            }
        }
        catch (Exception ex)
        {
            ShowError("处理命令行参数失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 监听模式：绑定端口等服务器反向连入（<c>-listen</c>）。
    /// 对照原版 <c>vncviewer.cxx</c> 的 listenMode 分支：默认端口 5500，
    /// 拿到连接后走和主动连接完全相同的协议初始化和窗口流程。
    /// 只监听回环——反向连接通常来自本机隧道，绑公网会暴露机器。
    /// </summary>
    private async Task ListenAsync(int port)
    {
        if (_connecting || _sessionWindow is not null) return;

        bool viewOnly = _configuration.GetBoolean("ViewOnly") ?? false;
        var quality = EncodingSettings.FromConfiguration(_configuration);
        bool acceptClipboard = _configuration.GetBoolean("AcceptClipboard") ?? true;
        bool sendClipboard = _configuration.GetBoolean("SendClipboard") ?? true;
        bool emulateMiddle = _configuration.GetBoolean("EmulateMiddleButton") ?? false;
        bool grabSystemKeys = _configuration.GetBoolean("FullscreenSystemKeys") ?? false;
        bool foregroundRawInput = _configuration.GetBoolean("ForegroundRawInput") ?? false;
        // macOS 的复制/粘贴等快捷键用 Command 而不是 Ctrl。开启后
        // 把 Ctrl 自动转成 Command 发过去，用户不用记 Mac 的键位。
        bool macShortcuts = _configuration.GetBoolean("MacShortcutMapping") ?? true;
        bool alwaysCursor = _configuration.GetBoolean("AlwaysCursor") ?? true;
        // 光标类型（2026-12-29 接线，issue #80）：对端没发自定义光标时
        // 的回退形态——圆点=小圆点，系统=系统箭头。
        string cursorType = _configuration.Get("CursorType") ?? "系统";
        bool reconnectOnError = _configuration.GetBoolean("ReconnectOnError") ?? true;
        string displayMode = _configuration.Get("FullScreenMode") ?? "窗口";
        var shortcutModifiers = ShortcutHandler.ParseModifiers(_configuration.Get("ShortcutModifiers"));
        var selectedMonitorIndices = ParseMonitorIndices(_configuration.Get("FullScreenSelectedMonitors"));
        bool remoteResize = _configuration.GetBoolean("RemoteResize") ?? true;
        int pointerEventInterval = int.TryParse(_configuration.Get("PointerEventInterval"), out int interval)
            && interval >= 0 ? interval : 17;

        // 滚轮放大乘数（#79 续）：默认 3 = 对齐 Windows 本地一格 3 行。
        int wheelMultiplier = int.TryParse(_configuration.Get("WheelMultiplier"), out int wm)
            ? Math.Clamp(wm, 1, 5) : 3;

        ClearError();
        // 监听模式不重置 _credentialRetried、也不设 _authAddress：
        // 这里是等别人连进来，没有「服务器地址」可作凭据存储的键，
        // TryUseRememberedCredentials 自然返回 null，每次都由用户手输。
        // 别为此补 _authAddress——拿监听端口当键会把凭据存串。
        _connecting = true;
        using var cancellation = new CancellationTokenSource();
        PublishConnectionState(ReadConnectionState().Generation, cancellation);
        SetConnectingControls(true);
        SetStatus($"正在监听端口 {port}，等待服务器反向连入…", "AccentBrush");

        try
        {
            var connected = await Task.Run(() =>
            {
                var session = new VncSession();
                bool transferred = false;
                try
                {
                    using var registration = cancellation.Token.Register(session.RequestStop);
                    var initialized = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnInitialized(int width, int height, string name) => initialized.TrySetResult(name);
                    void OnInitializationError(string message, bool fatal)
                    { if (fatal) initialized.TrySetException(new IOException(message)); }
                    session.ServerInit += OnInitialized;
                    session.Error += OnInitializationError;
                    session.CredentialProvider = (credHost, secure, needsUser, needsPassword) =>
                        RequestCredentials(credHost, secure, needsUser, needsPassword, cancellation.Token);
                    session.CertificateVerifier = (status, certificate, fingerprint) =>
                        RequestTrust("无法验证服务器证书",
                            $"反向连入的服务器证书存在需要人工判断的问题（状态位 0x{status:X8}）。" +
                            "请通过可信渠道核对下面的指纹；确认前不要继续。",
                            fingerprint, cancellation.Token);
                    session.HostKeyVerifier = (key, fingerprint) =>
                        RequestTrust("需要核对 SSH 主机身份",
                            "反向连入的服务器提供了 SSH 主机密钥。首次连接或身份变化时必须人工核对。",
                            fingerprint, cancellation.Token);
                    try
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        // 监听模式：acceptTimeoutMs = 0 表示一直等，由取消令牌控制退出。
                        var result = session.Listen(port, 0, out string error);
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (result != VncConnectResult.Ok)
                            throw new IOException(
                                $"监听失败（{result.Describe()}）：{RfbErrorText.Localize(error)}");
                        quality.ApplyTo(session);
                        if (_configuration.GetBoolean("Audio") ?? true) session.SetAudioEnabled(true);
                        if (quality.AutoSelect) session.SetAutoSelectQuality(true);
                        if (!session.StartLoop())
                            throw new InvalidOperationException("无法启动会话事件循环（核心拒绝），已取消本次连接。");
                        string name = initialized.Task.WaitAsync(TimeSpan.FromMinutes(30), cancellation.Token)
                            .GetAwaiter().GetResult();
                        cancellation.Token.ThrowIfCancellationRequested();
                        transferred = true;
                        return (Session: session, Name: name);
                    }
                    finally
                    {
                        session.ServerInit -= OnInitialized;
                        session.Error -= OnInitializationError;
                        session.CredentialProvider = null;
                        session.CertificateVerifier = null;
                        session.HostKeyVerifier = null;
                    }
                }
                finally
                {
                    if (!transferred) { session.RequestStop(); session.Dispose(); }
                }
            });

            SessionWindow remote;
            try
            {
                remote = new SessionWindow(connected.Session, connected.Name, viewOnly,
                    acceptClipboard, sendClipboard, emulateMiddle, grabSystemKeys, alwaysCursor,
                    displayMode, shortcutModifiers, selectedMonitorIndices, remoteResize,
                    pointerEventInterval, foregroundRawInput, macShortcuts, wheelMultiplier, cursorType);
            }
            catch { connected.Session.RequestStop(); await Task.Run(connected.Session.Dispose); throw; }

            _sessionWindow = remote;
            _connectedAddress = $"listen::{port}";
            remote.Closed += (_, _) =>
            {
                _sessionWindow = null;
                _connectedAddress = "";
                if (!_closeWhenIdle)
                {
                    Show();
                    Activate();
                    if (remote.TerminationError is { Length: > 0 } reason)
                    {
                        SetStatus("反向连接中断", "ErrBrush");
                        ShowError("反向会话已中断：" + RfbErrorText.Localize(reason));
                        if (reconnectOnError) _ = ListenAsync(port);
                    }
                }
                if (_closeWhenIdle) Close();
            };
            Hide();
            remote.Show();
            SetStatus($"已接受反向连接：{connected.Name}", "OkBrush");
        }
        catch (OperationCanceledException)
        {
            SetStatus("已取消监听", "Text3Brush");
        }
        catch (Exception ex)
        {
            ShowError("监听失败：" + ex.Message);
            SetStatus("未连接", "Text3Brush");
        }
        finally
        {
            _connecting = false;
            PublishConnectionState(ReadConnectionState().Generation, null);
            SetConnectingControls(false);
        }
    }

    /// <summary>
    /// 建立 SSH 隧道并把地址换成隧道入口。
    /// 隧道进程在窗口关闭时统一清理，不留孤儿 ssh.exe。
    /// </summary>
    private async Task StartTunnelAsync(string gateway, string address)
    {
        if (!HistoryStore.TryParseConnectionAddress(address, out string host, out int port))
        {
            ShowError("-via 需要配合有效的服务器地址使用。");
            return;
        }

        SetStatus("正在通过 SSH 网关建立隧道…", "AccentBrush");
        var tunnel = new SshTunnel();
        string? error = await Task.Run(() => tunnel.Start(gateway, host, port));
        if (error is not null)
        {
            tunnel.Dispose();
            // 隧道失败同样要说清目标地址端口（大脑审核④：不只改主连接路径）
            ShowError($"隧道到 {host}:{port} 建立失败：{RfbErrorText.LocalizeSocketError(error, host, port)}");
            return;
        }

        _tunnel = tunnel;
        ServerInput.Text = tunnel.LocalAddress;
        SetStatus($"SSH 隧道已就绪：{tunnel.LocalAddress} → {host}:{port}", "OkBrush");
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        // 边框和圆角由 XAML 自己画，系统再切一次会在四角出现缺口。
        App.ApplyDarkTitleBar(this, systemRoundCorners: false);
        StateChanged += (_, _) => UpdateWindowFrame();
        UpdateWindowFrame();
    }

    // 自绘标题栏在最大化时贴住工作区；WPF 无边框窗口需要自己让出边框和圆角。
    private void UpdateWindowFrame()
    {
        bool maximized = WindowState == WindowState.Maximized;
        WindowFrame.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(9);
        WindowFrame.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
        MaximizeGlyph.Data = maximized
            ? Geometry.Parse("M2.5,0.5 H9.5 V7.5 H2.5 Z M0.5,2.5 V9.5 H7.5")
            : Geometry.Parse("M0.5,0.5 H9.5 V9.5 H0.5 Z");
        AutomationProperties.SetName(MaximizeButton, maximized ? "还原" : "最大化");
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // 同步原生 callback 只等待后台线程上的任务；UI 不使用 Wait、ShowDialog 或嵌套消息循环。
    private async Task ConnectAsync()
    {
        if (_connecting) { CancelConnection(); return; }
        if (_sessionWindow is not null) { _sessionWindow.Activate(); return; }
        // 新连接代次：本次连接所有 await 后的 UI 写入以此为准，
        // 旧连接晚返回的结果（代次已过期）直接丢弃，不污染新连接。
        int gen = ReadConnectionState().Generation + 1;
        PublishConnectionState(gen, ReadConnectionState().Cancellation);
        string server = ServerInput.Text.Trim();
        // 不变量（可判定）：连接使用的端口 = 地址框含 :port 时取地址框端口
        // （并回填端口框显示）；否则取端口框数值；端口框留空或非法时按 5900
        // 处理。任何路径产出的端口必须落在 [1,65535]。
        // 老写法不破：host:1 仍 = 5901（TigerVNC 显示器简写）；[::1] 走同一
        // TryParseConnectionAddress；历史/凭据存的地址串原样不动。
        if (!HistoryStore.TryParseConnectionAddress(server, out string host, out int port))
        {
            ShowError("请输入有效地址，例如 主机、主机:1 或 [::1]::5900；端口范围为 1–65535。");
            ServerInput.Focus();
            return;
        }
        // 端口框校验先于分支：不管地址框带不带端口，用户填了非法值都必须
        // 被告知（大脑审核②：地址框带端口时端口框非法值不能被绕过）。
        string portText = PortInput.Text.Trim();
        int requested = 0;
        if (portText.Length > 0 &&
            (!int.TryParse(portText, out requested) || requested < 1 || requested > 65535))
        {
            ShowError($"端口「{portText}」无效：范围为 1–65535，留空按 5900 处理。");
            PortInput.Focus();
            return;
        }
        // 地址框带端口 → 用 TryParseConnectionAddress 已解析出的 port，
        // 回填端口框显示「实际会连的端口」（host:1 → 显示 5901，不是字面 1）；
        // 地址框不带端口 → 用端口框值（空按 5900）。
        bool addressHasPort = TryExtractExplicitPort(server, out _);
        if (addressHasPort)
        {
            if (portText != port.ToString())
                PortInput.Text = port.ToString();
        }
        else if (portText.Length > 0 && requested != port)
        {
            port = requested;
        }

        // 在开始异步连接前保存一份，设置改动不会影响正在连接或已打开的会话。
        bool viewOnly = _configuration.GetBoolean("ViewOnly") ?? false;
        // 编码 / 压缩 / 质量必须在服务器第一次 SetEncodings 之前设好，
        // 连上后再改只会让服务器重发一次同样的配置，所以这里一次性取快照。
        var quality = EncodingSettings.FromConfiguration(_configuration);
        bool acceptClipboard = _configuration.GetBoolean("AcceptClipboard") ?? true;
        bool sendClipboard = _configuration.GetBoolean("SendClipboard") ?? true;
        bool emulateMiddle = _configuration.GetBoolean("EmulateMiddleButton") ?? false;
        bool grabSystemKeys = _configuration.GetBoolean("FullscreenSystemKeys") ?? false;
        bool foregroundRawInput = _configuration.GetBoolean("ForegroundRawInput") ?? false;
        bool macShortcuts = _configuration.GetBoolean("MacShortcutMapping") ?? true;
        bool sharedSession = _configuration.GetBoolean("Shared") ?? true;
        bool alwaysCursor = _configuration.GetBoolean("AlwaysCursor") ?? true;
        string cursorType = _configuration.Get("CursorType") ?? "系统";
        bool reconnectOnError = _configuration.GetBoolean("ReconnectOnError") ?? true;
        string displayMode = _configuration.Get("FullScreenMode") ?? "窗口";
        // 安全类型同样必须在 connect 之前设好：SecurityTypes 消息在握手时读取。
        string securityTypes = _configuration.Get("SecurityTypes") ?? "";
        string x509Ca = _configuration.Get("X509CA") ?? "";
        string x509Crl = _configuration.Get("X509CRL") ?? "";
        // 快捷键修饰键：配置里是逗号分隔的名字，翻成状态机的位掩码。
        var shortcutModifiers = ShortcutHandler.ParseModifiers(
            _configuration.Get("ShortcutModifiers"));
        // 选定显示器全屏用的屏幕编号（1 起），配置里是逗号分隔的整数。
        var selectedMonitorIndices = ParseMonitorIndices(_configuration.Get("FullScreenSelectedMonitors"));
        // 原版 playAudio 默认 true（HAVE_AUDIO 下）。
        bool playAudio = _configuration.GetBoolean("Audio") ?? true;
        // 原版 RemoteResize 默认 true：窗口变化时同步远程分辨率。
        bool remoteResize = _configuration.GetBoolean("RemoteResize") ?? true;
        // 鼠标事件合并间隔（毫秒）；0 表示不限速，每个事件都发。
        int pointerEventInterval = int.TryParse(_configuration.Get("PointerEventInterval"), out int interval)
            && interval >= 0 ? interval : 17;
        int wheelMultiplier = int.TryParse(_configuration.Get("WheelMultiplier"), out int wm2)
            ? Math.Clamp(wm2, 1, 5) : 3;
        ClearError();
        _credentialRetried = false;   // 每次新连接都允许先试一次记住的凭据。
        _usedRememberedCredential = false;
        _repromptAuthAfterFailure = false;
        // 不清 _rememberedPasswordRejected：它正是给「下一轮重连」用的，
        // 要留到认证面板弹出来时解释原因，面板显示后再清。
        // 认证回调在握手过程中触发，那时 _connectedAddress 还没赋值，
        // 所以这里先把用户输入的原始地址记到 _authAddress 上。
        _authAddress = server;
        _connecting = true;
        using var cancellation = new CancellationTokenSource();
        PublishConnectionState(gen, cancellation);
        SetConnectingControls(true);
        SetStatus("正在连接…", "AccentBrush");
        RunLog.Info($"开始连接: {server}");
        try
        {
            var connected = await Task.Run(() =>
            {
                var session = new VncSession();
                bool transferred = false;
                try
                {
                    // 先销毁取消注册，再销毁原生句柄，避免取消与 Dispose 并发使用句柄。
                    using var registration = cancellation.Token.Register(session.RequestStop);
                    var initialized = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    session.ServerInit += OnInitialized;
                    session.Error += OnInitializationError;
                    session.CredentialProvider = (credHost, secure, needsUser, needsPassword) =>
                        RequestCredentials(credHost, secure, needsUser, needsPassword, cancellation.Token);
                    session.CertificateVerifier = (status, certificate, fingerprint) =>
                        RequestTrust(
                            "无法验证服务器证书",
                            $"服务器 {host} 的证书存在需要人工判断的问题（状态位 0x{status:X8}）。" +
                            "证书签发者不受本机信任，或与地址不匹配。请联系管理员核对下面的指纹；" +
                            "确认前不要继续，也不要通过其他渠道输入密码。",
                            fingerprint, cancellation.Token);
                    session.HostKeyVerifier = (key, fingerprint) =>
                        RequestTrust(
                            "需要核对 SSH 主机身份",
                            $"服务器 {host} 提供了 SSH 主机密钥。首次连接或身份变化时必须人工核对，" +
                            "避免连到冒充的服务器。请通过可信渠道向管理员索取指纹。",
                            fingerprint, cancellation.Token);
                    try
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        // 共享标志随 ClientInit 一起发出，必须在 connect 之前设。
                        session.SetShared(sharedSession);
                        // 安全类型也必须在 connect 之前设；空串代表用户一个都没选，
                        // 核心会拒绝（-1），不能静默回落到默认值。
                        if (securityTypes.Length > 0)
                        {
                            if (!session.SetSecurityTypes(securityTypes))
                                throw new IOException(
                                    $"安全类型组合无效：{securityTypes}。本核心不支持其中某些类型，或一个都没选。");
                        }
                        if (x509Ca.Length > 0) session.SetX509CA(x509Ca);
                        if (x509Crl.Length > 0) session.SetX509CRL(x509Crl);
                        // 音频能力位同样随 SetEncodings 发出，必须在 connect 之前设。
                        if (playAudio) session.SetAudioEnabled(true);
                        // 自动选择质量：让核心按实测带宽在 JPEG 质量 8/6 之间切换。
                        if (quality.AutoSelect) session.SetAutoSelectQuality(true);
                        var result = session.Connect(host, port, out string error);
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (result != VncConnectResult.Ok)
                            throw new IOException(
                                $"连接 {host}:{port} 失败（{result.Describe()}）："
                                + RfbErrorText.LocalizeSocketError(error, host, port));
                        // 这三个 setter 同步写成员（只置 encodingChange 标志），
                        // 真正的 SetEncodings 在事件循环第一次 updateEncodings()
                        // 时发出。必须在 Connect 之后、StartLoop 之前设——之后再设
                        // 的话第一次请求已经带上默认编码了。
                        quality.ApplyTo(session);
                        if (!session.StartLoop())
                            throw new InvalidOperationException("无法启动会话事件循环（核心拒绝），已取消本次连接。");
                        // 握手超时：connect 本身是阻塞 P/Invoke，卡在
                        // TCP SYN 重传时取消令牌无法中断，只能靠这个上限
                        // 兜底。2 分钟足够慢网络完成 RFB 握手，又不会让
                        // 用户在防火墙丢包时干等好几分钟。
                        string name = initialized.Task
                            .WaitAsync(TimeSpan.FromMinutes(2), cancellation.Token)
                            .GetAwaiter().GetResult();
                        cancellation.Token.ThrowIfCancellationRequested();
                        transferred = true;
                        return (Session: session, Name: name);
                    }
                    finally
                    {
                        session.ServerInit -= OnInitialized;
                        session.Error -= OnInitializationError;
                        session.CredentialProvider = null;
                        session.CertificateVerifier = null;
                        session.HostKeyVerifier = null;
                    }
                    void OnInitialized(int width, int height, string name) => initialized.TrySetResult(name);
                    void OnInitializationError(string message, bool fatal)
                    { if (fatal) initialized.TrySetException(new IOException(message)); }
                }
                finally
                {
                    if (!transferred) { session.RequestStop(); session.Dispose(); }
                }
            });

            if (cancellation.IsCancellationRequested)
            {
                connected.Session.RequestStop();
                await Task.Run(connected.Session.Dispose);
                cancellation.Token.ThrowIfCancellationRequested();
            }

            SessionWindow remote;
            try
            {
                remote = new SessionWindow(connected.Session, connected.Name, viewOnly,
                    acceptClipboard, sendClipboard, emulateMiddle, grabSystemKeys, alwaysCursor,
                    displayMode, shortcutModifiers, selectedMonitorIndices, remoteResize,
                    pointerEventInterval, foregroundRawInput, macShortcuts, wheelMultiplier, cursorType);
            }
            catch { connected.Session.RequestStop(); await Task.Run(connected.Session.Dispose); throw; }
            _sessionWindow = remote;
            _connectedAddress = server;
            remote.Closed += (_, _) =>
            {
                _sessionWindow = null;
                _connectedAddress = "";
                if (!_closeWhenIdle)
                {
                    Show();
                    Activate();
                    if (remote.TerminationError is { Length: > 0 } reason)
                    {
                        SetStatus("连接中断", "ErrBrush");
                        // 只有网络层断线才值得重连。协议/认证/安全类型
                        // 不支持这类错误重试也是同样结果，自动重连只会
                        // 变成「连上 → 断 → 重连」的死循环。给用户明确
                        // 提示，让他们自己判断，而不是无限重连。
                        if (remote.TerminationRetryable)
                        {
                            ShowError("远程会话已中断：" + RfbErrorText.Localize(reason));
                            if (reconnectOnError) _ = TryReconnectAsync(server);
                        }
                        else
                        {
                            ShowError("无法建立远程会话：" + RfbErrorText.Localize(reason)
                                + "\n服务器可能不支持当前协议版本或安全类型，请核对服务器配置。");
                            SetStatus("连接失败", "ErrBrush");
                        }
                    }
                    else
                    {
                        SetStatus("未连接 · 会话已结束", "Text3Brush");
                        ShowInfo("远程会话已结束，可以再次连接。");
                    }
                    RefreshDetail();
                }
            };
            // 只有真实帧到达并绘制后才隐藏工作台，不用认证成功冒充桌面已显示。
            // 60ms 轮询；30 秒还没等到首帧就停掉并提示——否则连到
            // 「接受连接但永不推帧」的服务器时，这个定时器会一直空转。
            var firstFrame = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            var firstFrameStart = Stopwatch.GetTimestamp();
            firstFrame.Tick += (_, _) =>
            {
                if (remote.FindName("DesktopImage") is Image { Source: not null } && remote.IsVisible)
                {
                    firstFrame.Stop();
                    SetStatus("已连接", "OkBrush");
                    Hide();
                    return;
                }
                // 用 double 除：long/long 会截断成整秒，实际要等到 31 秒
                // 才触发，和注释里写的「30 秒」差一秒。
                if ((double)(Stopwatch.GetTimestamp() - firstFrameStart) / Stopwatch.Frequency > 30.0)
                {
                    firstFrame.Stop();
                    SetStatus("已连接 · 未收到画面", "WarnBrush");
                    ShowInfo("已连上服务器，但 30 秒内没收到任何画面。对方可能处于锁屏、"
                             + "没有可显示的桌面，或服务端异常。");
                }
            };
            remote.Closed += (_, _) => firstFrame.Stop();
            remote.Show();
            firstFrame.Start();
            _history.AddOrTouch(server);
            bool saved = SaveHistorySafe();
            _selected = _history.Entries.FirstOrDefault(entry => HistoryStore.SameServer(entry.Host, server));
            RefreshHistory();
            SetStatus("已连接 · 等待远程画面", "OkBrush");
            RunLog.Info($"连接成功: {server}");
            ShowInfo(saved ? "远程会话已建立；收到画面后自动收起工作台。" : "远程会话已建立，但连接记录保存失败。");
        }
        catch (OperationCanceledException)
        {
            ShowInfo("连接已取消，可以修改地址后重新连接。");
            SetStatus("未连接 · 已取消", "Text3Brush");
        }
        catch (TimeoutException)
        {
            // 握手超时（防火墙丢包、服务器无响应）。给出可操作的提示，
            // 而不是把 "The operation has timed out" 原样甩给用户。
            ShowError("连接超时：服务器在 2 分钟内未完成握手。\n" +
                      "请检查地址和端口是否正确、防火墙是否放行，然后重试。");
            SetStatus("连接超时", "ErrBrush");
        }
        catch (DllNotFoundException)
        {
            ShowError("核心 DLL 未找到：TuPigVNCCore.dll 需要与程序放在同一目录。");
            SetStatus("连接失败", "ErrBrush");
        }
        catch (EntryPointNotFoundException)
        {
            ShowError("核心 DLL 缺少所需接口，请核对前端与核心版本。");
            SetStatus("连接失败", "ErrBrush");
        }
        catch (Exception ex)
        {
            // 服务器通过 RFB 协议返回的认证失败原因是英文原文（例如
            // "Authentication or authorization failure"），直接甩给用户
            // 既突兀又看不懂。先尝试翻译成中文；认不出来的原样保留，
            // 不吞信息。
            string message = RfbErrorText.Localize(ex.Message);
            if (message.Contains("cert", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("hostkey", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("fingerprint", StringComparison.OrdinalIgnoreCase) || message.Contains("证书"))
                message += "\n证书 / 主机指纹确认已按拒绝处理。请通过可信渠道核对服务器身份后重试；不会自动接受未知证书。";
            RunLog.Error($"连接失败: {server} -> {ex.GetType().Name}: {ex.Message}");
            ShowError(message);
            SetStatus("连接失败", "ErrBrush");

            // 认证失败且刚才用的是「记住的密码」：那份密码已经是错的，
            // 留着只会让下次连接继续用旧密码失败，用户还以为记录删不掉。
            // 清掉它，并在 finally 之后自动重连一次——重连时存储已空，
            // 认证回调会弹出输入框，用户直接就能改密码。
            //
            // 为什么不能在这里直接重连：_connecting 此刻仍是 true，
            // ConnectAsync 开头的守卫会把它当成「用户点取消」。
            if (RfbErrorText.IsAuthenticationFailure(ex.Message) && _usedRememberedCredential)
            {
                // 清除失败不能打断重连流程（下面还要弹认证框让用户改密码），
                // 但必须留痕：用户下次连接会继续用这份错的密码失败。
                // 挪到后台线程：Forget 会取跨进程锁（最多等 10 秒），
                // 在 UI 线程会冻界面。整个「取锁→写盘→放锁」都在工作线程。
                //
                // 必须走 ForgetIf 而不是无条件 Forget：这次清密码在后台
                // 排队时会话可能已经结束、用户可能已经重连同一台并输过新
                // 密码。无条件 Forget 拿到锁就删——把用户刚存好的新密码一起
                // 删掉，下次连接又要重输，而且他不知道为什么。判断条件与
                // 下面处理结果的条件一致（本次连接仍是当前活动的）。
                var forgetCaptured = ReadConnectionState();
                bool ForgetStillValid() => ReferenceEquals(forgetCaptured, ReadConnectionState())
                    && !cancellation.Token.IsCancellationRequested;
                // 操作序号必须在 UI 线程取（发起顺序），不能写进 Task.Run 的
                // lambda——那会在工作线程执行，两个后台操作谁先取号就成谜了。
                long forgetSequence = CredentialStore.NextOperationSequence();
                var outcome = await Task.Run(() =>
                    CredentialStore.ForgetIf(server, ForgetStillValid, forgetSequence));
                // 代次未变且本次连接未被取消才处理结果：用户若已取消
                // （令牌置取消）或取消后重连（代次变），这次是过期连接，
                // 丢弃它的状态，不污染新连接（finally 清理照常执行）。
                // 凭据已写盘，不回滚。
                //
                // 被跳过（Skipped）时**绝不能**当成「已清除」：那会把
                // _usedRememberedCredential 置 false，下次连接反而不去试
                // 记住的密码，直接弹框——与「记住密码」这个功能相反。
                if (!outcome.Skipped
                    && gen == ReadConnectionState().Generation
                    && !cancellation.Token.IsCancellationRequested)
                {
                    if (outcome.Error is not null)
                        RunLog.Warn($"[credentials] 清除失效密码失败：{outcome.Error}");
                    _usedRememberedCredential = false;
                    _repromptAuthAfterFailure = true;
                    _rememberedPasswordRejected = true;
                }
            }
        }
        finally
        {
            _credentials?.TrySetResult(null);
            _credentials = null;
            _trust?.TrySetResult(false);
            _trust = null;
            TrustCheck.IsChecked = false;
            TrustPanel.Visibility = Visibility.Collapsed;
            AuthPassword.Clear();
            AuthUser.Clear();
            AuthPanel.Visibility = Visibility.Collapsed;
            // 兜底：任何路径（信任确认后自动登录、服务器不要密码、
            // 认证失败）收起面板后都把撑高的窗口还原，否则会话期
            // 一直比正常高一截，下次连接还会继续往上叠。
            ShrinkAfterOverlay();
            PublishConnectionState(gen, null);
            _connecting = false;
            SetConnectingControls(false);
            RefreshDetail();
            _authAddress = "";
            if (_closeWhenIdle) Close();
        }

        // 必须在 finally 之后：那时 _connecting 已经复位，守卫才放行。
        //
        // 重连前先记下要连的地址：用户可能在这个空档里关窗或改成
        // 别的服务器，那样就不该再按旧地址自动重连。
        // 不弹 ShowInfo——下一轮 ConnectAsync 开头的 ClearError 会立刻
        // 把它清掉，用户只会看到闪一下；原因改由认证面板的说明文字讲。
        bool reprompt = _repromptAuthAfterFailure && !_closeWhenIdle
                        && string.Equals(ServerInput.Text.Trim(), server, StringComparison.Ordinal);
        _repromptAuthAfterFailure = false;
        if (reprompt) await ConnectAsync();
    }

    /// <summary>
    /// 尝试用记住的凭据完成认证。没有可用的返回 null。
    ///
    /// 为什么单独抽出来：这是纯逻辑（查存储 + 打标记），不碰界面，
    /// 可以直接单测。放在 <see cref="RequestCredentials"/> 里的话，
    /// 测试一旦走到「没有凭据」分支就会卡在弹表单的异步等待上
    /// ——那个分支要消息泵才推进，测试进程没有，直接死锁。
    ///
    /// 地址必须用 <c>_authAddress</c> 而不是 <c>_connectedAddress</c>：
    /// 后者要等握手成功才有值，而认证正是握手过程中发生的，
    /// 用它会永远查不到已保存的密码（这个 bug 真出现过）。
    /// </summary>
    private (string User, string Password)? TryUseRememberedCredentials()
    {
        // 已经试过一次就不再试：服务器拒绝后必须让用户手动改密码，
        // 否则会拿同一份错密码反复重试。
        if (_credentialRetried) return null;
        if (_authAddress is not { Length: > 0 } address) return null;
        if (CredentialStore.Load(address) is not { } saved) return null;

        _credentialRetried = true;
        // 记一笔「这次是自动用的旧密码」：认证失败后才知道该清掉它并
        // 重新弹框让用户改，而不是拿同一份错密码反复试。
        _usedRememberedCredential = true;
        return saved;
    }

    private (string User, string Password)? RequestCredentials(string host, bool secure, bool needsUser, bool needsPassword, CancellationToken token)
    {
        // 先看有没有记住的凭据。有的话直接返回，不打扰用户。
        if (TryUseRememberedCredentials() is { } remembered)
            return remembered;

        // 用户名可以先填上次用过的（密码仍留空，用户自己决定）。
        // Load 会取跨进程锁（最长等 10 秒），必须在后台线程读——
        // 此刻还在原生回调的后台网络线程，提到 Dispatcher.InvokeAsync
        // 之前就不再冻 UI。读到的用户名传进闭包，回调里只赋值不读盘。
        string? lastUser = _authAddress is { Length: > 0 } addr
            ? CredentialStore.Load(addr)?.Username : null;

        var response = new TaskCompletionSource<(string User, string Password)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested || _closeWhenIdle) { response.TrySetResult(null); return; }
            _credentials?.TrySetResult(null);
            _credentials = response;
            _needsUser = needsUser;
            _needsPassword = needsPassword;
            AuthCaption.Text = $"{host} 需要认证 · {(secure ? "传输已加密" : "传输未加密，请确认网络可信")}。";
            AuthUserField.Visibility = needsUser ? Visibility.Visible : Visibility.Collapsed;
            AuthPasswordField.Visibility = needsPassword ? Visibility.Visible : Visibility.Collapsed;
            // 记住密码只在需要密码时才有意义。
            AuthKeepPassword.Visibility = needsPassword ? Visibility.Visible : Visibility.Collapsed;
            AuthKeepPassword.IsChecked = false;
            AuthUser.Text = needsUser && lastUser is not null ? lastUser : "";
            AuthPassword.Clear();
            AuthError.Text = "";
            AuthError.Visibility = Visibility.Collapsed;
            // 上一轮「记住的密码」被拒才走到这里：说清原因，否则突然
            // 弹出登录框，用户会以为是别的问题（比如网络）。
            if (_rememberedPasswordRejected)
            {
                _rememberedPasswordRejected = false;
                AuthCaption.Text = "之前记住的密码已被服务器拒绝，已清除。请重新输入正确的密码。\n"
                                   + AuthCaption.Text;
            }
            AuthPanel.Visibility = Visibility.Visible;
            // 认证面板在地址栏下面展开，会把主区挤小。撑高窗口，
            // 让「密码框 + 记住密码 + 按钮」完整可见，不用手动拉。
            GrowForOverlay();
            SetStatus("等待认证", "AccentBrush");
            if (needsUser) AuthUser.Focus(); else if (needsPassword) AuthPassword.Focus(); else AuthContinue.Focus();
        }).Task.WaitAsync(token).GetAwaiter().GetResult();
        // 等待期间被取消（用户在认证框弹出前/中取消连接）会抛
        // OperationCanceledException。这个方法是从原生回调里同步调的，
        // 异常穿透 C++ 栈会破坏协议状态甚至 terminate 进程。
        // 和 RequestTrust 保持一致：取消当作「没拿到凭据」，返回 null。
        //
        // #85（2026-12-31）：等待**必须有超时**。此方法同步阻塞着原生
        // 建连线程（它持着 connectMutex_），用户离开电脑时认证框会
        // 永远挂着——建连线程和那把锁被无限期占用。120 秒没有输入
        // 按「取消」处理（返回 null → 原生抛 auth_cancelled → 建连
        // 干净退出、释放锁）。超时值对齐主流 VNC 客户端（TigerVNC
        // 认证等待 120s）。token 取消仍然即时生效，两者取先到者。
        try
        {
            return response.Task.WaitAsync(CredentialWaitTimeout, token)
                .GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            // 超时先撤掉挂在 UI 上的 pending 响应（用户回来点「继续」
            // 不能再打进一个已经放弃的连接），再按取消返回。
            _credentials?.TrySetResult(null);
            _credentials = null;
            /* ⚠ 本方法跑在原生建连线程上，不能直接碰 UI 控件
               （SetStatus 内部直接给 StatusText 赋值会抛
               InvalidOperationException）。状态更新排给 UI 线程。 */
            Dispatcher.InvokeAsync(() =>
                SetStatus("认证等待超时（120 秒），连接已取消", "ErrBrush"));
            return null;
        }
        catch (OperationCanceledException)
        {
            _credentials = null;
            return null;
        }
    }

    /// <summary>
    /// 证书或 SSH 主机密钥需要确认。默认拒绝：没有用户勾选并点“仅本次继续”，
    /// 连接就停在原地，不会静默接受未知身份。
    /// </summary>
    private bool RequestTrust(string title, string caption, string fingerprint, CancellationToken token)
    {
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || _closeWhenIdle) { response.TrySetResult(false); return; }
                _trust?.TrySetResult(false);
                _trust = response;
                TrustTitle.Text = title;
                TrustCaption.Text = caption;
                TrustFingerprintText.Text = "SHA-256：" + fingerprint;
                TrustCheck.IsChecked = false;   // 每次重新确认，不沿用上一次的勾选。
                TrustAccept.IsEnabled = false;
                TrustPanel.Visibility = Visibility.Visible;
                // 信任面板比认证面板更高（指纹 + 勾选 + 两个按钮），
                // 同样撑高窗口，别让「仅本次继续」按钮被挤到看不见。
                GrowForOverlay();
                SetStatus("等待核对服务器身份", "WarnBrush");
                TrustCheck.Focus();
            }).Task.WaitAsync(token).GetAwaiter().GetResult();
            return response.Task.WaitAsync(token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // 取消不是“接受”：静默拒绝，绝不把取消异常抛回原生网络线程。
            return false;
        }
        finally
        {
            // 无论走哪条路径都摘掉等待，避免界面留着一个永远等不到结果的确认。
            if (ReferenceEquals(_trust, response)) _trust = null;
        }
    }

    private void TrustCheck_Changed(object sender, RoutedEventArgs e)
    {
        // 只有用户自己勾选后才允许继续；代码里的清除不会解锁。
        TrustAccept.IsEnabled = TrustCheck.IsChecked == true;
    }

    private void TrustAccept_Click(object sender, RoutedEventArgs e)
    {
        if (_trust is null || TrustCheck.IsChecked != true) return;
        var response = _trust;
        _trust = null;
        TrustPanel.Visibility = Visibility.Collapsed;
        // 信任面板收起后可能不再弹认证表单（记住的凭据 / 无密码），
        // 那样 ConnectAsync 的 finally 之前高度还停在撑高状态。
        // 这里主动还原一次（幂等：没撑高时是 no-op）。
        ShrinkAfterOverlay();
        SetStatus("正在使用本次确认的身份", "AccentBrush");
        response.TrySetResult(true);
    }

    private void TrustReject_Click(object sender, RoutedEventArgs e) => CancelConnection();

    /// <summary>
    /// 断线后按退避策略自动重连。每次都用新的策略实例，
    /// 所以一次断线最多重试 <see cref="ReconnectPolicy.MaxAttempts"/> 次；
    /// 重连成功后再断线会重新开始计数。
    /// </summary>
    private async Task TryReconnectAsync(string address)
    {
        var policy = new ReconnectPolicy();
        while (policy.CanRetry && !_closeWhenIdle)
        {
            var delay = policy.NextDelay();
            if (delay is not { } wait) break;

            SetStatus($"连接中断 · {wait.TotalSeconds:F0} 秒后重连（第 {policy.Attempts}/{ReconnectPolicy.MaxAttempts} 次）", "WarnBrush");
            ShowInfo($"连接已中断，{wait.TotalSeconds:F0} 秒后自动重连（第 {policy.Attempts}/{ReconnectPolicy.MaxAttempts} 次）。");
            // 必须带取消令牌：不带的话 Task.Delay 永不抛
            // OperationCanceledException，下面那段 catch 是死分支，
            // 用户关窗/取消要等完整个退避延迟（最长 30 秒）才响应。
            // _connectionCancellation 在 CancelConnection 里被 Cancel。
            try
            {
                var token = ReadConnectionState().Cancellation?.Token ?? CancellationToken.None;
                await Task.Delay(wait, token);
            }
            catch (OperationCanceledException) { break; }

            if (_closeWhenIdle || _connecting || _sessionWindow is not null) return;

            // 只有地址没被用户改掉才重连，避免连到别的服务器。
            if (!string.Equals(ServerInput.Text.Trim(), address, StringComparison.Ordinal)) return;
            ClearError();
            await ConnectAsync();
            // ConnectAsync 成功会建出会话窗口；失败则状态回到未连接，继续下一轮。
            if (_sessionWindow is not null)
            {
                SetStatus("已重连", "OkBrush");
                return;
            }
        }

        if (!_closeWhenIdle)
        {
            SetStatus("重连失败", "ErrBrush");
            ShowError($"自动重连 {ReconnectPolicy.MaxAttempts} 次仍未成功，请检查网络或服务器状态后手动重试。");
        }
    }

    private async void AuthContinue_Click(object sender, RoutedEventArgs e)
    {
        // 兜底：这是 async void 事件处理器，任何漏出去的异常都会直接崩
        // WPF 进程，还会留下一个永远没人完成的 response（原生回调线程
        // 就等在那儿）。正常路径下 Save/Forget 自己把异常转成错误字符串，
        // 走不到这里；但 Task.Run 的调度失败或未来新加的 await 可能抛。
        // 兜住：记日志、告诉原生侧「没拿到凭据」、给用户一句可重试的提示。
        var pending = _credentials;
        var pendingState = ReadConnectionState();
        try
        {
            await AuthContinueCoreAsync();
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[auth] 提交认证时出错：{ex.GetType().Name}: {ex.Message}");
            // ① 无条件完成 response：原生回调线程在等它，不做就永久挂起。
            //    这一步和「提示用户」是两件独立的事，不能因为下面不提示就跳过。
            pending?.TrySetResult(null);
            // ② 提示按代次决定：异常可能是**旧连接**晚到的，那时用户已经在
            //    新连接上——给他弹一条「提交认证时出错了」会让他以为刚连上的
            //    这次出了问题。连接状态没变才提示。
            if (ReferenceEquals(pendingState, ReadConnectionState()))
                ShowError("提交认证时出错了，请重试。");
        }
    }

    private async Task AuthContinueCoreAsync()
    {
        if (_credentials is null) return;
        if (_needsUser && string.IsNullOrWhiteSpace(AuthUser.Text))
        {
            AuthError.Text = "请填写服务器要求的用户名。";
            AuthError.Visibility = Visibility.Visible;
            AuthUser.Focus();
            return;
        }
        var response = _credentials;
        _credentials = null;
        // 记下本次连接的代次和**取消源对象**：下面 await 后台写盘会让出 UI，
        // 期间用户可能点取消（令牌置取消）、取消后马上开始下次连接（代次变），
        // 或本次连接已经结束（finally 把 _connectionCancellation 置 null）。
        // 这些情况都必须丢弃本次过期结果，不能提交旧 response、不能覆盖
        // 当前状态。
        //
        // 为什么不能只看令牌：ConnectAsync 的 finally 只是把连接状态里的
        // 取消源置 null，`using var cts` 的 Dispose 并不会 Cancel——令牌
        // IsCancellationRequested 仍是 false。连接结束但还没发起下一次连接时，
        // 代次没变、令牌没取消，只看这两样会让晚返回的保存结果覆盖「连接
        // 失败」错误提示。所以必须核对捕获的**整份连接身份**（代次 + 取消源
        // 对象）是否仍是当前那一份。
        //
        // 用 Volatile.Read 取快照（不是普通字段读）：下面 StillValid 会在
        // Task.Run 的工作线程上再读一次，必须能看到 UI 线程的发布。
        var captured = ReadConnectionState();
        int gen = captured.Generation;
        string user = _needsUser ? AuthUser.Text : "";
        string password = _needsPassword ? AuthPassword.Password : "";
        var value = (user, password);

        // 勾了「记住密码」就存起来；没勾则清掉旧的记录，避免留着过期密码。
        // 地址同样用 _authAddress：此刻握手还没结束，_connectedAddress 仍是空串。
        //
        // 写盘挪到后台线程：Save/Forget 会取跨进程锁（最多等 10 秒），
        // 在 UI 线程会冻界面。整个「取锁→迁移重试→写盘→放锁」都在
        // Task.Run 的工作线程（Mutex 取放同线程）。错误先收集，稍后
        // 统一显示——不能被下面的「正在认证…」盖掉。
        string? credentialError = null;
        if (_needsPassword && _authAddress is { Length: > 0 } address)
        {
            // 落盘前再核一次「本次操作是否仍属于当前连接」。为什么必须在
            // **持锁后**核：同一地址可以出现两个并发的后台写盘——用户点
            // 继续（旧密码正在写）、点取消、马上重连同一台、再输新密码。
            // 两个写盘争同一个跨进程锁，后拿到的后落盘；若旧操作排队时先
            // 拿锁，它就会用旧密码覆盖新密码。把这个判断传进
            // SaveIf/ForgetIf，让过期的那次在持锁后、写盘前直接放弃。
            //
            // 比较的是**整份快照**（ReferenceEquals），不是逐个字段：分别
            // 比较会出现「新代次配旧取消源」的中间态。Volatile.Read 保证
            // 工作线程看到的是最近一次发布的一致快照。
            bool StillValid() => ReferenceEquals(captured, ReadConnectionState())
                && captured.Cancellation?.IsCancellationRequested != true;
            // 操作序号必须在**这里**（UI 线程、发起写盘之前）取：取号顺序
            // 就是用户发起操作的顺序。放进 Task.Run 里取，两个工作线程谁
            // 先抢到号就不确定了，序号反而失去意义。
            long sequence = CredentialStore.NextOperationSequence();
            if (AuthKeepPassword.IsChecked == true)
            {
                credentialError = (await Task.Run(() =>
                    CredentialStore.SaveIf(address, user, password, StillValid, sequence))).Error;
            }
            // 没勾「记住密码」：清掉旧记录。失败要告诉用户，
            // 否则他以为密码已经删了，下次连接却还在用旧密码。
            else
            {
                credentialError = (await Task.Run(() =>
                    CredentialStore.ForgetIf(address, StillValid, sequence))).Error;
            }
        }
        // 本次连接已过期：被取消（令牌置取消）、已被新连接取代（代次变）、
        // 或已经结束（finally 把连接状态里的取消源置 null，或换成了
        // 别的连接对象）。任一条成立都丢弃——不提交 response、不写状态。
        // 取消状态（「正在取消…」）、下一次连接状态和本次连接的失败提示，
        // 都不该被这个过期结果覆盖。
        // 注意：凭据已经写盘，不回滚——落盘的事实不假装撤销。
        if (!ReferenceEquals(captured, ReadConnectionState())
            || captured.Cancellation?.IsCancellationRequested == true)
        {
            // 必须完成这个 response，不能直接 return。
            //
            // _credentials 已经置 null，CancelConnection 和 ConnectAsync 的
            // finally 都再也碰不到它——只有这里能让它结束。原生回调线程在
            // RequestCredentials 里 `response.Task.WaitAsync(token)` 等它，
            // 靠 token 取消解围的话，将来任何一条新的过期路径忘了 Cancel
            // 就是永久挂起。这里明确告诉原生侧「这次没拿到凭据」，
            // 让它干净地失败（VncInterop: result is null → return 0）。
            //
            // TrySetResult 只会完成一次，重复调用安全。
            response.TrySetResult(null);
            return;
        }

        // 核心在服务器拒绝认证时会再调一次 RequestCredentials；
        // 只有第一次允许用记住的凭据，第二次必须让用户手动改。
        _credentialRetried = true;

        AuthPassword.Clear();
        AuthPanel.Visibility = Visibility.Collapsed;
        ShrinkAfterOverlay();
        response.TrySetResult(value);
        // 凭据保存/清除失败时保留错误提示——不能被「正在认证…」盖掉，
        // 否则用户看不到失败，以为密码已经存/删了。
        SetStatus(credentialError ?? "正在认证…",
                  credentialError is null ? "AccentBrush" : "ErrBrush");
    }
    private void AuthPassword_KeyDown(object sender, KeyEventArgs e)
    { if (e.Key == Key.Enter) { e.Handled = true; AuthContinue_Click(sender, e); } }
    private void CancelConnect_Click(object sender, RoutedEventArgs e) => CancelConnection();
    private void CancelConnection()
    {
        _credentials?.TrySetResult(null);
        _credentials = null;
        _trust?.TrySetResult(false);
        _trust = null;
        TrustCheck.IsChecked = false;
        TrustPanel.Visibility = Visibility.Collapsed;
        AuthPassword.Clear();
        AuthPanel.Visibility = Visibility.Collapsed;
        ShrinkAfterOverlay();
        ReadConnectionState().Cancellation?.Cancel();
        SetStatus("正在取消…", "Text3Brush");
        ConnectButton.IsEnabled = false;
    }
    private void SetConnectingControls(bool busy)
    {
        ServerInput.IsEnabled = !busy;
        LoadButton.IsEnabled = !busy;
        DetailConnect.IsEnabled = !busy && _selected is not null;
        ConnectButton.IsEnabled = true;
        SetButton(ConnectButton, busy ? "取消" : "连接", busy ? "cancel" : "connect");
    }
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_connecting)
        {
            e.Cancel = true;
            _closeWhenIdle = true;
            CancelConnection();
        }
        else if (_sessionWindow is not null)
        {
            // 关闭工作台时先按现有 SessionWindow 的异步清理流程断开。
            // 守卫防重入：SessionWindow 异步关闭较慢时用户连点 X，
            // 每次都会 += 一个 Close 处理器，造成订阅泄漏（虽幂等不崩）。
            e.Cancel = true;
            if (_closeWhenIdle) return;   // 已经在关闭流程里，别再叠加处理器。
            _closeWhenIdle = true;
            _sessionWindow.Closed += (_, _) => Close();
            _sessionWindow.Close();
        }
        else
        {
            // 真正关窗：清理 SSH 隧道和本机共享，不留孤儿进程。
            _tunnel?.Dispose();
            _tunnel = null;
            _sharing.Dispose();
        }
    }
    private void Connect_Click(object sender, RoutedEventArgs e) => _ = ConnectAsync();
    private void ServerInput_KeyDown(object sender, KeyEventArgs e)
    { if (e.Key == Key.Enter) { e.Handled = true; _ = ConnectAsync(); } }
    /// <summary>
    /// 「谁最后被编辑」标记：地址框 vs 端口框。
    ///
    /// <para><b>为什么需要</b>：端口框既是对地址里端口的**回显**，又是用户
    /// 可以**覆盖**的输入框。两种意图会打架：
    /// 地址框写 <c>host:5901</c> → 端口框该显示 5901；
    /// 用户随后在端口框填 5902 → 地址框不该被覆盖；
    /// 用户再改地址框成 <c>host</c> → 端口框该**清空**（回到 5900），
    /// 而不是留着上一次的 5902 显示一个「实际不会用」的数字。</para>
    ///
    /// <para><b>判定方式</b>：用焦点——谁最后获得焦点谁说了算。
    /// 用户在端口框打字时焦点在端口框，地址框的 TextChanged 不动端口框；
    /// 用户改地址框时焦点在地址框，端口框跟随地址。</para>
    ///
    /// <para><b>⚠️ 这个标志的准确语义（2026-12-23 澄清，2026-12-24 修正措辞）</b>：
    /// 它表示的是「**此刻焦点既不在端口框、也不在地址框**，而端口框里的值又是
    /// <b>用户自己填的</b>」这一种状态，**不是**「用户曾经填过端口」。
    ///
    /// 它<b>只在 PortInput_GotFocus 里更新</b>，而那里判断的是「聚焦那一刻
    /// 端口框是不是非空」：
    /// <list type="bullet">
    /// <item>端口框里<b>已有值</b>时点进去 → 记成 true → 之后焦点移到**别处**
    ///       （指既不是地址框、也不是端口框，例如历史列表、按钮）时，
    ///       端口框保住用户填的值。</item>
    /// <item>点进<b>空</b>的端口框再打字 → 聚焦那一刻是空的 → 记成 false；
    ///       之后打字走的 PortInput_TextChanged <b>不会</b>更新它 →
    ///       它一直是 false → 焦点移走后，端口框<b>跟随地址</b>。</item>
    /// </list>
    ///
    /// <para><b>已知边界（2026-12-24 实测确认，既有行为、非缺陷）</b>：
    /// 保护条件是「<b>两个框都无焦点</b>」（见 ServerInput_TextChanged 的判断）。
    /// 所以只要焦点**仍在端口框里**，程序改写地址框就会覆盖端口框。
    /// 能走到这个组合的只有命令行 <c>-via</c> 建隧道一条路径
    /// （StartTunnelAsync 是异步的，隧道建好时焦点可能还在端口框）——
    /// 而该场景下隧道入口地址本来就<b>应该</b>覆盖用户手填的端口
    /// （用户要连的是隧道那一端），所以这里「不保护」是对的，不是要修的 bug。
    /// 其余程序改写地址框的路径（点历史记录、载入配置）焦点都在列表/按钮上，
    /// 两框皆无焦点，保护正常生效。</para>
    ///
    /// 这不是缺陷，是规则本身：主规则是「<b>地址框带 :port 时以地址框为准</b>
    /// 并回填端口框」（2026-12-14 定）；「用户刚在端口框里填过值」只是一条例外，
    /// 而例外的判据是<b>焦点</b>——用户转去改地址框了，地址就该说了算。
    /// 2026-12-23 我曾把这条误判成「用户填的端口被悄悄覆盖」的 bug，
    /// 记成 issue #73 后自查推翻并关单。</para>
    /// </summary>
    private bool _portEditedByUser;

    private void ServerInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ServerPlaceholder is null) return;
        ServerPlaceholder.Visibility = ServerInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        /* 不变量（可判定）：地址框与端口框显示的端口必须一致——
           地址带端口时端口框显示它；地址不带端口时端口框**必须为空**
           （空 = 5900）。残留旧值会让用户以为连的是那个端口，实际连的
           是 5900——「端口没清理掉」就是这么来的（2026-12-23 反馈：
           把 host::5 删成 host::，端口框还留着 5）。

           例外：用户刚在端口框里手动填过值时，地址框的变化不覆盖它
           （用户的显式指定优先）——用焦点判定，判据就是下面这个条件：
           **两个框都无焦点**（用户去了别处）且端口框的值是用户填的。
           焦点若仍停在任一个框里，就不算「用户已经离开」，地址说了算。
           边界细节见 _portEditedByUser 的文档注释。 */
        if (PortInput is null) return;
        if (!PortInput.IsKeyboardFocusWithin && !ServerInput.IsKeyboardFocusWithin
            && _portEditedByUser)
            return;
        if (TryExtractExplicitPort(ServerInput.Text.Trim(), out int p))
            PortInput.Text = p.ToString();
        else if (PortInput.Text.Length > 0)
            PortInput.Text = "";   // 地址不带端口 → 端口框回到「空 = 5900」
    }

    /// <summary>端口框被用户编辑 → 记下「端口是用户说了算」。</summary>
    private void PortInput_GotFocus(object sender, RoutedEventArgs e)
    {
        _portEditedByUser = PortInput.Text.Trim().Length > 0;
    }

    /// <summary>端口框失去焦点且内容为空 → 恢复「地址说了算」。</summary>
    private void PortInput_LostFocus(object sender, RoutedEventArgs e)
    {
        if (PortInput.Text.Trim().Length == 0) _portEditedByUser = false;
    }

    /// <summary>
    /// 判断地址串是否显式带了端口（host:port / [::1]:port / host::5900）。
    /// 只判断「有没有」，取值仍走 TryParseConnectionAddress（单一解析来源，
    /// 不写第二套——两侧解析不一致正是这次要修的病根）。
    /// 注意：调用方（Connect_Click）必须已经用 TryParseConnectionAddress
    /// 解析过 port——本方法不再解析，避免与实际连接端口不一致。
    /// </summary>
    private static bool TryExtractExplicitPort(string input, out int port)
    {
        port = 0;
        if (!HistoryStore.TryParseConnectionAddress(input, out _, out int parsed))
            return false;
        // 无端口时 TryParseConnectionAddress 返回 BasePort——区分
        // 「显式 5900」和「缺省 5900」：显式带冒号才算带端口。
        int colon = input.LastIndexOf(':');
        if (colon < 0) return false;
        // [::1] 无端口时 lastColon 是 IPv6 分隔符——要求冒号后面全是数字
        string tail = input[(colon + 1)..].Trim();
        if (tail.Length == 0 || !tail.All(char.IsAsciiDigit)) return false;
        port = parsed;
        return true;
    }

    private void PortInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (PortHint is null) return;
        string t = PortInput.Text.Trim();
        if (t.Length == 0)
        {
            PortHint.Visibility = Visibility.Collapsed;
            return;
        }
        if (!int.TryParse(t, out int v) || v < 1 || v > 65535)
        {
            PortHint.Text = "1–65535";
            PortHint.Visibility = Visibility.Visible;
        }
        else
        {
            PortHint.Visibility = Visibility.Collapsed;
        }
    }
    private void SetStatus(string text, string brush)
    { StatusText.Text = text; StatusLight.Fill = (Brush)FindResource(brush); }

    private void Navigation_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string page } || RecordsPage is null) return;
        _page = page;
        bool records = page is "recent" or "all";
        RecordsPage.Visibility = Inspector.Visibility = records ? Visibility.Visible : Visibility.Collapsed;
        SharePage.Visibility = page == "share" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = page == "about" ? Visibility.Visible : Visibility.Collapsed;
        if (records) RefreshHistory();
        if (page == "share") RenderShare();
        if (page == "settings") RenderSettings();
        // 进「更新与关于」页就自动查一次远端版本，别让用户先点「检查更新」
        // 才知道有没有新版本。只查一次：_autoCheckedUpdate 记住已经查过，
        // 来回切页面不重复打 GitHub 接口（有速率限制）。
        if (page == "about")
        {
            // 进过更新页=用户已经看到更新信息，红点使命完成（#69）。
            ShowUpdateBadge(false);
            if (AutoCheckUpdateOnAbout && !_autoCheckedUpdate)
            {
                _autoCheckedUpdate = true;
                _ = CheckUpdateAsync(token => Task.Run(UpdateService.FetchLatest, token));
            }
        }

        QueueWindowFit();
    }

    // ============================================================
    // 本机共享（被控端）
    // ============================================================

    /// <summary>用当前共享状态刷新共享页的状态灯、地址和按钮可用性。</summary>
    private void RenderShare()
    {
        if (ShareStatusText is null) return;

        if (!_sharing.IsAvailable)
        {
            ShareLight.Fill = (Brush)FindResource("ErrBrush");
            ShareStatusText.Text = "共享不可用";
            ShareAddressText.Text = $"缺少被控端程序：{_sharing.ServerPath}";
            ShareStart.IsEnabled = false;
            ShareStop.IsEnabled = false;
            return;
        }

        bool running = _sharing.IsRunning;
        ShareLight.Fill = (Brush)FindResource(running ? "OkBrush" : "Text3Brush");
        ShareStatusText.Text = running ? "共享中" : "未开启共享";
        ShareStart.IsEnabled = !running;
        ShareStop.IsEnabled = running;

        if (!running)
        {
            ShareAddressText.Text = "开启后这里显示对方可连接的地址。";
            return;
        }

        // 端口从输入框取；解析失败时退回默认值，不因为一个空字符串
        // 让整页状态显示成乱码。
        int port = int.TryParse(SharePort.Text, out int p) && p is > 0 and <= 65535
            ? p : SharingService.DefaultPort;
        var addresses = SharingService.GetLocalAddresses();
        ShareAddressText.Text = "对方可以连接：\n" +
            string.Join("\n", addresses.Select(a => $"{a}:{port}"));
    }

    private void ShareStart_Click(object sender, RoutedEventArgs e)
    {
        if (SharePort is null || SharePassword is null) return;

        if (!int.TryParse(SharePort.Text, out int port) || port is < 1 or > 65535)
        {
            ShareNotice.Text = "端口必须是 1-65535 之间的整数。";
            ShareNotice.Foreground = (Brush)FindResource("ErrBrush");
            return;
        }

        string? error = _sharing.Start(port, SharePassword.Password, ShareViewOnly.IsChecked == true);
        if (error is not null)
        {
            ShareNotice.Text = error;
            ShareNotice.Foreground = (Brush)FindResource("ErrBrush");
            RenderShare();
            return;
        }

        // 密码别留在界面上——共享起来之后它就该只存在于服务端。
        SharePassword.Clear();
        ShareNotice.Text = "共享已开启。把这个页面上的地址告诉对方，就能连进来。";
        ShareNotice.Foreground = (Brush)FindResource("OkBrush");
        RenderShare();
    }

    private void ShareStop_Click(object sender, RoutedEventArgs e)
    {
        _sharing.Stop();
        ShareNotice.Text = "共享已停止。";
        ShareNotice.Foreground = (Brush)FindResource("Text2Brush");
        RenderShare();
    }

    /// <summary>
    /// 探测对方系统：用管理员凭据查远程 WMI，判断能不能部署、走哪条路。
    ///
    /// 为什么先探测不直接装：
    ///   · 让对方知道「家庭版也能被 VNC 连」（RDP 连家庭版都不给连）
    ///   · 提前暴露「445 被拦」这类环境问题，别等拷文件时才发现
    ///   · 32 位系统装不了 64 位被控端，先拦住比装一半失败好
    /// </summary>
    private async void DeployProbe_Click(object sender, RoutedEventArgs e)
    {
        if (DeployHost is null || DeployUser is null || DeployPassword is null) return;

        string host = DeployHost.Text.Trim();
        string user = DeployUser.Text.Trim();
        string password = DeployPassword.Password;

        if (host.Length == 0)
        {
            ShowDeployResult("请先填对方地址。", isError: true);
            return;
        }
        if (user.Length == 0)
        {
            ShowDeployResult("请填管理员账号。本地账户写 .\\用户名。", isError: true);
            return;
        }
        if (password.Length == 0)
        {
            ShowDeployResult("请填管理员密码。", isError: true);
            return;
        }

        DeployProbe.IsEnabled = false;
        ShowDeployResult("正在探测对方系统，最长等 20 秒……", isError: false);

        try
        {
            // WMI 查询会阻塞，扔到线程池；UI 线程只负责回来改界面。
            var info = await Task.Run(() => RemoteDeployService.Probe(host, user, password));

            if (!info.Reachable)
            {
                ShowDeployResult(RemoteDeployService.Advise(info), isError: true);
                return;
            }

            // 系统能连上，再查管理通道（445/135）。这两项不通就推不了装。
            var (smb, rpc, channelError) = await Task.Run(
                () => RemoteDeployService.CheckChannels(host));

            string report = RemoteDeployService.Advise(info);
            if (channelError is not null)
            {
                report += $"\n\n管理通道检查：{channelError}。\n"
                        + "推装需要这两个端口；如果只想要对方手动安装，可以跳过。";
                ShowDeployResult(report, isError: true);
                return;
            }

            bool canDeploy = RemoteDeployService.CanDeploy(info);
            report += $"\n\n管理通道：445 和 135 都通，可以远程部署。\n"
                    + (canDeploy
                        ? "点「部署并启动」，把被控端推过去并注册成服务。"
                        : "对方系统不满足部署条件。");
            ShowDeployResult(report, isError: !canDeploy);

            // 探测通过才放开部署按钮，避免用户在没探测的情况下乱点。
            DeployRun.IsEnabled = canDeploy;
        }
        catch (Exception ex)
        {
            ShowDeployResult($"探测出错：{ex.GetType().Name}：{ex.Message}", isError: true);
        }
        finally
        {
            DeployProbe.IsEnabled = true;
            // 探测完就把密码清掉，别留在界面里。
            DeployPassword.Clear();
        }
    }

    /// <summary>
    /// 执行部署：把被控端推过去、注册服务、启动。
    /// 只在「探测通过」后可用——由 DeployProbe 控制 IsEnabled。
    /// </summary>
    private async void DeployRun_Click(object sender, RoutedEventArgs e)
    {
        if (DeployHost is null || DeployUser is null || DeployPassword is null) return;

        string host = DeployHost.Text.Trim();
        string user = DeployUser.Text.Trim();
        string password = DeployPassword.Password;

        if (host.Length == 0 || user.Length == 0 || password.Length == 0)
        {
            ShowDeployResult("请先填完整的地址、账号和密码，再探测一次。", isError: true);
            DeployRun.IsEnabled = false;
            return;
        }

        // 端口和访问密码复用共享页的设置：部署过去的被控端
        // 和本机共享用同一套参数，用户不用设两遍。
        int port = int.TryParse(SharePort.Text, out int p) && p is > 0 and <= 65535
            ? p : SharingService.DefaultPort;
        string accessPassword = SharePassword.Password;
        bool viewOnly = ShareViewOnly.IsChecked == true;

        DeployProbe.IsEnabled = false;
        DeployRun.IsEnabled = false;
        ShowDeployResult("正在部署，最长等 2 分钟……", isError: false);

        try
        {
            var progress = new Progress<RemoteDeployService.DeployStep>(step =>
                ShowDeployResult(
                    $"{(step.Ok ? "✓" : "✗")} {step.Title}\n{step.Detail}",
                    isError: !step.Ok));

            var steps = await Task.Run(() => RemoteDeployService.Deploy(
                host, user, password, port, accessPassword, viewOnly,
                step => ((IProgress<RemoteDeployService.DeployStep>)progress).Report(step)));

            bool allOk = steps.Count > 0 && steps.All(s => s.Ok);
            if (allOk)
            {
                ShowDeployResult(
                    $"部署完成。对方现在监听 {host}:{port}，\n"
                    + "在顶部地址栏输入这个地址就能连上去。",
                    isError: false);
            }
            else
            {
                var failed = steps.FirstOrDefault(s => !s.Ok);
                ShowDeployResult(
                    $"部署中止：{failed?.Title}\n{failed?.Detail}\n\n"
                    + "已完成的步骤不会回滚，重试时会先删掉旧服务再装。",
                    isError: true);
            }
        }
        catch (Exception ex)
        {
            ShowDeployResult($"部署出错：{ex.GetType().Name}：{ex.Message}", isError: true);
        }
        finally
        {
            DeployProbe.IsEnabled = true;
            // 密码用完就清，别留在界面里。
            DeployPassword.Clear();
        }
    }

    /// <summary>
    /// 导出绿色版：选个目录，把被控端 + 启动脚本 + 说明放进去。
    /// 对方拷走双击就能用，不需要装。
    /// </summary>
    private void ShareExport_Click(object sender, RoutedEventArgs e)
    {
        // 用系统文件夹选择框。原生对话框在 .NET 11 的 WPF 里可直接用，
        // 项目和 NativeFileDialog 保持一致风格。
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择绿色版导出目录",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;

        // 把共享页上填的密码一起带过去。不传的话导出的是「无密码开放」，
        // 而用户在界面上明明设了密码——两者不一致会让人误判安全状态。
        // 端口也用当前填的值，不要写死 5900。
        int exportPort = int.TryParse(SharePort.Text, out int ep) && ep is > 0 and <= 65535
            ? ep : 5900;
        string? error = SharingService.ExportPortable(
            dialog.FolderName, exportPort, SharePassword.Password);
        if (error is not null)
        {
            ShareNotice.Text = error;
            ShareNotice.Foreground = (Brush)FindResource("ErrBrush");
            return;
        }

        ShareNotice.Text = $"绿色版已导出到：\n{dialog.FolderName}\n\n"
                         + "对方拷走整个文件夹，双击「启动共享.bat」就能被连接。";
        ShareNotice.Foreground = (Brush)FindResource("OkBrush");
    }

    private void ShowDeployResult(string text, bool isError)
    {
        if (DeployResultPanel is null || DeployResult is null) return;
        DeployResultPanel.Visibility = Visibility.Visible;
        DeployResult.Text = text;
        DeployResult.Foreground = (Brush)FindResource(isError ? "ErrBrush" : "OkBrush");
    }

    /// <summary>
    /// 打开录像回放窗口。文件损坏时给出可读的提示，
    /// 不能把 InvalidDataException 直接摔到用户脸上。
    /// </summary>
    private void OpenReplay_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "打开会话录像",
            Filter = "TuPigVNC 会话录像 (*.tvnc)|*.tvnc|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var replay = new ReplayWindow(dialog.FileName);
            // ReplayWindow.OnClosed 自己负责停定时器、退订、释放 player，
            // 不需要外面再挂空的 Closed 处理器。
            replay.Show();
        }
        catch (InvalidDataException ex)
        {
            MessageBox.Show(this,
                $"这个文件不是有效的 TuPigVNC 录像：\n\n{ex.Message}",
                "无法回放", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"打开录像失败：\n\n{ex.GetType().Name}：{ex.Message}",
                "无法回放", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /* 展开/收起浮层后都要重算窗口尺寸：浮层变高就撑高窗口，
       浮层收起就缩回去。两条路径最终都走同一个自适应逻辑——
       不是漏写，是「按内容撑到最小」本来就不区分方向。 */
    private void GrowForOverlay() => QueueWindowFit();
    private void ShrinkAfterOverlay() => QueueWindowFit();

    private bool _fitPending;

    /// <summary>
    /// 正在重排更新说明页。换文档会触发 <c>ReleaseNotes.SizeChanged</c>，
    /// 而 SizeChanged 处理函数里又要重排——必须挡住重入，否则死循环。
    /// </summary>
    private bool _repaginating;

    private Rect _lastWorkArea;
    /* 首开宽度只收一次：收成实测最小宽度；之后用户手动拉宽不强行收回。 */
    private bool _initialWidthApplied;

    private void QueueWindowFit()
    {
        if (!IsLoaded || _fitPending) return;
        _fitPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _fitPending = false;
            // 换文档后 WPF 的测量是异步的，先强制跑一轮布局，
            // 否则 AdaptWindowHeight 量到的还是上一页的高度。
            UpdateLayout();
            AdaptWindowHeight();
        }));
    }

    private void QueueWindowFitIfWorkAreaChanged()
    {
        if (IsLoaded && GetWindowWorkArea() != _lastWorkArea) QueueWindowFit();
    }

    private Rect GetWindowWorkArea()
    {
        var source = PresentationSource.FromVisual(this);
        if (source is System.Windows.Interop.HwndSource { CompositionTarget: { } target } hwnd)
        {
            IntPtr monitor = MonitorFromWindow(hwnd.Handle, 2); // 离窗口最近的屏幕
            var info = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>(), Device = "" };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var scale = target.TransformFromDevice;
                return new Rect(scale.Transform(new Point(info.Work.Left, info.Work.Top)),
                    scale.Transform(new Point(info.Work.Right, info.Work.Bottom)));
            }
        }
        return SystemParameters.WorkArea;
    }

    /// <summary>
    /// 窗口能装下全部内容的最窄宽度（DIP）。两段取大：
    ///   1. 三栏并排的结构下界：左导航 112 + 中间至少 220 + 右侧详情 176 + 外框；
    ///   2. 必须单行显示的行——标题栏品牌与窗口按钮、状态栏记录数与连接状态、
    ///      地址栏输入框与连接按钮——的自然宽度。
    /// 前者由 XAML 定稿决定，后者用真实控件量（无限宽测量 = 不换行时想要的宽度）。
    /// 少一个物理像素，这些并排元素就会互相压住或裁切。
    /// 注意：记录页的标题行不能拿来当宽度下界——它只排在中间列里，
    /// 中间列本身已有 220 的最小宽度，标题放不下时文字自己换行。
    /// </summary>
    private double MeasureMinWindowWidth()
    {
        double frame = WindowFrame.BorderThickness.Left + WindowFrame.BorderThickness.Right;
        double structural = frame;
        foreach (ColumnDefinition column in MainArea.ColumnDefinitions)
            structural += column.Width.IsAbsolute ? column.Width.Value : column.MinWidth;

        double Natural(FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible) return 0;
            element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double width = element.DesiredSize.Width;
            element.InvalidateMeasure();
            return width;
        }

        // 横跨整宽的行：自然宽直接就是窗口宽下界。
        foreach (FrameworkElement row in new FrameworkElement[] { TitleBarRow, AddressRow, StatusBarRow })
            structural = Math.Max(structural, Natural(row) + frame);

        return Math.Ceiling(structural);
    }

    private void AdaptWindowHeight()
    {
        if (!IsLoaded || WindowState != WindowState.Normal || MainArea.ActualWidth <= 0) return;
        double minWidth = MeasureMinWindowWidth();
        if (minWidth > 0)
        {
            MinWidth = minWidth;
            if (!_initialWidthApplied)
            {
                _initialWidthApplied = true;
                // 首开直接收成能装下全部内容的最窄宽度：不留大块空白，也不靠裁切。
                // 之后用户手动拉宽就不再把窗口收回来。
                if (!double.IsNaN(Left) && ActualWidth > minWidth)
                    Left += (ActualWidth - minWidth) / 2;
                Width = minWidth;
            }
        }
        double innerWidth = MainArea.ActualWidth;
        double Measure(FrameworkElement element, double width)
        {
            if (element.Visibility == Visibility.Collapsed) return 0;
            // 必须先 InvalidateMeasure 再 Measure：
            // Measure() 只在「测量脏」时才重新算，DesiredSize 是上次的缓存。
            // 之前把 Invalidate 放在后面，本次调用拿到的永远是上一轮的值
            // ——换文档后窗口高度缩不回去（实测翻回第 1 页仍是 681）。
            element.InvalidateMeasure();
            // Measure 的宽度是控件所在的整个格子，WPF 会自己扣外边距。
            element.Measure(new Size(Math.Max(0, width), double.PositiveInfinity));
            return element.DesiredSize.Height;
        }

        double navWidth = MainArea.ColumnDefinitions[0].ActualWidth;
        double inspectorWidth = MainArea.ColumnDefinitions[2].ActualWidth;
        double frame = WindowFrame.BorderThickness.Top + WindowFrame.BorderThickness.Bottom;
        double chrome = frame + Measure(TitleBarRow, innerWidth) + Measure(AddressBarRow, innerWidth)
            + Measure(NoticePanel, innerWidth) + Measure(StatusBarRow, innerWidth);
        _lastWorkArea = GetWindowWorkArea();
        double limit = Math.Min(MaxHeight, _lastWorkArea.Height);
        double navigation = Measure(NavColumn, navWidth);
        double content = _page switch
        {
            "settings" => Measure(SettingsPage, innerWidth - navWidth),
            "share" => Measure(SharePage, innerWidth - navWidth),
            "about" => Measure(AboutPage, innerWidth - navWidth),
            _ => Measure(Inspector, inspectorWidth),
        };
        // 记录页（recent/all）中间栏只有 3 条记录，高度远小于左导航/右详情。
        // 按 Max(navigation, content) 收窗口的话，中间栏 RecordsPage 会
        // 被主区第 3 行（*）拉到和导航一样高——分页器下面留一大块死白
        // （用户截图 2026-12-10）。记录页改按「中间栏真实内容高度」收。
        //
        // 关键：不能拿 RecordsPage.ActualHeight 当内容高——它在主区里被
        // 拉伸到「父容器分给它的全部高度」，窗口多高它就多高，拿它算
        // 新窗口高=老窗口高，高度永远不动（自我锁死）。
        // 要的是「内容摊开时真正需要的高度」：给一个无限高的空间单独
        // 量一遍，取它自己报告的 DesiredSize。这和上面 Measure() 是
        // 同一套做法。
        double pageContent = content;
        if (_page is "recent" or "all")
        {
            // 宽度要扣掉左导航和右详情两栏，才是中间栏的真实可用宽度；
            // 不扣右栏 176 会量得偏宽，记录名换行少一行、窗口收小后挤到列表。
            // DesiredSize 已含 Margin，不再手动加——之前重复加了
            // Top 15 + Bottom 4，窗口虚高 19 DIP，中栏/右栏底部空出一截
            // （用户截图红框 2026-12-10）。
            double recordsHeight = Measure(RecordsPage, innerWidth - navWidth - inspectorWidth);
            pageContent = Math.Max(navigation, Math.Max(recordsHeight, content));
            // content 在记录页就是 Inspector 的测量高度；三个取最大，
            // 左导航、右详情都不裁，中间栏也不再吃多余高度。
        }
        // 记录列表不能按无限高度测量：最小空间由导航和详情决定。
        double fitted = Math.Min(limit, Math.Ceiling(chrome + pageContent));
        // MinHeight 必须先放开再设 Height：MinHeight 只增不减的话，
        // 翻到长页把 MinHeight 撑到 681 后，翻回短页想缩到 401 会被
        // MinHeight 挡住（实测窗口停在 681 缩不回去）。
        // 先清成 0，设完 Height 再按新值收紧。
        MinHeight = 0;
        if (Math.Abs(fitted - Height) > 0.5) Height = fitted;
        MinHeight = fitted;
        if (Top + fitted > _lastWorkArea.Bottom)
            Top = Math.Max(_lastWorkArea.Top, _lastWorkArea.Bottom - fitted);
    }
    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 提示文字在输入框内，不额外占一行（对照定稿 .search 占位符）。
        if (SearchPlaceholder is not null)
            SearchPlaceholder.Visibility = SearchInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (HistoryList is not null) RefreshHistory();
    }
    /// <summary>
    /// 把更新说明按「真实可用高度」排页，再渲染当前页。
    /// 先把所有块渲染进一个离屏文档量出各自高度，再按页高累计切页——
    /// 长说明不会把下载区挤走，也不会出现滚动条。
    /// 页高 = 关于页可用高度 - 固定头部 - 下载区 - 分页器。
    /// </summary>
    private void RenderReleasePage()
    {
        if (ReleaseNotes is null || _releaseBlocks.Count == 0) return;

        // 排页依赖真实布局；还没量过就先渲染全部块，等布局稳定后
        // ReleaseNotes.SizeChanged 再重排（见构造函数接线）。
        double pageHeight = ReleasePageHeight;
        if (pageHeight <= 0)
        {
            _releasePages = new[] { _releaseBlocks.ToList() };
            _releasePage = 0;
            RenderReleaseDocument(_releaseBlocks);
            return;
        }

        _releasePages = PaginateReleaseBlocks(_releaseBlocks, pageHeight);
        _releasePage = Math.Clamp(_releasePage, 0, _releasePages.Count - 1);
        RenderReleaseDocument(_releasePages[_releasePage]);
        UpdateReleasePager();
    }

    /// <summary>
    /// 更新说明单页最高 220 DIP（约 9 行）。超出的部分走分页器翻页，
    /// 窗口高度不再被长说明撑爆；内容一条不丢、不裁剪、不出滚动条。
    /// </summary>
    private const double MaxReleaseNotesHeight = 220;

    /// <summary>
    /// 更新说明可用的高度（DIP）；布局还没准备好时返回 0。
    ///
    /// 必须按「窗口最高能长到多少」倒算。之前拿 <c>AboutPage.ActualHeight</c>
    /// 倒算是错的：AboutPage 是 Grid 第 2 行的 StackPanel，ActualHeight 是
    /// 窗口给多高就有多高，而窗口高度又由分页结果决定——拿它当输入会永远差
    /// 最后一行，一页明明放得下也切成 2/2 页，窗口再被这一页撑出一片空白。
    /// 头部（品牌行 / 链接 / 版本块）改用无限高度独立测量，和当前窗口高度无关。
    /// </summary>
    private double ReleasePageHeight
    {
        get
        {
            if (AboutPage is null || ReleaseNotesPanel is null) return 0;

            double contentWidth = AboutPage.ActualWidth > 0 ? AboutPage.ActualWidth : 400;
            double Natural(FrameworkElement element)
            {
                if (element.Visibility == Visibility.Collapsed) return 0;
                element.Measure(new Size(contentWidth, double.PositiveInfinity));
                double height = element.DesiredSize.Height;
                element.InvalidateMeasure();
                return height;
            }

            // 关于页里除更新说明面板之外的固定高度：品牌行、链接行、说明、
            // 版本块标题、检查更新按钮、提示文字。两部分都用无限高度量，差值即头部。
            double header = Math.Max(0, Natural(AboutPage) - Natural(ReleaseNotesPanel));
            if (header <= 0) return 0; // 布局还没就绪，先按一页渲染

            double frame = WindowFrame.BorderThickness.Top + WindowFrame.BorderThickness.Bottom;
            double chrome = frame + TitleBarRow.ActualHeight + AddressBarRow.ActualHeight
                + (NoticePanel.Visibility == Visibility.Visible ? NoticePanel.ActualHeight : 0)
                + StatusBarRow.ActualHeight;
            double download = DownloadArea.Visibility == Visibility.Visible ? DownloadArea.ActualHeight : 0;
            // 分页器高度必须用固定值，不能读 ActualHeight：
            // 首屏时控件还没渲染，ActualHeight 是 0；翻过页之后变成 17。
            // 同一个内容算出两个不同页高，翻回第 1 页窗口高度就回不去
            // （实测 401 → 681）。用布局里写死的数值，两边一致。
            const double ReleasePagerHeight = 17; // 对应 XAML 里分页器的行高
            double pager = ReleasePager.Visibility == Visibility.Visible ? ReleasePagerHeight : 0;
            double limit = Math.Min(MaxHeight, GetWindowWorkArea().Height);
            double available = limit - chrome - AboutPage.Margin.Top - AboutPage.Margin.Bottom
                - header - download - pager;
            // 封顶 220 DIP：可用空间再大，一页也只装这么多，剩下的翻页看。
            // 不封顶的话 15 条更新说明 1 页全塞、窗口被撑满半屏（用户截图
            // 2026-12-10，实测关于页撑到 889 DIP）。
            return Math.Min(MaxReleaseNotesHeight, Math.Max(120, available));
        }
    }

    /// <summary>
    /// 把块列表按高度切成页；单块超高时独占一页（宁可一页少放，不拆段落）。
    /// 高度用 FormattedText 独立测量：不依赖控件是否已加入视觉树，
    /// 否则离屏 RichTextBox 的 DesiredSize 会一直是 0。
    /// </summary>
    private List<List<MarkdownBlock>> PaginateReleaseBlocks(IReadOnlyList<MarkdownBlock> blocks, double pageHeight)
    {
        var pages = new List<List<MarkdownBlock>>();
        var current = new List<MarkdownBlock>();
        double used = 0;

        double wrapWidth = Math.Max(160, ReleaseNotes.ActualWidth > 0 ? ReleaseNotes.ActualWidth : 400);
        double dpi = VisualTreeHelper.GetDpi(ReleaseNotes).PixelsPerDip;
        var typeface = new Typeface(ReleaseNotes.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        double MeasureBlock(MarkdownBlock block, bool bold, double fontSize)
        {
            // 去掉行内标记后按纯文本量高度：粗体和链接只影响字重，
            // 行高一致，误差在一行以内，足够排页。
            string plain = System.Text.RegularExpressions.Regex.Replace(block.Text, @"\*\*|\[|\]\([^)]*\)", "");
            var text = new FormattedText(plain, System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(typeface.FontFamily, FontStyles.Normal,
                    bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
                fontSize, ReleaseNotes.Foreground, dpi)
            {
                MaxTextWidth = wrapWidth,
                Trimming = TextTrimming.None,
            };
            // 段落下边距 + 列表缩进占的额外高度。
            double extra = block.Kind == MarkdownBlockKind.Bullet ? 3 + 12 : 8;
            return text.Height + extra;
        }

        foreach (MarkdownBlock block in blocks)
        {
            double height = MeasureBlock(block,
                block.Kind == MarkdownBlockKind.Heading,
                block.Kind == MarkdownBlockKind.Heading ? 13.5 : ReleaseNotes.FontSize);

            if (current.Count > 0 && used + height > pageHeight)
            {
                pages.Add(current);
                current = new List<MarkdownBlock>();
                used = 0;
            }
            current.Add(block);
            used += height;
        }
        if (current.Count > 0) pages.Add(current);
        if (pages.Count == 0) pages.Add(new List<MarkdownBlock>());
        return pages;
    }

    /// <summary>把一组块渲染成 FlowDocument（不赋值，供排版探测和最终显示复用）。</summary>
    private FlowDocument BuildReleaseDocument(IEnumerable<MarkdownBlock> blocks)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = ReleaseNotes.FontFamily,
            FontSize = ReleaseNotes.FontSize,
            Foreground = ReleaseNotes.Foreground,
        };
        doc.SetValue(Block.MarginProperty, new Thickness(0));
        foreach (MarkdownBlock block in blocks)
        {
            var para = new Paragraph { Margin = new Thickness(0, 0, 0, block.Kind == MarkdownBlockKind.Bullet ? 3 : 8) };
            switch (block.Kind)
            {
                case MarkdownBlockKind.Heading:
                    para.FontWeight = FontWeights.SemiBold;
                    para.FontSize = 13.5;
                    para.Margin = new Thickness(0, 6, 0, 5);
                    AppendInline(para, block.Text);
                    break;
                case MarkdownBlockKind.Bullet:
                    para.TextIndent = -12;
                    para.Margin = new Thickness(12, 0, 0, 3);
                    para.Inlines.Add(new Run("• ") { Foreground = (Brush)FindResource("Text3Brush") });
                    AppendInline(para, block.Text);
                    break;
                default:
                    AppendInline(para, block.Text);
                    break;
            }
            doc.Blocks.Add(para);
        }
        return doc;
    }

    private void RenderReleaseDocument(IReadOnlyList<MarkdownBlock> blocks)
    {
        ReleaseNotes.Document = BuildReleaseDocument(blocks);
        // 换文档后必须让整条测量链失效。
        //
        // RichTextBox 换 Document 不会自动让父级重新测量：DesiredSize 还停在
        // 上一个文档的高度。实测翻回短页（8 个块）窗口仍是 681（长页的高度），
        // 比长页还高——因为 RichTextBox 记住了上一次的渲染尺寸。
        // 三层都失效，再强制同步布局，拿到新文档的真实高度。
        ReleaseNotes.InvalidateMeasure();
        ReleaseNotesPanel.InvalidateMeasure();
        AboutPage.InvalidateMeasure();
        AboutPage.UpdateLayout();
    }

    private void UpdateReleasePager()
    {
        if (ReleasePager is null) return;
        int pageCount = _releasePages.Count;
        ReleasePager.Visibility = pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        ReleasePageInfo.Text = pageCount > 1 ? $"{_releasePage + 1} / {pageCount}" : "";
        ReleasePrev.IsEnabled = _releasePage > 0;
        ReleaseNext.IsEnabled = _releasePage < pageCount - 1;
    }

    /// <summary>
    /// 可用空间变化（窗口缩放、下载区展开/收起）后重排页。
    /// 按块序号恢复阅读位置：重排后仍显示用户正在看的那一块。
    /// </summary>
    /// <summary>
    /// 带重入保护的重排入口。
    ///
    /// <para>
    /// 为什么必须挡重入：<see cref="RepaginateRelease"/> 里
    /// <c>RenderReleaseDocument</c> 换文档会改变控件尺寸，又同步触发
    /// <c>SizeChanged</c> 回到这里。不挡住就是
    /// RepaginateRelease → SizeChanged → RepaginateRelease 转圈。
    /// 现在虽然靠「高度最终收敛」侥幸没死循环，但重入发生时
    /// <c>_releasePage</c> 可能正处于改到一半的中间态，页码会算错。
    /// </para>
    /// <para>
    /// 抽成方法而不是内联 lambda，一是两条订阅共用一套逻辑，二是
    /// 测试能直接打这个入口验证守卫（WPF 的 SizeChangedEventArgs
    /// 构造函数是 internal，测试没法凭空造事件）。
    /// </para>
    /// </summary>
    /// <param name="refitWindow">
    /// 重排后要不要按新页高重收窗口。<c>ReleaseNotes</c> 触发时要
    /// （换文档后高度变了）；<c>DownloadArea</c> 触发时不要（它自己
    /// 就是收窗口的结果，再收一次是二次测量）。
    /// </param>
    private void RepaginateReleaseGuarded(bool refitWindow)
    {
        if (_repaginating) return;
        _repaginating = true;
        try { RepaginateRelease(); }
        finally { _repaginating = false; }
        if (refitWindow) QueueWindowFit();
    }

    private void RepaginateRelease()
    {
        if (_releaseBlocks.Count == 0) return;
        // 记住当前页第一块的全局序号。
        int offset = 0;
        for (int i = 0; i < _releasePage && i < _releasePages.Count; i++) offset += _releasePages[i].Count;
        double pageHeight = ReleasePageHeight;
        if (pageHeight <= 0) return;

        var pages = PaginateReleaseBlocks(_releaseBlocks, pageHeight);
        _releasePages = pages;
        int target = 0, seen = 0;
        for (int i = 0; i < pages.Count; i++)
        {
            if (seen + pages[i].Count > offset) { target = i; break; }
            seen += pages[i].Count;
            target = i;
        }
        _releasePage = Math.Clamp(target, 0, pages.Count - 1);
        RenderReleaseDocument(pages[_releasePage]);
        UpdateReleasePager();
    }

    private void ReleasePrev_Click(object sender, RoutedEventArgs e)
    {
        if (_releasePage <= 0) return;
        _releasePage--;
        RenderReleaseDocument(_releasePages[_releasePage]);
        UpdateReleasePager();
        // 每页内容高度不同：第 2 页比第 1 页高时，不重算窗口高度就会
        // 把底部挤出窗口（分页器看着像消失、上一页点不到）；比它矮时
        // 底部留一大块空白。翻页后按新页内容重收窗口。
        //
        // 必须先让 AboutPage 失效：AdaptWindowHeight 量的是 DesiredSize，
        // 而换文档后 WPF 还没重新测量，拿到的还是上一页的高度
        // （实测翻回第 1 页仍停在 681，缩不回去）。
        AboutPage.InvalidateMeasure();
        QueueWindowFit();
    }

    private void ReleaseNext_Click(object sender, RoutedEventArgs e)
    {
        if (_releasePage >= _releasePages.Count - 1) return;
        _releasePage++;
        RenderReleaseDocument(_releasePages[_releasePage]);
        UpdateReleasePager();
        // 同上：翻页后按当前页内容重算窗口高度，保证贴合、不裁切。
        AboutPage.InvalidateMeasure();
        QueueWindowFit();
    }

    /// <summary>
    /// 把一段带行内 Markdown 的文本追加到段落：
    ///   · <c>**粗体**</c> → 加粗的 Run
    ///   · <c>[文字](url)</c> → 可点击的 Hyperlink
    ///   · 裸 http(s) URL → 自动变成可点链接（GitHub 的 compare 链接就是裸的）
    /// 其余原样作为 Run。逐段扫描，任一标记找不到配对就整段当普通文本，
    /// 绝不因残缺标记死循环。
    /// </summary>
    private void AppendInline(Paragraph para, string text, bool bold = false)
    {
        var weight = bold ? FontWeights.SemiBold : FontWeights.Normal;
        int i = 0;
        while (i < text.Length)
        {
            int boldStart = text.IndexOf("**", i, StringComparison.Ordinal);
            int linkStart = text.IndexOf('[', i);
            int urlStart = FindUrlStart(text, i);

            // 取三个候选里最靠前的那个
            int next = text.Length;
            if (boldStart >= 0) next = Math.Min(next, boldStart);
            if (linkStart >= 0) next = Math.Min(next, linkStart);
            if (urlStart >= 0) next = Math.Min(next, urlStart);

            // 标记前的普通文本
            if (next > i)
            {
                para.Inlines.Add(new Run(text[i..next]) { FontWeight = weight });
                i = next;
                continue;
            }

            // 当前位置命中粗体
            if (boldStart == i)
            {
                int boldEnd = text.IndexOf("**", boldStart + 2, StringComparison.Ordinal);
                if (boldEnd > boldStart)
                {
                    string inner = text[(boldStart + 2)..boldEnd];
                    // 粗体里若还套了链接（**见 [日志](url)**），必须解析里面的
                    // 链接，不能整段当纯文字——否则原样显示 "[日志](url)"。
                    if (inner.Contains('['))
                        AppendInline(para, inner, bold: true);
                    else
                        para.Inlines.Add(new Run(inner) { FontWeight = FontWeights.SemiBold });
                    i = boldEnd + 2;
                    continue;
                }
            }

            // 当前位置命中 [文字](url)
            if (linkStart == i)
            {
                int textEnd = text.IndexOf(']', linkStart + 1);
                if (textEnd > linkStart && textEnd + 1 < text.Length && text[textEnd + 1] == '(')
                {
                    int urlEnd = text.IndexOf(')', textEnd + 2);
                    if (urlEnd > textEnd)
                    {
                        string label = text[(linkStart + 1)..textEnd];
                        string url = text[(textEnd + 2)..urlEnd];
                        para.Inlines.Add(MakeHyperlink(label, url, weight));
                        i = urlEnd + 1;
                        continue;
                    }
                }
            }

            // 当前位置命中裸 URL
            if (urlStart == i)
            {
                int urlEnd = i;
                while (urlEnd < text.Length && !char.IsWhiteSpace(text[urlEnd]) && text[urlEnd] != ')' && text[urlEnd] != ']')
                    urlEnd++;
                string url = text[i..urlEnd];
                para.Inlines.Add(MakeHyperlink(url, url, weight));
                i = urlEnd;
                continue;
            }

            // 兜底：当前字符无法识别，作为一个普通字符跳过，保证前进。
            para.Inlines.Add(new Run(text[i].ToString()) { FontWeight = weight });
            i++;
        }
    }

    /// <summary>从 from 开始找第一个 http(s) URL 的起点，找不到返回 -1。</summary>
    private static int FindUrlStart(string text, int from)
    {
        int https = text.IndexOf("https://", from, StringComparison.OrdinalIgnoreCase);
        int http = text.IndexOf("http://", from, StringComparison.OrdinalIgnoreCase);
        if (https < 0) return http;
        if (http < 0) return https;
        return Math.Min(https, http);
    }

    private Hyperlink MakeHyperlink(string label, string url, FontWeight weight)
    {
        var link = new Hyperlink(new Run(label) { FontWeight = weight })
        {
            Foreground = (Brush)FindResource("AccentBrush"),
            TextDecorations = TextDecorations.Underline,
            ToolTip = url,
            Cursor = Cursors.Hand,
            // 只读 RichTextBox 要 IsDocumentEnabled=True 才响应链接；
            // 配 NavigateUri + RequestNavigate 是标准做法（Click 在只读框里不触发）。
            NavigateUri = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null,
        };
        link.RequestNavigate += (_, e) =>
        {
            e.Handled = true;   // 阻止默认导航（RichTextBox 没有浏览器，会报错）
            OpenUrlSafe(e.Uri.AbsoluteUri);
        };
        return link;
    }

    /// <summary>用系统默认浏览器打开 URL，失败时静默（不弹错误框打断阅读）。</summary>
    private static void OpenUrlSafe(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
                {
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
            // 打不开就算了，别让一个链接把应用搞崩。
        }
    }

    /* 记录列表分页：按可用高度算每页几条，不用滚动条（明确不要）。
       每页条数只在窗口尺寸变化时重算，翻页用缓存——避免渲染状态影响分页。 */
    private const double DefaultRecordItemHeight = 56;
    private const int MinHistoryPageSize = 3;

    /* 中间栏一屏最多摆 3 条（2026-12-10 定：上限 3，显示也 3），
       其余靠分页器收纳。
       为什么不干脆去掉高度计算：窗口被拉矮时 3 条也会撑出可视区，
       列表底边裁切、最后一条点不到。所以取「按高度算出来的值」和 3
       的较小者——高窗口封顶 3 条，矮窗口自动减到放得下为止。
       ComputeHistoryPageSize 的下限也是 3（MinHistoryPageSize），
       所以上限=3 时每页恒为 3 条。 */
    private const int MaxHistoryPageSize = 3;

    /* 「最近连接」页数据池上限（2026-12-10 定：上限是 3，显示也最多 3——
       与 MaxHistoryPageSize 一致）。分页按 3 条一页，10 条历史里剩下的
       在「全部记录」页看。 */
    private const int MaxRecentEntries = 3;

    private int _historyPage;
    private int _historyPageSize = MaxHistoryPageSize;

    private void RefreshHistory()
    {
        string query = SearchInput.Text.Trim();
        IEnumerable<HistoryEntry> entries = _history.Entries.OrderByDescending(entry => entry.LastUsed);
        if (_page == "recent") entries = entries.Take(MaxRecentEntries);
        var matched = entries.Where(entry => entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || entry.Host.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        // 按可用高度算每页几条：条目全部要能完整显示，不靠滚动条。
        // 只在「窗口尺寸变化」时更新每页条数（见 UpdateHistoryPageSize），
        // 翻页时用缓存值——否则列表渲染状态变化会让同一份数据跳条。
        int perPage = _historyPageSize;
        int pageCount = Math.Max(1, (matched.Count + perPage - 1) / perPage);
        _historyPage = Math.Clamp(_historyPage, 0, pageCount - 1);
        var visible = matched.Skip(_historyPage * perPage).Take(perPage).ToList();

        // 必须先置位再动 ItemsSource：赋值会同步触发
        // History_SelectionChanged，那里靠这个标志跳过「用户主动选择」
        // 那条分支。
        //
        // 为什么用 try/finally：这三行里任何一行抛异常（数据源绑定失败、
        // 样式里抛、ItemsSource 集合本身有问题），裸赋值会让 _refreshing
        // 永远停在 true。之后 History_SelectionChanged 每次都直接 return，
        // 用户点任何记录都没反应，而且只能重启窗口才好——不是「偶发」，
        // 是一次异常就永久失效。finally 保证标志一定被清掉。
        _refreshing = true;
        try
        {
            HistoryList.ItemsSource = visible;
            if (_selected is null || !visible.Contains(_selected)) _selected = visible.FirstOrDefault();
            HistoryList.SelectedItem = _selected;
        }
        finally
        {
            _refreshing = false;
        }
        ListTitle.Text = _page == "all" ? "全部记录" : "最近连接";
        VisibleCount.Text = $"{_historyPage * perPage + (visible.Count > 0 ? 1 : 0)}–{_historyPage * perPage + visible.Count} / {matched.Count}";
        RecordTotal.Text = $"{_history.Entries.Count} 条连接记录";
        EmptyRecords.Visibility = matched.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryList.Visibility = matched.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyRecords.Text = query.Length > 0 ? "没有匹配的记录。\n换个名称或地址试试。" : "还没有连接记录。\n在顶部输入地址开始连接。";
        HistoryPager.Visibility = pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        HistoryPageInfo.Text = pageCount > 1 ? $"{_historyPage + 1} / {pageCount}" : "";
        HistoryPrev.IsEnabled = _historyPage > 0;
        HistoryNext.IsEnabled = _historyPage < pageCount - 1;
        RefreshDetail();
    }

    /// <summary>
    /// 按列表可用高度算每页摆几条。
    ///
    /// 抽成纯函数是为了能直接测边界——真实窗口受「自适应高度」影响，
    /// 测试里窗口设多大都会被 QueueWindowFit 压回来，测不到上限那一段。
    ///
    /// 规则：能摆几条摆几条，但不超过 <see cref="MaxHistoryPageSize"/>
    /// （要求的「最多四个，其余收纳」），也不少于
    /// <see cref="MinHistoryPageSize"/>（再矮也得让用户翻得了页）。
    /// </summary>
    internal static int ComputeHistoryPageSize(double listHeight, double itemHeight)
    {
        if (listHeight <= 0 || itemHeight <= 0) return MinHistoryPageSize;

        int fit = (int)Math.Floor(listHeight / itemHeight);
        return Math.Min(MaxHistoryPageSize, Math.Max(MinHistoryPageSize, fit));
    }

    private void UpdateHistoryPageSize()
    {
        if (HistoryList is null) return;

        // 不能用 HistoryList.ActualHeight：列表的行高是 Auto（按内容收缩），
        // 它的实际高度就是「已经摆了几条」——拿它算每页条数会形成
        // 「条数 → 高度 → 条数」的自反馈，窗口拉高也永远只有 3 条。
        //
        // 要用的是**父容器给的可用空间**：RecordsPage 的剩余高度减去
        // 表头、搜索框、分页器这些固定行。这才是「能摆下几条」的真问题。
        double listHeight = HistoryListHostHeight();
        if (listHeight <= 0) return;

        double itemHeight = DefaultRecordItemHeight;
        for (int i = 0; i < HistoryList.Items.Count; i++)
        {
            if (HistoryList.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem item &&
                item.ActualHeight > 0)
            {
                itemHeight = item.ActualHeight;
                break;
            }
        }
        _historyPageSize = ComputeHistoryPageSize(listHeight, itemHeight);
    }

    /// <summary>
    /// 列表可用的垂直空间：整个记录页高度减去表头、搜索框、分页器
    /// 和上下边距。列表行是 Auto 时只能这么算。
    /// </summary>
    private double HistoryListHostHeight()
    {
        if (RecordsPage is null) return 0;

        double total = RecordsPage.ActualHeight;
        if (total <= 0) return 0;

        // 扣掉 RecordsPage 里除列表外的三行（表头、搜索、分页器）。
        total -= RecordsHeader.ActualHeight;
        total -= SearchInput.ActualHeight + 10;         // 搜索行 Margin 0,0,0,10
        total -= HistoryPager.ActualHeight + 6;         // 分页器 Margin 0,6,2,0
        total -= RecordsPage.Margin.Top + RecordsPage.Margin.Bottom;
        return Math.Max(0, total);
    }

    private void HistoryPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_historyPage <= 0) return;
        _historyPage--;
        RefreshHistory();
    }

    /// <summary>当前搜索条件下匹配的记录数（和 RefreshHistory 的口径一致）。</summary>
    private int MatchedHistoryCount()
    {
        string query = SearchInput.Text.Trim();
        IEnumerable<HistoryEntry> entries = _history.Entries;
        if (_page == "recent") entries = entries.Take(MaxRecentEntries);
        return entries.Count(entry =>
            entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            entry.Host.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void HistoryNext_Click(object sender, RoutedEventArgs e)
    {
        // 先算总页数再翻，避免越界后 Clamp 把页码悄悄改回去。
        int pageCount = Math.Max(1, (MatchedHistoryCount() + _historyPageSize - 1) / _historyPageSize);
        if (_historyPage >= pageCount - 1) return;
        _historyPage++;
        RefreshHistory();
    }
    private void History_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing) return;
        var selected = HistoryList.SelectedItem as HistoryEntry;
        // 选择没真的变（例如重命名输入框抢焦点引起的伪 SelectionChanged）
        // 就不要刷新详情——RefreshDetail 会无条件收起重命名/删除面板，
        // 把用户刚点开的面板又关掉，表现就是「点了没反应」。
        if (ReferenceEquals(selected, _selected)) return;
        _selected = selected;
        if (!_connecting && _selected is not null) ServerInput.Text = _selected.Host;
        RefreshDetail(resetEditors: true);
    }
    private void RefreshDetail(bool resetEditors = false)
    {
        // 只有用户真的切换记录 / 点取消时才收起重命名、删除面板。
        // 布局变化（打开面板让窗口变高 → SizeChanged → RefreshHistory）
        // 也会走到这里，若无条件收起，就会把用户刚点开的面板又关掉，
        // 表现就是「点了没反应」。
        if (resetEditors) RenamePanel.Visibility = DeletePanel.Visibility = Visibility.Collapsed;
        DetailBody.Visibility = _selected is null ? Visibility.Collapsed : Visibility.Visible;
        DetailName.Text = _selected?.Name ?? "选择一条连接记录";
        DetailHost.Text = _selected?.Host ?? "在左侧选择记录，查看详情。";
        DetailTime.Text = _selected?.AgoText ?? "";
        DetailConnect.IsEnabled = !_connecting && _selected is not null;
        DetailStatus.Text = _selected is not null && HistoryStore.SameServer(_selected.Host, _connectedAddress) ? "已连接" :
            _connecting && _selected is not null && HistoryStore.SameServer(_selected.Host, ServerInput.Text.Trim()) ? "连接中" : "未连接";
    }
    private void History_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(HistoryList, source) is ListBoxItem)
            ConnectSelected();
    }
    private void History_KeyDown(object sender, KeyEventArgs e)
    { if (e.Key == Key.Enter) { e.Handled = true; ConnectSelected(); } }
    private void ConnectSelected()
    { if (!_connecting && _selected is not null) { ServerInput.Text = _selected.Host; _ = ConnectAsync(); } }
    private void DetailConnect_Click(object sender, RoutedEventArgs e) => ConnectSelected();
    private void Options_Click(object sender, RoutedEventArgs e) => NavSettings.IsChecked = true;
    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        DeletePanel.Visibility = Visibility.Collapsed;
        RenamePanel.Visibility = Visibility.Visible;
        RenameInput.Text = _selected.Name;
        RenameError.Text = "";
        RenameError.Visibility = Visibility.Collapsed;
        RenameInput.Focus();
        RenameInput.SelectAll();
    }
    private void RenameSave_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        string name = RenameInput.Text.Trim();
        if (name.Length == 0) { RenameError.Text = "名称不能为空。"; RenameError.Visibility = Visibility.Visible; RenameInput.Focus(); return; }
        string oldName = _selected.Name;
        _selected.Name = name;
        if (!SaveHistorySafe()) { _selected.Name = oldName; RenameError.Text = "保存失败，名称没有修改。"; RenameError.Visibility = Visibility.Visible; return; }
        // 保存成功必须收起重命名面板。RefreshHistory() 末尾调的是
        // RefreshDetail()（无参，resetEditors=false），它故意不收面板
        // （防止布局变化把刚打开的面板关掉）。此处是「保存完成」的
        // 明确动作，面板该收——否则用户点完保存看到面板还挂着，
        // 以为没保存成功。
        RenamePanel.Visibility = Visibility.Collapsed;
        // 顺手复位错误提示（对称于 Rename_Click 的重置），避免旧错误
        // 样式残留到下次打开面板。
        RenameError.Visibility = Visibility.Collapsed;
        RefreshHistory();
        Notice("名称已修改，只影响这条连接记录。");
    }
    private void RecordCancel_Click(object sender, RoutedEventArgs e) => RefreshDetail(resetEditors: true);
    private void Delete_Click(object sender, RoutedEventArgs e)
    { RenamePanel.Visibility = Visibility.Collapsed; DeletePanel.Visibility = Visibility.Visible; DeleteCancel.Focus(); }
    private async void DeleteConfirm_Click(object sender, RoutedEventArgs e)
    {
        // 兜底：同 AuthContinue_Click——async void 漏出去的异常会崩进程。
        // 删除的核心步骤（移除记录 + 保存）在 await 之前同步跑完，出错时
        // 记录已从内存列表移除但没落盘，所以提示里要说清「可能未保存」。
        //
        // 删除没有 response，不涉及原生线程挂死；但提示仍应按删除代次决定：
        // 旧删除晚到的异常不该弹给已经做过新操作的用户。
        int pendingDeleteGen = ReadDeleteGeneration();
        try
        {
            await DeleteConfirmCoreAsync();
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[history] 删除记录时出错：{ex.GetType().Name}: {ex.Message}");
            if (pendingDeleteGen != ReadDeleteGeneration()) return;
            ShowError("删除记录时出错了，请刷新后重试。");
        }
    }

    private async Task DeleteConfirmCoreAsync()
    {
        if (_selected is null) return;
        var removed = _selected;
        _history.Remove(removed);
        if (!SaveHistorySafe())
        {
            _selected = RestoreEntry(removed);
            RefreshHistory();
            Notice("删除未保存，记录已保留。");
            return;
        }
        _deleted = removed;
        _selected = null;
        // 本次删除的代次：下面 await 后台清密码会晚返回，用它判断结果是否
        // 仍属于最新一次删除——旧操作晚返回不能刷新撤销提示，否则会盖掉
        // 用户随后发起的另一次删除的结果。
        int deleteGen = NextDeleteGeneration();
        // 这次删除的操作序号：UI 线程取号，保证「发起顺序」。
        // 同时存进字段——撤销时要靠它**精确作废**这一次操作。
        long deleteSequence = CredentialStore.NextOperationSequence();
        _deletedSequence = deleteSequence;
        // 删除成功后的界面更新必须在等待清密码之前做完。
        //
        // 为什么：下面 await 后台清密码会让出 UI 线程（Forget 取跨进程锁，
        // 最多等 10 秒）。等待期间 DeletePanel 仍开着、界面可响应，用户可以
        // 再点「删除」打开另一个确认面板、或点开别的记录。如果这些界面
        // 更新放在 await 之后，晚返回时会把用户随后打开的确认面板无条件
        // 收掉——表现成「刚点开的面板自己关了」。所以面板收起、列表刷新
        // 都在这里一次做完；提示文案等清密码结果出来再定，但仍只在属于
        // 本次删除（deleteGen 最新）时更新。
        //
        // 顺序：先收起面板（_selected 已置 null，此时列表里的「下一条」
        // 还没有选中态，面板必须关掉，否则用户再点删除会没有二次确认地
        // 删掉下一条——数据丢失级风险）。
        DeletePanel.Visibility = Visibility.Collapsed;
        RefreshHistory();
        // 等待期间给个「正在清除」的中间提示；清完再改成最终提示。
        // 记下这次提示的版本号：等待期间用户可能重命名记录、载入配置或
        // 撤销删除（都会写新提示），那时最终态就不该再盖回去。
        int myNotice = Notice("记录已删除，正在清除这条记录记住的密码…", undo: true);

        // 删除记录必须连带清掉「记住的密码」。
        //
        // 为什么：用户删记录的动机多半就是「这条连不上了，重来一次」。
        // 只删历史的话，下次输入同一地址，认证阶段仍会自动拿旧密码去试，
        // 又被服务器拒绝——表现成「删了还是连不上，而且没地方改密码」。
        // 放在 SaveHistorySafe 之后：保存失败会走上面的回滚分支，
        // 那时密码不该被动过。
        //
        // 挪到后台线程：Forget 取跨进程锁（最多等 10 秒），在 UI 线程
        // 会冻界面。整个锁操作在 Task.Run 的工作线程。
        //
        // 必须走 ForgetIf 而不是无条件 Forget：这次清密码在后台排队期间，
        // 用户可能已经撤销删除、或重连同一台并存过新密码。无条件 Forget
        // 拿到锁就删——把用户的新密码一起删掉，下次连接又要重输。
        //
        // ⚠️ 写盘层**不传 stillValid**，只靠序号规则。为什么：
        //   之前这里传的是 `deleteGen == ReadDeleteGeneration()`——**全局**
        //   删除代次。它挡错了方向：删 A 期间用户又删了 B（不同地址），全局
        //   代次从 5 变 6，A 的判定就不成立 → **A 的密码根本没被清掉**，而
        //   A 的界面续体也会因代次不等直接 return，用户连「没清掉」都不知道。
        //   删另一条记录凭什么作废这一条的清除？这是漏洞 B。
        //
        //   现在「这次清除该不该执行」只剩两条规则，都在 CredentialStore 锁内：
        //     ① 规则一（AppliedSequence）：同地址有更晚发起的保存已写完 → 作废。
        //        这正是「删除排队期间用户存了新密码」的正解。
        //     ② 规则二（CancelledSequences）：这一次删除被用户撤销 → 作废。
        //        由 UndoDelete_Click 的 CancelOperation(_deletedSequence) 精确登记。
        //   别的地址的删除/撤销都碰不到这两条，A 的清除照常执行。
        //
        // 序号必须在 UI 线程取（发起顺序），见上面 AuthContinueCoreAsync。
        var outcome = await Task.Run(() =>
            CredentialStore.ForgetIf(removed.Host, () => true, deleteSequence));
        // 清完必须把提示从「正在清除」改成最终态——成功失败都要改，
        // 否则成功时永远停在「正在清除」。
        //
        // ⚠️ 这一层（界面提示）和上面写盘层**职责不同**，别混：
        //   写盘层管「这次清除还该不该执行」→ 只靠序号规则（见上）。
        //   这里管「晚返回的提示要不要写」→ 全局删除代次 + 提示版本号。
        // 为什么这里该用全局代次：用户随后删了**另一条**记录、或撤销了这次
        // 删除，都不该让一条更旧的「记录已删除…」提示盖掉当前状态。这是纯
        // UI 的「别盖新信息」，跟密码清没清是两件事——所以这里保留全局判断
        // 是对的，而写盘层用它会误伤。
        // 只改提示文案，不碰面板、不碰列表、不碰 _selected。
        if (deleteGen != ReadDeleteGeneration()) return;
        if (myNotice != _noticeGeneration) return;
        // 被跳过 = 密码**没被清**（本次删除已作废）。这时不能宣称「已清除」，
        // 但提示本身仍该停在最终态（否则永远停在「正在清除」）。
        Notice(outcome.Skipped
            ? "记录已删除（密码未清除：这次删除已被后续操作取代）。可以撤销这次删除。"
            : outcome.Error is null
                ? "记录已删除（同时清除了这条记录记住的密码），可以撤销这次删除。"
                : $"记录已删除，但密码未清除：{outcome.Error} 可以撤销这次删除。", true);
    }
    private HistoryEntry RestoreEntry(HistoryEntry entry)
    {
        _history.AddOrTouch(entry.Host);
        var restored = _history.Entries.First(item => HistoryStore.SameServer(item.Host, entry.Host));
        restored.Name = entry.Name;
        restored.LastUsed = entry.LastUsed;
        restored.UseCount = entry.UseCount;
        return restored;
    }
    private void UndoDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_deleted is null) return;
        // 撤销也要让「正在后台清密码」的那次删除作废：删除的 Forget 还在后台跑，
        // 晚返回时会判 _deleteGeneration。若这里不自增，代次仍相等，晚返回会把
        // 提示写回「记录已删除…可以撤销」并重新显示撤销按钮——但记录其实已经
        // 恢复了，用户会看到「已删除可撤销」的错误提示，撤销按钮也指向已恢复的记录。
        // 自增后，那次删除的续体判代次不等直接 return，不再改界面。
        //
        // 为什么放在最开头、无条件自增（而不是等保存成功再自增）：本方法有两条
        // 早退路径（记录已满、保存失败）。若等成功才自增，这两条失败路径里
        // 后台 Forget 晚返回时会把「恢复未保存，请重试撤销」等失败提示无条件
        // 覆盖成「记录已删除…可以撤销」——用户会以为撤销根本没生效。代价是
        // 极罕见的「撤销失败」场景下，密码清除的最终结果无人展示；但记录仍
        // 在删除状态，用户再删一次即可重现，权衡下优先保证失败提示可见。
        NextDeleteGeneration();
        // 作废「被撤销这次删除」待执行的清密码——**精确作废那一次操作**。
        //
        // 为什么不能用「给该地址记新号」：那会把该地址上所有更早的操作一起
        // 作废，包括**用户在删除之后重连同一台时刚存的新密码**。表现是密码
        // 没存上、界面却一切正常，下次连接又要重输。传删除时记下的序号，
        // 只有那一次操作受影响。
        CredentialStore.CancelOperation(_deletedSequence);
        _deletedSequence = 0;
        // 若删除后同一地址已重新连接，则只恢复原名称，不覆盖新连接的次数和时间。
        var existing = _history.Entries.FirstOrDefault(item => HistoryStore.SameServer(item.Host, _deleted.Host));
        if (existing is null && _history.Entries.Count >= HistoryStore.MaxEntries)
        {
            Notice("记录已满 250 条。请先腾出一条记录，再撤销；没有自动淘汰其他记录。", true);
            return;
        }
        string? previousName = existing?.Name;
        _selected = existing ?? RestoreEntry(_deleted);
        _selected.Name = _deleted.Name;
        if (!SaveHistorySafe())
        {
            if (existing is null) _history.Remove(_selected); else existing.Name = previousName!;
            RefreshHistory();
            Notice("恢复未保存，请重试撤销。", true);
            return;
        }
        _deleted = null;
        DeletePanel.Visibility = Visibility.Collapsed;
        RefreshHistory();
        Notice("已恢复连接记录。");
    }
    private bool SaveHistorySafe()
    {
        // Save() 返回 false 表示「载入失败，跳过写盘」——没写就是没成功，
        // 不能返回 true 让界面提示「已保存」而磁盘没动。
        try { return _history.Save(); }
        catch (Exception ex) { RunLog.Warn($"[history] 保存失败：{ex.GetType().Name}"); return false; }
    }
    /// <summary>
    /// 写一条全局提示，返回本次写入的版本号。
    ///
    /// 返回版本号是给「后台操作晚返回」的调用方用的：它先记下自己写提示时
    /// 的版本号，等后台回来再比对——期间有别人写过（版本号变了）就说明
    /// 用户已经看到更新的信息，不要再拿旧消息盖回去。见 <see cref="_noticeGeneration"/>。
    /// </summary>
    private int Notice(string text, bool undo = false)
    {
        GlobalNotice.Text = text;
        NoticePanel.Visibility = Visibility.Visible;
        UndoButton.Visibility = undo || _deleted is not null ? Visibility.Visible : Visibility.Collapsed;
        return ++_noticeGeneration;
    }

    // 保留完整配置文档和 Windows 原生文件框；界面草稿未接通前不写入配置。
    private void LoadConfig_Click(object sender, RoutedEventArgs e)
    {
        string? file = NativeFileDialog.OpenConfig(_usedDir);
        if (string.IsNullOrEmpty(file)) return;
        _usedDir = Path.GetDirectoryName(file) ?? _usedDir;
        try
        {
            ApplyLoadedConfiguration(file);
            ClearError();
            ServerInput.Focus();
            ServerInput.CaretIndex = ServerInput.Text.Length;
            Notice("已载入地址和已接通的设置，下一次连接生效；未接通的选项原样保留。不保存密码。");
        }
        catch (Exception ex) { ShowError("载入配置失败：" + ex.Message + " 原地址和设置未改动。"); }
    }
    private void ApplyLoadedConfiguration(string file)
    {
        var loaded = VncConfiguration.Load(file);
        string? server = loaded.ServerName;
        if (!HistoryStore.TryParseConnectionAddress(server, out _, out _))
            throw new InvalidDataException("ServerName 缺失或地址无效。");
        // 解析和地址校验全部成功后再提交，失败不改变已有状态。
        _configuration = loaded;
        SyncDraftFromConfiguration();
        if (_page == "settings") RenderSettings();
        ServerInput.Text = server;
    }

    /// <summary>
    /// 把已载入的配置同步回界面草稿。只覆盖「已真正接通」的字段，
    /// 尚未接通的项保持原值和说明，不能因为载入一份配置文件就假装它们生效了。
    /// </summary>
    private void SyncDraftFromConfiguration()
    {
        _draft.ViewOnly = _configuration.GetBoolean("ViewOnly") ?? false;
        _draft.AutoSelect = _configuration.GetBoolean("AutoSelect") ?? true;
        _draft.Jpeg = !(_configuration.GetBoolean("NoJPEG") ?? false);
        _draft.CustomCompression = _configuration.GetBoolean("CustomCompressLevel") ?? false;
        _draft.Encoding = _configuration.Get("PreferredEncoding") ?? _draft.Encoding;
        _draft.Compression = _configuration.Get("CompressLevel") ?? _draft.Compression;
        _draft.Quality = _configuration.Get("QualityLevel") ?? _draft.Quality;
        _draft.AcceptClipboard = _configuration.GetBoolean("AcceptClipboard") ?? true;
        _draft.SendClipboard = _configuration.GetBoolean("SendClipboard") ?? true;
        _draft.EmulateMiddle = _configuration.GetBoolean("EmulateMiddleButton") ?? false;
        _draft.SystemKeys = _configuration.GetBoolean("FullscreenSystemKeys") ?? false;
        _draft.ForegroundRawInput = _configuration.GetBoolean("ForegroundRawInput") ?? false;
        _draft.MacShortcuts = _configuration.GetBoolean("MacShortcutMapping") ?? true;
        _draft.AlwaysCursor = _configuration.GetBoolean("AlwaysCursor") ?? true;

        _draft.Shared = _configuration.GetBoolean("Shared") ?? true;
        _draft.Reconnect = _configuration.GetBoolean("ReconnectOnError") ?? true;
        _draft.Audio = _configuration.GetBoolean("Audio") ?? true;
        _draft.DisplayMode = _configuration.Get("FullScreenMode") ?? _draft.DisplayMode;
        _draft.RemoteResize = _configuration.GetBoolean("RemoteResize") ?? true;
        _draft.WheelMultiplier = _configuration.Get("WheelMultiplier") ?? _draft.WheelMultiplier;

        // 选定显示器：配置里存的是 1 起的序号，反推回 Device 名。
        // 无条件先清空：旧配置可能没写这一项，残留上一次的选中项会让
        // 用户以为「全部显示器全屏」选的是全部，实际只铺一块屏。
        var monitorIndices = ParseMonitorIndices(_configuration.Get("FullScreenSelectedMonitors"));
        _draft.SelectedMonitors.Clear();
        foreach (int index in monitorIndices)
            if (index >= 1 && index <= _monitors.Count)
                _draft.SelectedMonitors.Add(_monitors[index - 1].Device);

        // 快捷键修饰键：从逗号分隔的名字反推回四个勾选状态。
        // 配置里没有这个键时保留界面默认值（Ctrl+Alt），不能清成「全部不勾」——
        // 那等于用户载入一份旧配置后，快捷键被悄悄关掉了。
        string? shortcut = _configuration.Get("ShortcutModifiers");
        if (shortcut is not null)
        {
            var modifiers = ShortcutHandler.ParseModifiers(shortcut);
            _draft.Ctrl = (modifiers & ShortcutHandler.Modifier.Control) != 0;
            _draft.Shift = (modifiers & ShortcutHandler.Modifier.Shift) != 0;
            _draft.Alt = (modifiers & ShortcutHandler.Modifier.Alt) != 0;
            _draft.Super = (modifiers & ShortcutHandler.Modifier.Super) != 0;
        }

        // 安全类型是「加密 × 认证」的组合。配置里存的是最终类型串，
        // 反向拆回勾选状态：只要该加密方式下任一认证子类型在列表里就算勾上。
        var selected = new HashSet<string>(
            (_configuration.Get("SecurityTypes") ?? "").Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        if (selected.Count > 0)
        {
            _draft.EncNone = selected.Contains("None") || selected.Contains("VncAuth") || selected.Contains("Plain");
            _draft.EncTls = selected.Contains("TLSNone") || selected.Contains("TLSVnc") || selected.Contains("TLSPlain");
            _draft.EncX509 = selected.Contains("X509None") || selected.Contains("X509Vnc") || selected.Contains("X509Plain");
            _draft.EncRsa = selected.Contains("RA2") || selected.Contains("RA2_256");
            // 不支持的认证子项不能反向勾选其它组的认证方式（例如 TLSNone 变成 None）。
            selected.IntersectWith(SecuritySettings.Supported());
            _draft.AuthNone = selected.Contains("None") || selected.Contains("TLSNone") || selected.Contains("X509None");
            _draft.AuthVnc = selected.Contains("VncAuth") || selected.Contains("TLSVnc") || selected.Contains("X509Vnc");
            _draft.AuthPlain = selected.Contains("Plain") || selected.Contains("TLSPlain") || selected.Contains("X509Plain");
        }
        _draft.Ca = _configuration.Get("X509CA") ?? "";
        _draft.Crl = _configuration.Get("X509CRL") ?? "";
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (!HistoryStore.TryParseConnectionAddress(ServerInput.Text.Trim(), out _, out _))
        { ShowError("请先在顶部输入有效的服务器地址。"); return; }
        string? file = NativeFileDialog.SaveConfig(_usedDir, "vnc.tigervnc");
        if (string.IsNullOrEmpty(file)) return;
        _usedDir = Path.GetDirectoryName(file) ?? _usedDir;
        try
        {
            SaveConfiguration(file);
            Notice($"已另存为 {Path.GetFileName(file)}；保留载入的配置，不包含未接通的界面草稿或密码。");
        }
        catch (Exception ex) { ShowError("保存配置失败：" + ex.Message); }
    }
    private void SaveConfiguration(string file)
    {
        string server = ServerInput.Text.Trim();
        if (!HistoryStore.TryParseConnectionAddress(server, out _, out _))
            throw new InvalidDataException("服务器地址无效。");
        // 保存失败时不修改当前文档；地址只取当前输入，不混入历史选择。
        var saved = VncConfiguration.Parse(_configuration.Serialize());
        saved.ServerName = server;
        saved.Save(file);
        _configuration = saved;
    }
    private ReleaseInfo? _release;
    /* 更新说明的 Markdown 块，由 ParseMarkdownBlocks 解析，RenderReleasePage 渲染成富文本。 */
    private IReadOnlyList<MarkdownBlock> _releaseBlocks = Array.Empty<MarkdownBlock>();
    /* 按可用高度排好的页；翻页只切已排好的页，不重排。 */
    private IReadOnlyList<List<MarkdownBlock>> _releasePages = Array.Empty<List<MarkdownBlock>>();
    private int _releasePage;
    private CancellationTokenSource? _updateCancellation;

    /* 「取消下载」按钮可见性的唯一真源。不变量（可判定）：按钮可见 ⇔
       _isUpdateDownloading 为真——置位只在下载开始一处，复位在完成路径
       与 finally 两处（finally 汇合所有退出路径，但完成路径的 800ms
       退出等待里 finally 还没跑，必须自己先复位，否则那 800ms 里按钮
       可点但已无用）。可见性判定收敛在 CancelUpdateVisibility 属性，
       四处赋值不得绕过。取消路径（ShowUpdateCancelled）不单独复位，
       由 finally 兜（取消后没有退出等待窗口）。 */
    private volatile bool _isUpdateDownloading;

    /// <summary>下载状态机唯一入口（含可见性同步）。
    /// internal 供状态驱动测试反射调用；产品四处调用点全部经它。</summary>
    internal void SetUpdateDownloadingState(bool downloading)
    {
        _isUpdateDownloading = downloading;
        CancelUpdate.Visibility = CancelUpdateVisibility;
        CancelUpdate.IsEnabled = downloading;
    }

    /// <summary>可见性判定唯一实现：可见 ⇔ 正在下载（MUTANT-M1 打这里）。</summary>
    private Visibility CancelUpdateVisibility =>
        _isUpdateDownloading ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>下载成功后的界面收尾（**关机之前**的部分）。
    ///
    /// 抽出来是为了让「完成路径也必须自己复位按钮」这条不变量能被
    /// 行为级验证（MUTANT-M3：摘掉这里的 SetUpdateDownloadingState(false)
    /// 必须让测试真红）。**不含 Shutdown**——那是调用方的事，抽进来会
    /// 让测试没法跑。
    ///
    /// 不变量：进入时按钮必在可见态，返回时必已不可见——finally 在
    /// 800ms 之后才跑，兜不住这段窗口，所以这里必须自己置位。</summary>
    internal void FinishUpdateDownload(string size)
    {
        UpdateProgress.IsIndeterminate = false;
        UpdateProgress.Value = 100;
        DownloadAmount.Text = $"下载完成{size}";
        double secs = (Stopwatch.GetTimestamp() - _downloadStartTicks) / (double)Stopwatch.Frequency;
        DownloadRemaining.Text = $"耗时 {secs:F1} 秒 · 校验通过 · 正在退出并安装新版本…";
        UpdateNotice.Text = "更新已下载并校验通过，即将关闭当前程序以完成安装…";
        SetUpdateDownloadingState(false);
    }

    private bool _canDownloadUpdate;

    /* 是否已经在切到「更新与关于」页时自动查过一次远端版本。
       只查一次：GitHub 接口有速率限制，来回切页面不该重复请求。 */
    private bool _autoCheckedUpdate;

    /* 进「更新与关于」页是否自动查一次远端版本。
       生产默认开；测试里关掉——否则会打真实网络，还会和用例自己调的
       CheckUpdateAsync 抢 _updateCancellation。 */
    internal bool AutoCheckUpdateOnAbout = true;

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) =>
        await CheckUpdateAsync(token => Task.Run(UpdateService.FetchLatest, token));

    /* 启动后台检查（#69）：正在进行的这次检查是不是「启动时的静默检查」。
       只有它允许在发现新版本时亮红点 + 闪任务栏；用户主动点的检查
       人已经在更新页，不需要额外提醒。 */
    private bool _inStartupCheck;

    internal async Task CheckUpdateAsync(Func<CancellationToken, Task<ReleaseInfo>> fetchLatest)
    {
        if (_updateCancellation is not null) return;

        CheckUpdate.IsEnabled = false;
        UpdateNotice.Text = "正在检查更新…";
        DownloadUpdate.IsEnabled = false;
        CancelCheckUpdate.Visibility = Visibility.Visible;
        CancelCheckUpdate.IsEnabled = true;
        var cancellation = new CancellationTokenSource();
        _updateCancellation = cancellation;
        try
        {
            var release = await fetchLatest(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();

            bool hasUpdate = release.HasUpdate(CurrentVersion);
            if (_inStartupCheck)
                RunLog.Info($"[update] 启动检查完成: current={CurrentVersion} latest={release.Version} hasUpdate={hasUpdate}");
            _release = release;
            _canDownloadUpdate = hasUpdate && !string.IsNullOrWhiteSpace(release.ChecksumUrl);
            // 顶部标签显示「什么时候查的」，让用户知道这份信息是新拿的还是旧的。
            // 版本一律走 FormatVersionTag，别内联拼 v（会把 vv0.0.41 拼出来）。
            UpdateCheckedAt.Text = $"检查于 {DateTime.Now:HH:mm}";
            CurrentVersionText.Text =
                $"当前版本 v{CurrentVersion} · 远端最新 {FormatVersionTag(release.Version)}";

            // 更新说明只在拿到内容后展开；没有说明就整块收起来，不留空壳。
            bool hasNotes = !string.IsNullOrWhiteSpace(release.Notes);
            ReleaseNotesPanel.Visibility = hasNotes ? Visibility.Visible : Visibility.Collapsed;
            if (hasNotes)
            {
                ReleaseMetadata.Text = string.Join(" · ", new[]
                {
                    FormatVersionTag(release.Version),
                    FormatPublishedAt(release.PublishedAt),
                    "Windows 64 位",
                });
                _releaseBlocks = ParseMarkdownBlocks(release.Notes);
                _releasePage = 0;
                RenderReleasePage();
            }

            if (!hasUpdate)
            {
                UpdateNotice.Text = $"已经是最新版本（v{CurrentVersion}）。";
                DownloadArea.Visibility = Visibility.Collapsed;
                ShowUpdateBadge(false);   // 检查确认无更新，红点必须灭（防误亮）
            }
            else
            {
                string size = release.SizeMegabytes > 0 ? $" · 安装包 {release.SizeMegabytes:F1} MB" : "";
                string checksum = string.IsNullOrWhiteSpace(release.ChecksumUrl)
                    ? "；该版本未提供校验文件，不能自动安装，请到发布页手动下载"
                    : "；安装前会强制校验 SHA-256";
                UpdateNotice.Text = $"发现新版本 {FormatVersionTag(release.Version)}{size}{checksum}。";
                DownloadArea.Visibility = Visibility.Visible;
                UpdateProgress.Value = 0;
                UpdateProgress.IsIndeterminate = false;
                DownloadAmount.Text = "尚未开始下载";
                DownloadSpeed.Text = "";
                DownloadRemaining.Text = string.IsNullOrWhiteSpace(release.ChecksumUrl)
                    ? "缺少校验文件，自动更新已禁用。"
                    : "下载完成后校验 SHA-256，通过才安装。";
                // 用户此刻就在更新页看着，红点无需再亮（#69：进页即灭）。
                ShowUpdateBadge(false);
                // 启动后台检查发现新版本：亮红点 + 闪任务栏引导（不打断当前操作）。
                if (_inStartupCheck)
                {
                    ShowUpdateBadge(true);
                    ShowUpdateToast(release);
                }
                // 检查结束后由 finally 统一恢复按钮状态。
            }
        }
        catch (OperationCanceledException)
        {
            UpdateNotice.Text = "已取消检查更新。";
        }
        catch (Exception ex)
        {
            if (_inStartupCheck)
                RunLog.Warn("[update] 启动检查失败（静默，不打扰用户）: " + ex.Message);
            UpdateNotice.Text = "无法检查更新：" + ex.Message + " 当前版本仍可正常使用。";
        }
        finally
        {
            if (ReferenceEquals(_updateCancellation, cancellation)) _updateCancellation = null;
            cancellation.Dispose();
            CheckUpdate.IsEnabled = true;
            CancelCheckUpdate.IsEnabled = false;
            CancelCheckUpdate.Visibility = Visibility.Collapsed;
            // 检查失败或取消时仍保留上次结果，按钮按上次结果恢复。
            DownloadUpdate.IsEnabled = _canDownloadUpdate;

            // 检查更新后更新说明/下载区从折叠变可见，页面变高了。
            // 不重新撑高窗口，长说明就被挤出窗口底部、看不到（这正是
            // 「更新界面不是自适应」的根因）。切到 about 页时已撑过一次，
            // 这里内容高度变了要再撑一次。
            if (_page == "about")
                QueueWindowFit();
        }
    }

    /// <summary>
    /// 「发现新版本」的通知（#69）：FlashWindow 让任务栏图标闪烁吸引注意
    /// （不抢焦点、不弹窗打断），配合导航上的红点。真正的更新入口永远在
    /// 更新与关于页。不用 WinForms NotifyIcon：csproj 未启用 WinForms，
    /// 为一个气泡引入整个 WinForms 运行时不值得。
    /// </summary>
    private void ShowUpdateToast(ReleaseInfo release)
    {
        FlashWindow(this);
        AutomationProperties.SetName(this, $"TuPigVNC 有新版本 {FormatVersionTag(release.Version)}，左侧导航更新与关于上有红点标记");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool FlashWindow(IntPtr hWnd, ref bool bInvert);

    private static void FlashWindow(System.Windows.Window window)
    {
        if (window.WindowState == WindowState.Minimized) return;   // 最小化交给系统自身行为
        bool invert = false;
        IntPtr handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        // 连闪两次：一次常被用户忽略，两次的节奏更接近「有事情」的暗示。
        FlashWindow(handle, ref invert);
        FlashWindow(handle, ref invert);
    }

    /// <summary>
    /// 把远端 tag 版本号格式化成「单 v 前缀」的展示串。
    ///
    /// 为什么需要：GitHub 的 release tag 本身带 v（v0.0.41），界面各处又
    /// 习惯自己拼一个 "v"，直接拼就是 "vv0.0.41"。这个 bug 在「正在下载」
    /// 提示里真实出现过。所有需要展示版本的地方都必须走这个函数，别内联
    /// 拼 "v" + release.Version。
    /// </summary>
    private static string FormatVersionTag(string version)
        => "v" + (version ?? "").TrimStart('v', 'V');

    /// <summary>
    /// 把 GitHub 的 ISO 时间（2026-11-29T06:36:39Z）转成本地可读日期。
    /// 解析失败时原样返回，不能让一行时间把整个更新页搞挂。
    /// </summary>
    private static string FormatPublishedAt(string iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "日期未知";
        return DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal |
            System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime utc)
            ? utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : iso;
    }

    /// <summary>更新说明里的一个结构化块：标题 / 列表项 / 段落。</summary>
    private enum MarkdownBlockKind { Heading, Bullet, Paragraph }

    /// <summary>一个已解析的 Markdown 块。Text 是去掉标记后的纯文本。</summary>
    private readonly record struct MarkdownBlock(MarkdownBlockKind Kind, string Text);

    /// <summary>
    /// 把 GitHub 返回的 Markdown 发行说明解析成结构化块，供富文本渲染。
    ///
    /// 为什么不再拍平成纯文本：自动生成的发布说明是 Markdown
    /// （<c>## 版本更新</c>、<c>- 修复 xxx</c>、<c>**Full Changelog**</c>），
    /// 拍平后 <c>#</c> <c>-</c> <c>**</c> 全暴露、裸 URL 直接显示，
    /// 看着像没做完的半成品。这里按行识别标题/列表/段落，交给渲染层
    /// 用真正的段落样式和可点链接显示。
    ///
    /// 只做识别，不做嵌套（GitHub release notes 极少嵌套列表）；
    /// 行内标记（粗体、链接）由 <see cref="AppendInline"/> 处理。
    /// </summary>
    private static IReadOnlyList<MarkdownBlock> ParseMarkdownBlocks(string notes)
    {
        var blocks = new List<MarkdownBlock>();
        if (string.IsNullOrWhiteSpace(notes))
        {
            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, "该版本没有提供更新说明。"));
            return blocks;
        }

        foreach (string raw in notes.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;

            // GitHub 自动生成的发布说明末尾常有：
            //   **Full Changelog**: https://github.com/.../compare/v1...v2
            // 这是模板英文，直接显示「不正式」。翻译成中文标签 + 可点链接，
            // 裸 URL 也不再裸露。
            if (trimmed.Contains("Full Changelog", StringComparison.OrdinalIgnoreCase))
            {
                string? url = ExtractFirstUrl(trimmed);
                // 用链接语法，不要外面再包 **：链接本身已是强调色，
                // 且 ** 包住 [label](url) 会让 AppendInline 把整段当粗体文字，
                // 里面的链接语法不会被解析，原样显示 "[label](url)"。
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph,
                    url is null ? "完整更新日志请见项目发布页。" : $"[完整更新日志]({url})"));
                continue;
            }

            // 标题：#、##、### 开头。去掉 # 和后面空格。
            if (trimmed.StartsWith('#'))
            {
                int i = 0;
                while (i < trimmed.Length && trimmed[i] == '#') i++;
                string heading = trimmed[i..].Trim();
                if (heading.Length > 0)
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, heading));
                continue;
            }

            // 列表项：- 、* 、+ 开头（后面跟空格）。
            if (trimmed.Length >= 2 && (trimmed[0] == '-' || trimmed[0] == '*' || trimmed[0] == '+')
                && char.IsWhiteSpace(trimmed[1]))
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Bullet, trimmed[2..].Trim()));
                continue;
            }

            // 有序列表 1. 2. 也当正文段落处理（去掉序号前的缩进即可）。
            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, trimmed));
        }

        if (blocks.Count == 0)
            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, "该版本没有提供更新说明。"));
        return blocks;
    }

    /// <summary>从一行文本里取出第一个 http(s) URL，找不到返回 null。</summary>
    private static string? ExtractFirstUrl(string text)
    {
        int start = text.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
        if (start < 0) start = text.IndexOf("http://", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        int end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] != ')' && text[end] != ']')
            end++;
        return text[start..end];
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCancellation is not null || !_canDownloadUpdate || _release is not { } release) return;
        /* 早退路径不触碰按钮状态：此 return（及任何 :置位点之前的 return/throw）
           都发生在 SetUpdateDownloadingState(true) 之前，按钮保持 XAML 初始
           Collapsed——「下载根本没开始」不得留下「按钮可见但没在下载」的中间态。 */
        DownloadUpdate.IsEnabled = false;
        // 下载期间「检查更新」按钮也要禁用：否则用户还能再点一次，
        // 触发的检查会和当前下载抢 _updateCancellation。同时改文案，
        // 让人一眼看出正在下载，而不是停在「检查更新」看着像没反应。
        CheckUpdate.IsEnabled = false;
        SetButton(CheckUpdate, "下载中…", "refresh");
        /* 不变量（可判定）：「取消下载」按钮的可见性恒等于「当前是否
           正在下载」——未开始下载时不可见（Collapsed）；下载进行中可见
           且可点（Visible + IsEnabled=true）；下载完成/取消/失败/入队
           失败后立即不可见。按钮的 IsEnabled 变化不得被当作可见性的
           替代（历史上只改 IsEnabled，取消后按钮灰着但杵在界面上，
           2026-12-15 实测发现）。状态真源是 _isUpdateDownloading，
           可见性判定收敛在 CancelUpdateVisibility 属性，四处赋值不得
           绕过；此处是「下载开始 → 按钮出现」的唯一置位点。 */
        SetUpdateDownloadingState(true);
        var cancellation = new CancellationTokenSource();
        _updateCancellation = cancellation;
        // 起下载线程之前清掉上一次残留的原生取消标志。
        // 原生侧不再复位——否则用户在安全检查后、下载开始前的几毫秒
        // 点取消会被吞掉。
        VncInterop.vnc_reset_update_cancel();

        // 原生流式下载会通过回调报告进度。回调在下载线程触发，
        // 这里只把最新进度存进字段，由 Dispatcher 定时器节流刷新 UI
        // （每块都 Dispatcher.Invoke 会把 UI 线程冲垮）。
        UpdateProgress.Value = 0;
        UpdateProgress.IsIndeterminate = true;
        string size = release.SizeMegabytes > 0 ? $"（{release.SizeMegabytes:F1} MB）" : "";
        DownloadAmount.Text = $"正在准备下载{size}";
        DownloadSpeed.Text = "";
        DownloadRemaining.Text = "正在连接服务器…";
        UpdateNotice.Text = $"正在下载 {FormatVersionTag(release.Version)}，校验通过后会自动安装…";

        _downloadProgress = new UpdateService.DownloadProgress(0, 0, 0);
        _downloadStartTicks = Stopwatch.GetTimestamp();
        _lastSpeedTicks = _downloadStartTicks;
        _lastSpeedBytes = 0;
        var uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background,
            (_, _) => RefreshDownloadProgress(), Dispatcher);
        uiTimer.Start();

        try
        {
            var progress = new Progress<UpdateService.DownloadProgress>(p => _downloadProgress = p);
            // 在 UI 线程先求值成局部变量再传进后台线程：DownloadMirrorPrefix
            // 读 _configuration（内部是 List），若在 Task.Run 里求值，就变成
            // 后台线程读、UI 线程可能同时 Set 的并发访问，偶发
            // InvalidOperationException / 读到半更新的数据。
            string mirror = DownloadMirrorPrefix;
            await Task.Run(() =>
                UpdateService.DownloadAndInstall(release,
                    p => ((IProgress<UpdateService.DownloadProgress>)progress).Report(p),
                    mirror), cancellation.Token);

            uiTimer.Stop();
            FinishUpdateDownload(size);
            // 关键：安装脚本在等本进程（PID）退出才继续。这里必须真的退出，
            // 否则安装被动静默跳过（这正是「下载完不自动安装」的根因）。
            // 给 UI 一点时间把提示刷出来，再退出。
            await Task.Delay(800);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            uiTimer.Stop();
            ShowUpdateCancelled();
        }
        catch (Exception ex) when (ex is UpdateException &&
                                   (ex.Message == "CANCELLED" ||
                                    ex.Message == "UPDATES_CANCELLED"))
        {
            // 用户在 UAC 授权框上点了「否」——这是他自己的选择，不是故障。
            // 和不点更新的效果一样：没有任何文件被改动。
            uiTimer.Stop();
            ShowUpdateCancelled();
        }
        catch (Exception ex)
        {
            uiTimer.Stop();
            UpdateProgress.IsIndeterminate = false;
            UpdateProgress.Value = 0;
            DownloadAmount.Text = "下载失败";
            DownloadRemaining.Text = "没有安装任何内容。";
            UpdateNotice.Text = "更新失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_updateCancellation, cancellation)) _updateCancellation = null;
            cancellation.Dispose();
            /* 不变量收尾：下载结束（完成/取消/失败）后按钮立即不可见——
               可见性 ⟺ 正在下载，finally 是所有退出路径的汇合点。
               取消路径（ShowUpdateCancelled）不单独复位：取消后没有
               退出等待窗口，这里兜得住。 */
            SetUpdateDownloadingState(false);
            CheckUpdate.IsEnabled = true;
            SetButton(CheckUpdate, "检查更新", "refresh");
            DownloadUpdate.IsEnabled = _canDownloadUpdate;
        }
    }

    /// <summary>
    /// 取消后的界面状态。原生下载循环收到取消并清理了残缺安装包，
    /// 这不是错误——不能显示成「下载失败」吓用户。
    /// </summary>
    private void ShowUpdateCancelled()
    {
        UpdateProgress.IsIndeterminate = false;
        UpdateProgress.Value = 0;
        DownloadAmount.Text = "已取消";
        DownloadRemaining.Text = "本次下载已取消，没有安装任何内容。";
        UpdateNotice.Text = "已取消下载更新。";
    }

    /* 下载进度相关字段：回调写 _downloadProgress，定时器读它刷新 UI。 */
    private UpdateService.DownloadProgress _downloadProgress;
    private long _downloadStartTicks;
    private long _lastSpeedTicks;
    private ulong _lastSpeedBytes;

    /// <summary>
    /// 下载镜像前缀，默认走国内加速（ghproxy 做纯前缀拼接）。
    ///
    /// 为什么不再让用户选：绝大多数用户不知道 ghproxy 是什么，让他在
    /// 「直连」和「镜像」之间二选一，等于把「该不该加速」的判断推给用户。
    /// 而且实测国内镜像经常挂/限速，所以正确行为是——默认走镜像，
    /// 镜像失败由原生侧自动回退直连（见 UpdateCheckerWin32 的
    /// downloadAndInstall），两条路都不通才报错。
    ///
    /// 配置里若显式写了 "DownloadMirror" 且为空串，视为「强制直连」
    /// （高级用户/调试用）；没配时用默认镜像。
    /// </summary>
    private string DownloadMirrorPrefix
    {
        get
        {
            // 用户显式配置过就用配置（空串=强制直连）；没配就实测选最快。
            string? configured = _configuration.Get("DownloadMirror");
            if (configured is not null) return configured;
            string? checksum = _release?.ChecksumUrl;
            if (string.IsNullOrWhiteSpace(checksum)) return "";
            return UpdateService.PickFastestMirror(checksum, DownloadMirrorCandidates);
        }
    }

    /// <summary>
    /// 候选下载线路：空串=直连 GitHub，其余为镜像前缀。
    ///
    /// 顺序不代表优先级——运行时逐条并发探测，取实际最快的那条
    /// （UpdateService.PickFastestMirror）。2026-12-18 实测：直连 1.4s、
    /// gh-proxy 1.4s、ghproxy.net 6.6s、ghproxy.com 完全超时。
    /// ghproxy.com 仍保留在列表里，只是因为它若恢复也会被自动选上；
    /// 它挂掉不会再拖慢更新。
    /// </summary>
    private static readonly string[] DownloadMirrorCandidates =
    [
        "",
        "https://gh-proxy.com/",
        "https://ghproxy.net/",
        "https://ghproxy.com/",
    ];

    /// <summary>节流刷新：百分比进度条 + 已下载/总大小 + 实时速度 + 剩余时间。</summary>
    private void RefreshDownloadProgress()
    {
        var p = _downloadProgress;
        if (p.Phase != 0)
        {
            // 校验 / 安装阶段：进度条走满，只更新文字。
            UpdateProgress.IsIndeterminate = false;
            UpdateProgress.Value = 100;
            DownloadAmount.Text = p.Phase == 1 ? "下载完成 · 正在校验 SHA-256…" : "校验通过 · 正在启动安装…";
            DownloadSpeed.Text = "";
            return;
        }

        int percent = p.Percent;
        UpdateProgress.IsIndeterminate = percent < 0;
        if (percent < 0)
        {
            DownloadAmount.Text = $"已下载 {p.Downloaded / 1024.0 / 1024.0:F1} MB";
            if (p.Downloaded > 0) DownloadRemaining.Text = "服务器未提供总大小，无法估算剩余时间。";
        }
        else
        {
            UpdateProgress.Value = percent;
            DownloadAmount.Text = $"{p.Downloaded / 1024.0 / 1024.0:F1} / {p.Total / 1024.0 / 1024.0:F1} MB（{percent}%）";
        }

        // 实时速度：用距上次刷新的字节差 / 时间差。
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastSpeedTicks) / (double)Stopwatch.Frequency;
        if (dt > 0.2 && p.Downloaded >= _lastSpeedBytes)
        {
            double bytesPerSec = (p.Downloaded - _lastSpeedBytes) / dt;
            _lastSpeedBytes = p.Downloaded;
            _lastSpeedTicks = now;
            DownloadSpeed.Text = bytesPerSec >= 1024 * 1024
                ? $"{bytesPerSec / 1024 / 1024:F2} MB/s"
                : $"{bytesPerSec / 1024:F0} KB/s";

            // 剩余时间 = 剩余字节 / 速度。
            if (percent >= 0 && bytesPerSec > 1)
            {
                ulong remaining = p.Total > p.Downloaded ? p.Total - p.Downloaded : 0;
                double remainSec = remaining / bytesPerSec;
                DownloadRemaining.Text = remainSec >= 1
                    ? $"预计剩余 {TimeSpan.FromSeconds(remainSec):m\\:ss}"
                    : "即将完成…";
            }
        }
    }

    private void CancelCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCancellation is not { IsCancellationRequested: false } cancellation) return;
        CancelCheckUpdate.IsEnabled = false;
        UpdateNotice.Text = "正在取消检查，等待当前请求返回…";
        cancellation.Cancel();
    }

    private void CancelUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCancellation is not { IsCancellationRequested: false } cancellation) return;
        // 取消后按钮立即隐藏（不变量：可见性 ⟺ 正在下载）。原生下载要等
        // 到下一个数据块才停，不是瞬间返回——期间按钮不可点也不可见，
        // 重复点击没有意义。
        SetUpdateDownloadingState(false);
        DownloadRemaining.Text = "正在取消，等待下载停止…";
        // 两路取消：C# 令牌负责后续 await 判定；原生标志让下载循环真正停下。
        cancellation.Cancel();
        VncInterop.vnc_cancel_update();
    }

    /// <summary>当前程序版本（与 csproj 的 Version 保持一致）。</summary>
    private static string CurrentVersion =>
        typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    private void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string url }) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError("无法打开链接：" + ex.Message); }
    }
    private void ShowError(string message)
    { ErrorText.Text = message; ErrorText.Foreground = (Brush)FindResource("ErrBrush"); ErrorText.Visibility = Visibility.Visible; }
    private void ShowInfo(string message)
    { ErrorText.Text = message; ErrorText.Foreground = (Brush)FindResource("Text2Brush"); ErrorText.Visibility = Visibility.Visible; }
    private void ClearError() { ErrorText.Text = ""; ErrorText.Visibility = Visibility.Collapsed; }

    // 完整的正式 UI 草稿模型。没有核心 setter 调用，必须始终明确说明尚未生效。
    private sealed class UiSettings
    {
        public bool AutoSelect { get; set; } = true;
        public bool Jpeg { get; set; } = true;
        public string Encoding { get; set; } = "Tight";
        public string Color { get; set; } = "全彩";
        public bool CustomCompression { get; set; }
        public string Compression { get; set; } = "2";
        public string Quality { get; set; } = "8";
        public bool EncNone { get; set; } = true;
        public bool EncTls { get; set; } = true;
        public bool EncX509 { get; set; } = true;
        public bool EncRsa { get; set; } = true;
        public string Ca { get; set; } = "";
        public string Crl { get; set; } = "";
        public bool AuthNone { get; set; } = true;
        public bool AuthVnc { get; set; } = true;
        public bool AuthPlain { get; set; } = true;
        public bool ViewOnly { get; set; }
        public bool EmulateMiddle { get; set; }
        /// <summary>本地光标。默认值必须与连接时的读法一致（?? true），
        /// 否则界面显示「关」而实际连接时是「开」——用户改一次就关不掉了。</summary>
        public bool AlwaysCursor { get; set; } = true;
        /// <summary>全屏系统组合键。默认值必须与连接时的读法一致（?? false）。</summary>
        public bool SystemKeys { get; set; }
        public bool ForegroundRawInput { get; set; }
        /// <summary>把 Ctrl 当 Mac 的 Command 发给被控端（连 macOS 时用）。</summary>
        /// <summary>默认必须与 DefaultBool/连接读取一致（?? true），
        /// 否则「首次关闭」落不了盘（见 ApplyBool 注释）。</summary>
        public bool MacShortcuts { get; set; } = true;
        public bool AcceptClipboard { get; set; } = true;
        public bool SendClipboard { get; set; } = true;
        public bool Ctrl { get; set; } = true;
        public bool Shift { get; set; }
        public bool Alt { get; set; } = true;
        public bool Super { get; set; }
        public string DisplayMode { get; set; } = "窗口";
        public bool RemoteResize { get; set; } = true;
        public HashSet<string> SelectedMonitors { get; } = new();
        public bool Shared { get; set; } = true;
        public bool Reconnect { get; set; } = true;
        public bool Audio { get; set; } = true;
        /// <summary>滚轮放大乘数（1–5）。默认必须与连接时的读法一致
        /// （配置无键时按 3 处理，对齐 Windows 本地一格 3 行）。</summary>
        public string WheelMultiplier { get; set; } = "3";
    }
    private void BuildSettingsTabs()
    {
        // 定稿 .tabs 是允许换行、按内容宽度排列的按钮条，不是六列等宽。
        foreach (string category in new[] { "压缩", "安全", "输入", "快捷键", "显示", "杂项" })
        {
            var tab = new RadioButton
            {
                Content = category, Tag = category, GroupName = "SettingCategory",
                Style = (Style)FindResource("OptionTab"),
            };
            tab.Checked += (_, _) => { _category = (string)tab.Tag; RenderSettings(); };
            SettingsTabs.Children.Add(tab);
        }
        ((RadioButton)SettingsTabs.Children[0]).IsChecked = true;
    }
    private void RenderSettings()
    {
        SettingFields.Children.Clear();
        SettingFields.RowDefinitions.Clear();
        SettingFields.ColumnDefinitions.Clear();
        SettingFields.ColumnDefinitions.Add(new ColumnDefinition());
        SettingFields.ColumnDefinitions.Add(new ColumnDefinition());
        _settingControls.Clear();
        int cell = 0;
        void Add(FrameworkElement element, bool span = false)
        {
            if (span && cell % 2 != 0) cell++;
            int row = cell / 2;
            while (SettingFields.RowDefinitions.Count <= row) SettingFields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(element, row);
            Grid.SetColumn(element, cell % 2);
            Grid.SetColumnSpan(element, span ? 2 : 1);
            // 同一行里复选框（单行）和字段（标签+输入框，更高）高度不同，
            // 不设顶部对齐时矮的会垂直居中，看起来和邻居错位。统一贴顶。
            element.VerticalAlignment = VerticalAlignment.Top;
            element.Margin = new Thickness(0, 0, span || cell % 2 == 1 ? 0 : 14, 10);
            SettingFields.Children.Add(element);
            cell += span ? 2 : 1;
        }
        void Heading(string text) => Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) }, true);
        void Note(string text) => Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = (Brush)FindResource("Text2Brush") }, true);
        void Check(string label, string property, bool span = true)
        {
            var info = typeof(UiSettings).GetProperty(property)!;
            var check = new CheckBox
            {
                // 模板给文字分配图标以外的宽度，只有放不下时才换行。
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                Style = (Style)FindResource("DarkCheckBox"),
                IsChecked = (bool)info.GetValue(_draft)!,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(check, label);
            check.Click += (_, _) =>
            {
                info.SetValue(_draft, check.IsChecked == true);
                if (property == nameof(UiSettings.EncRsa) && check.IsChecked == true)
                { _draft.AuthVnc = _draft.AuthPlain = true; RenderSettings(); }
                UpdateDependencies();
                SettingsNotice.Text = "有尚未确认的界面修改；还没有应用到连接。";
            };
            _settingControls[property] = check;
            // 占位宽度由布局定稿决定：短选项半行并排，长标签整行。
            Add(check, span);
        }
        void Field(string label, string property, string[]? choices = null, bool number = false, bool span = true)
        {
            var info = typeof(UiSettings).GetProperty(property)!;
            var panel = new StackPanel();
            // 能放下时保持单行；窄到放不下时完整显示，不截断标签。
            var labelText = new TextBlock
            {
                Text = label, TextWrapping = TextWrapping.Wrap,
                MinHeight = 20, Margin = new Thickness(0, 0, 0, 5),
            };
            panel.Children.Add(labelText);
            FrameworkElement control;
            if (choices is not null)
            {
                var combo = new ComboBox { ItemsSource = choices, SelectedItem = (string)info.GetValue(_draft)!, Style = (Style)FindResource("DarkComboBox"), Height = 30 };
                combo.SelectionChanged += (_, _) =>
                { if (combo.SelectedItem is string value) { info.SetValue(_draft, value); UpdateDependencies(); SettingsNotice.Text = "有尚未确认的界面修改。"; } };
                control = combo;
            }
            else
            {
                var input = new TextBox { Text = (string)info.GetValue(_draft)!, Style = (Style)FindResource("DarkTextBox"), Height = 30, Padding = new Thickness(8, 0, 8, 0), HorizontalAlignment = number ? HorizontalAlignment.Left : HorizontalAlignment.Stretch };
                if (number) { input.Width = 64; input.MaxLength = 2; }
                input.TextChanged += (_, _) => { info.SetValue(_draft, input.Text); SettingsNotice.Text = "有尚未确认的界面修改。"; };
                control = input;
            }
            AutomationProperties.SetName(control, label);
            _settingControls[property] = control;
            if (property is nameof(UiSettings.Ca) or nameof(UiSettings.Crl))
            {
                var pathRow = new Grid();
                pathRow.ColumnDefinitions.Add(new ColumnDefinition());
                pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pathRow.Children.Add(control);
                var browse = new Button
                {
                    Content = "浏览…", Style = (Style)FindResource("GhostButton"),
                    Margin = new Thickness(4, 0, 0, 0), Height = 30,
                };
                AutomationProperties.SetName(browse, "选择" + label);
                browse.Click += (_, _) =>
                {
                    var picker = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = "选择" + label,
                        Filter = "证书和吊销列表 (*.pem;*.crt;*.cer;*.crl)|*.pem;*.crt;*.cer;*.crl|所有文件 (*.*)|*.*",
                        CheckFileExists = true,
                        InitialDirectory = AppContext.BaseDirectory,
                    };
                    if (picker.ShowDialog(this) == true) ((TextBox)control).Text = picker.FileName;
                };
                Grid.SetColumn(browse, 1);
                pathRow.Children.Add(browse);
                _settingControls[property + "Browse"] = browse;
                panel.Children.Add(pathRow);
            }
            else panel.Children.Add(control);
            // 占位宽度由布局定稿决定：短字段半行并排，长字段整行。
            Add(panel, span);
        }
        switch (_category)
        {
            case "压缩":
                Check("允许 JPEG 压缩", nameof(UiSettings.Jpeg), span: false);
                Check("自动选择像素格式与编码", nameof(UiSettings.AutoSelect), span: false);
                Field("首选编码", nameof(UiSettings.Encoding), new[] { "Tight", "JPEG", "ZRLE", "Hextile", "H.264", "Raw" }, span: false);
                Field("颜色等级", nameof(UiSettings.Color), new[] { "全彩", "中", "低", "极低" }, span: false);
                // 开关独占一行：下面两个数字框都是它的参数，跟着它换行；
                // 若留 span:false 会只占左半格，两个数字框一右一左错开。
                Check("自定义压缩等级", nameof(UiSettings.CustomCompression));
                Field("JPEG 质量（0–9）", nameof(UiSettings.Quality), number: true, span: false);
                Field("压缩等级（0–9）", nameof(UiSettings.Compression), number: true, span: false);
                Note("0：速度快 / 质量低；9：压缩最好 / 质量高。编码、压缩等级和 JPEG 质量会在下一次连接时发给服务器；H.264 依赖核心编译支持，服务器不支持时自动跳过。 ");
                break;
            case "安全":
                Heading("加密");
                Check("无加密", nameof(UiSettings.EncNone), span: false); Check("TLS（匿名加密）", nameof(UiSettings.EncTls), span: false);
                Check("X.509 证书加密", nameof(UiSettings.EncX509), span: false); Check("RSA-AES", nameof(UiSettings.EncRsa), span: false);
                Field("CA 证书文件", nameof(UiSettings.Ca), span: false); Field("证书吊销列表（CRL）", nameof(UiSettings.Crl), span: false);
                Heading("身份认证");
                Check("无认证", nameof(UiSettings.AuthNone), span: false); Check("VNC 密码", nameof(UiSettings.AuthVnc), span: false);
                Check("用户名与密码", nameof(UiSettings.AuthPlain), span: false);
                Note(SecurityNote());
                break;
            case "输入":
                Check("仅查看，不发送鼠标和键盘", nameof(UiSettings.ViewOnly));
                Heading("鼠标");
                Check("同时按左右键模拟中键", nameof(UiSettings.EmulateMiddle), span: false);
                Check("服务器未提供光标时显示本地光标", nameof(UiSettings.AlwaysCursor), span: false);
                // 2026-12-29 用户真机验证后拍板屏蔽：连 Mac 等对端全程
                // 发自定义光标，回退形态永远不可见，选项没有适用场景
                // （issue #80 接线的后续裁决）。配置键 CursorType 保留
                // 兼容（旧配置里的值无害，无人再读）。
                Heading("滚轮");
                Field("滚轮放大倍数（1–5）", nameof(UiSettings.WheelMultiplier),
                    new[] { "1", "2", "3", "4", "5" }, span: false);
                Note("远程滚动一格转发几格。3 = 对齐 Windows 本地默认（一格 3 行）；连续快滚会自动加速，最高再乘 3。改后下一次连接生效。");
                Heading("键盘"); Check("全屏时发送系统组合键", nameof(UiSettings.SystemKeys));
                Check("全屏时使用原始键盘输入（试验）", nameof(UiSettings.ForegroundRawInput));
                Note("仅在全屏会话画面获得焦点时生效，目前只支持美式布局。开启后，本机仍处理 Alt+Tab、Win 等系统组合键。");
                Check("把 Ctrl 当 Mac 的 Command（连 Mac 时用）", nameof(UiSettings.MacShortcuts));
                Note("连 macOS 时打开：按 Ctrl+C 就是 Mac 的复制，不用去记 ⌘ 在哪。只换左右 Ctrl，Alt/Shift 不动。");
                Heading("剪贴板");
                Check("接受服务器剪贴板", nameof(UiSettings.AcceptClipboard), span: false);
                Check("向服务器发送剪贴板", nameof(UiSettings.SendClipboard), span: false);
                break;
            case "快捷键":
                Note("触发本地会话快捷操作的修饰键：");
                Check("Ctrl", nameof(UiSettings.Ctrl), span: false); Check("Shift", nameof(UiSettings.Shift), span: false);
                Check("Alt", nameof(UiSettings.Alt), span: false); Check("Win", nameof(UiSettings.Super), span: false);
                var summary = new TextBlock { Name = "ShortcutSummary", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Text2Brush") };
                _settingControls["ShortcutSummary"] = summary;
                Add(summary, true);
                Note("在会话窗口里按下列组合键执行本地操作（不会发给远端）：\n"
                    + "· 松开全部修饰键：解除键盘抓取，退出全屏\n"
                    + "· 修饰键 + G：重新抓取全部键盘输入\n"
                    + "· 修饰键 + Enter：切换全屏\n"
                    + "· 修饰键 + M：最小化会话窗口\n"
                    + "· 修饰键 + 空格：只发送修饰键，方便用户自己组成组合键\n"
                    + "一个修饰键都不勾选时，所有按键原样发给远端。");
                break;
            case "显示":
                Heading("显示模式");
                foreach (string mode in new[] { "窗口", "当前显示器全屏", "全部显示器全屏", "选定显示器全屏" })
                {
                    var radio = new RadioButton { Content = new TextBlock { Text = mode, TextWrapping = TextWrapping.Wrap }, GroupName = "DisplayMode", Foreground = (Brush)FindResource("TextBrush"), IsChecked = _draft.DisplayMode == mode };
                    radio.Checked += (_, _) =>
                    {
                        _draft.DisplayMode = mode;
                        UpdateDependencies();
                        SettingsNotice.Text = mode == "选定显示器全屏"
                            ? "选定显示器全屏尚未接通，会话窗口会按当前显示器全屏并说明。"
                            : "显示模式已选好；点「应用」后，会话窗口的全屏按钮按这个模式切换。";
                    };
                    Add(radio, span: false);
                }
                Check("窗口变化时同步远程分辨率", nameof(UiSettings.RemoteResize));
                Heading("本机显示器布局");
                var map = new Canvas { Height = 118, Background = (Brush)FindResource("CardBrush"), ClipToBounds = true };
                _settingControls["MonitorMap"] = map;
                Add(map, true);
                map.SizeChanged += (_, _) => DrawMonitors(map);
                Note(_monitors.Count == 0
                    ? "无法读取本机显示器，未绘制示例屏幕。"
                    : "位置和大小按本机桌面比例绘制，仅作参考；选定显示器全屏需要多选交互，尚未接通，当前按「当前显示器全屏」处理。");
                break;
            case "杂项":
                Check("共享连接，不断开其他查看器", nameof(UiSettings.Shared)); Check("连接出错后允许重新连接", nameof(UiSettings.Reconnect)); Check("播放服务器音频", nameof(UiSettings.Audio));
                Note("三项都会写进配置并在下一次连接生效。音频需要服务器支持 QEMU 音频扩展，且本机有可用的播放设备；没有声卡时自动关闭，不影响画面和输入。");
                break;
        }
        UpdateDependencies();
    }
    /// <summary>
    /// 安全页的说明文字。必须如实反映「本核心实际编译进去哪些类型」，
    /// 不能让用户勾了 GnuTLS/Nettle 没编进来的项还以为能连。
    /// </summary>
    private string SecurityNote()
    {
        var supported = SecuritySettings.Supported();
        if (supported.Count == 0)
            return "无法从核心读取支持的安全类型；连接时如果安全类型无效会明确报错，不会静默降级。";

        var available = new List<string>();
        if (SecuritySettings.EncryptionSupported(supported, "无加密")) available.Add("无加密");
        if (SecuritySettings.EncryptionSupported(supported, "TLS")) available.Add("TLS");
        if (SecuritySettings.EncryptionSupported(supported, "X.509")) available.Add("X.509");
        if (SecuritySettings.EncryptionSupported(supported, "RSA-AES")) available.Add("RSA-AES");

        return $"本核心支持：{string.Join("、", available)}。"
            + "灰色项不可用，点“应用”后只保存本核心支持的组合。"
            + "证书和 SSH 主机指纹会在连接时弹到地址栏下要求你本人核对，未确认一律拒绝。";
    }

    private void UpdateDependencies()
    {
        void Enable(string property, bool enabled)
        { if (_settingControls.TryGetValue(property, out var control)) control.IsEnabled = enabled; }
        Enable(nameof(UiSettings.Encoding), !_draft.AutoSelect);
        Enable(nameof(UiSettings.Color), !_draft.AutoSelect);
        Enable(nameof(UiSettings.Quality), !_draft.AutoSelect && _draft.Jpeg);
        Enable(nameof(UiSettings.Compression), _draft.CustomCompression);
        var supported = SecuritySettings.Supported();
        void SetEncryption(string property, string name)
        {
            if (_settingControls.TryGetValue(property, out var control) && control is CheckBox box)
            {
                box.IsEnabled = SecuritySettings.EncryptionSupported(supported, name);
                if (!box.IsEnabled) box.IsChecked = false;
            }
        }
        SetEncryption(nameof(UiSettings.EncNone), "无加密");
        SetEncryption(nameof(UiSettings.EncTls), "TLS");
        SetEncryption(nameof(UiSettings.EncX509), "X.509");
        SetEncryption(nameof(UiSettings.EncRsa), "RSA-AES");
        bool useCert = _draft.EncX509 && SecuritySettings.EncryptionSupported(supported, "X.509");
        Enable(nameof(UiSettings.Ca), useCert);
        Enable(nameof(UiSettings.Crl), useCert);
        Enable(nameof(UiSettings.Ca) + "Browse", useCert);
        Enable(nameof(UiSettings.Crl) + "Browse", useCert);

        if (_settingControls.TryGetValue("ShortcutSummary", out var summary))
        {
            var mask = ShortcutHandler.Modifier.None;
            if (_draft.Ctrl) mask |= ShortcutHandler.Modifier.Control;
            if (_draft.Shift) mask |= ShortcutHandler.Modifier.Shift;
            if (_draft.Alt) mask |= ShortcutHandler.Modifier.Alt;
            if (_draft.Super) mask |= ShortcutHandler.Modifier.Super;
            // 显示用 ModifierDisplayString（Super 显示成 Win，与设置页复选框一致）；
            // 存储仍用 ModifierConfigValue（英文名，与原生配置格式一致）。
            string text = ShortcutHandler.ModifierDisplayString(mask);
            ((TextBlock)summary).Text = text.Length == 0
                ? "当前未设置快捷键修饰键：所有按键原样发给远端。"
                : $"当前组合：{text} + 字母键（G 抓取键盘 / M 最小化 / Enter 全屏 / 空格只发修饰键）";
        }
        if (_settingControls.TryGetValue("MonitorMap", out var map)) DrawMonitors((Canvas)map);
    }
    private void ApplySettings_Click(object sender, RoutedEventArgs e)
    {
        if (!IsLevel(_draft.Compression) || !IsLevel(_draft.Quality))
        {
            SelectSettingsCategory("压缩");
            SettingsNotice.Text = "草稿未确认：压缩等级和 JPEG 质量必须是 0–9 的整数。";
            _settingControls[!IsLevel(_draft.Compression) ? nameof(UiSettings.Compression) : nameof(UiSettings.Quality)].Focus();
            return;
        }
        if (_draft.DisplayMode == "选定显示器全屏" && _draft.SelectedMonitors.Count == 0)
        { SelectSettingsCategory("显示"); SettingsNotice.Text = "草稿未确认：请至少选择一台显示器。"; return; }

        // 安全类型：加密 × 认证的笛卡尔积。空串代表一个组合都没选，
        // 这时必须拒绝保存，否则连接阶段会因为「没有任何可用安全类型」失败。
        //
        // **必须在任何 Set 之前算好并校验**：原来这段在 try 块中间，
        // 用户同时改了「仅查看」「编码」等字段再取消所有安全类型时，
        // 前面那些字段已经写进 _configuration 了，提示却说「草稿未确认」。
        // 用户以为什么都没保存，实际下次连接用的是半套配置——排查时
        // 完全对不上。先校验、后写盘，失败就是零改动。
        string security = SecuritySettings.Build(
            _draft.EncNone, _draft.EncTls, _draft.EncX509, _draft.EncRsa,
            _draft.AuthNone, _draft.AuthVnc, _draft.AuthPlain);
        if (security.Length == 0)
        {
            SelectSettingsCategory("安全");
            SettingsNotice.Text = "未应用：当前核心不支持所选组合，请核对加密及认证方式。";
            return;
        }
        var previousTypes = (_configuration.Get("SecurityTypes") ?? "").Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var supported = SecuritySettings.Supported();
        if (previousTypes.Any(name => !supported.Contains(name)) &&
            MessageBox.Show(this, $"原配置含本核心不支持的安全类型。应用后将使用：\n{security}\n请核对加密和认证方式，确认更改吗？",
                "确认安全类型变更", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        // 已接通的字段：仅查看、编码、压缩、JPEG 质量。其余仍在草稿阶段，
        // 提示里必须分开说，不能让用户以为全都生效了。
        var applied = new List<string>();
        try
        {
            ApplyBool("ViewOnly", _draft.ViewOnly, applied, "仅查看");
            ApplyBool("AutoSelect", _draft.AutoSelect, applied, "自动选择编码");
            // 原生键是取反的 NoJPEG；界面勾选"允许 JPEG"对应 NoJPEG=0。
            if ((_configuration.GetBoolean("NoJPEG") ?? false) == _draft.Jpeg)
            {
                _configuration.Set("NoJPEG", _draft.Jpeg ? "0" : "1");
                applied.Add("允许 JPEG");
            }
            ApplyBool("CustomCompressLevel", _draft.CustomCompression, applied, "自定义压缩等级");
            ApplyString("PreferredEncoding", _draft.Encoding, applied, "首选编码");
            ApplyString("CompressLevel", _draft.Compression, applied, "压缩等级");
            ApplyString("QualityLevel", _draft.Quality, applied, "JPEG 质量");
            ApplyBool("AcceptClipboard", _draft.AcceptClipboard, applied, "接受服务器剪贴板");
            ApplyBool("SendClipboard", _draft.SendClipboard, applied, "发送剪贴板");
            ApplyBool("EmulateMiddleButton", _draft.EmulateMiddle, applied, "中键模拟");
            ApplyBool("FullscreenSystemKeys", _draft.SystemKeys, applied, "全屏系统组合键");
            ApplyBool("ForegroundRawInput", _draft.ForegroundRawInput, applied, "全屏原始键盘输入");
            ApplyBool("MacShortcutMapping", _draft.MacShortcuts, applied, "Mac 快捷键映射");
            ApplyBool("AlwaysCursor", _draft.AlwaysCursor, applied, "本地光标");

            ApplyBool("Shared", _draft.Shared, applied, "共享连接");
            ApplyBool("ReconnectOnError", _draft.Reconnect, applied, "断线重连");
            ApplyString("FullScreenMode", _draft.DisplayMode, applied, "显示模式");
            // 显示器选择只在「选定显示器全屏」下有意义；其他模式不写，避免残留脏数据。
            if (_draft.DisplayMode == "选定显示器全屏")
                ApplyString("FullScreenSelectedMonitors", SerializeSelectedMonitors(), applied, "选定显示器");
            ApplyBool("RemoteResize", _draft.RemoteResize, applied, "同步远程分辨率");
            ApplyBool("Audio", _draft.Audio, applied, "播放服务器音频");
            // 滚轮乘数：只允许 1–5，非法值一律回 3（与连接时的 Clamp 一致）。
            {
                string wheel = _draft.WheelMultiplier;
                if (!int.TryParse(wheel, out int w) || w < 1 || w > 5) wheel = "3";
                ApplyString("WheelMultiplier", wheel, applied, "滚轮放大倍数");
            }

            // security 已在上面校验通过（空串早就 return 了）。
            ApplyString("SecurityTypes", security, applied, "安全类型");
            ApplyString("X509CA", _draft.Ca, applied, "CA 证书");
            ApplyString("X509CRL", _draft.Crl, applied, "证书吊销列表");

            // 快捷键修饰键：勾哪几个就存哪几个，空串表示不拦截任何按键。
            var modifiers = ShortcutHandler.Modifier.None;
            if (_draft.Ctrl) modifiers |= ShortcutHandler.Modifier.Control;
            if (_draft.Shift) modifiers |= ShortcutHandler.Modifier.Shift;
            if (_draft.Alt) modifiers |= ShortcutHandler.Modifier.Alt;
            if (_draft.Super) modifiers |= ShortcutHandler.Modifier.Super;
            ApplyString("ShortcutModifiers", ShortcutHandler.ModifierConfigValue(modifiers),
                applied, "快捷键修饰键");
        }
        catch (InvalidDataException)
        {
            // _configuration.Set 逐个执行、每个自身事务，但多个 Set
            // 之间不是原子的。中途超限时前面已成功的字段已经写进去了，
            // 这里必须如实说明，不能骗用户「没有应用任何设置」——
            // 否则下次连接用的是半套配置，排查时完全对不上。
            SettingsNotice.Text = applied.Count == 0
                ? "配置已达到大小上限，本次没有应用任何设置。"
                : $"配置已达到大小上限，只应用了部分设置：{string.Join("、", applied)}。"
                  + "请减少改动后重试。";
            return;
        }

        /* 落盘（#68 补修）：设置此前只改内存，重启即丢——用户以为存好了，
           下次启动又回到默认值。现在写进用户数据目录的 settings.tigervnc。
           不变量：保存成功 ⇒ 文件内容 == 当前内存配置（SettingsStore 内
           用同一份 Serialize，不另算一遍，避免两处逻辑漂移）。
           保存失败必须告诉用户「没存上，重启会丢」，不能静默。 */
        bool saved = TrySaveSettings();
        string changedText = applied.Count == 0
            ? "界面值和已保存的配置一致，没有需要应用的改动。"
            : string.Join("、", applied);
        if (!saved)
            SettingsNotice.Text = $"已应用到本次会话（{changedText}），但**保存到磁盘失败**：重启后这些设置会丢失。请检查安装目录是否可写。";
        else if (applied.Count == 0)
            SettingsNotice.Text = "界面值和已保存的配置一致，没有需要应用的改动。";
        else if (_sessionWindow is not null)
            SettingsNotice.Text = $"已保存 {changedText}。编码、音频和安全类型需要重新连接才会重新协商。";
        else
            SettingsNotice.Text = $"已应用并保存 {changedText}，下一次连接生效；可另存为配置。";

        void ApplyBool(string key, bool value, List<string> changed, string label)
        {
            // 默认值必须和连接时读取的方向**完全一致**，否则「首次关闭」
            // 这类操作会被当成「没变化」直接丢掉。
            //
            // 具体场景：配置里没有 AcceptClipboard 这个键时，
            //   连接时读的是  GetBoolean("AcceptClipboard") ?? true  → 开
            //   这里原来读的是 GetBoolean(key) ?? false               → 关
            // 用户在设置页取消勾选（期望关），ApplyBool 判断「当前 false
            // 已经是关，不用写」，于是**根本没落盘**；下次连接又按 ?? true
            // 打开了。用户点了几次都关不掉，只能手工改配置文件。
            // AutoSelect / AlwaysCursor / Audio / ReconnectOnError /
            // RemoteResize / SendClipboard 全是同一个坑。
            bool current = _configuration.GetBoolean(key) ?? DefaultBool(key);
            if (current == value) return;
            _configuration.Set(key, value ? "1" : "0");
            changed.Add(label);
        }
        void ApplyString(string key, string value, List<string> changed, string label)
        {
            if (string.Equals(_configuration.Get(key) ?? "", value, StringComparison.Ordinal)) return;
            _configuration.Set(key, value);
            changed.Add(label);
        }
    }
    private static bool IsLevel(string value) => value.Length == 1 && value[0] is >= '0' and <= '9';

    /// <summary>
    /// 布尔设置的「未配置」默认值。
    ///
    /// 唯一来源必须和连接时的读取保持一致（见 <see cref="ConnectAsync"/>
    /// 里的 <c>GetBoolean(...) ?? true</c>）。两处不一致就会出现
    /// 「设置页关不掉」——ApplyBool 以为没变化、不写盘，连接时又按
    /// true 打开。新增布尔键时必须同步加到这里。
    /// </summary>
    private static bool DefaultBool(string key) => key switch
    {
        "AcceptClipboard" or "SendClipboard" or "AlwaysCursor"
            or "ReconnectOnError" or "RemoteResize" or "Audio"
            or "AutoSelect" or "Shared" => true,
        // Mac 快捷键映射默认开启（2026-12-29 用户拍板）：主要场景连 Mac，
        // Ctrl 自动转 Command 是符合直觉的；连 Windows/Linux 时在设置页
        // 手动关掉即可。
                "MacShortcutMapping" => true,
        // 显式 false 组（2026-12-29 A1 全键核对）：这些键连接读取 ?? false，
        // 必须与 DefaultBool 一致——不显式列出的键会被兜底吞掉，
        // 将来改兜底或误挪组时没有锚点可查（ApplyBool 坑家族预防）。
        "ViewOnly" or "EmulateMiddleButton" or "FullscreenSystemKeys"
            or "ForegroundRawInput" or "NoJPEG" or "CustomCompressLevel" => false,
        _ => false,
    };

    /// <summary>
    /// 解析配置里的 <c>FullScreenSelectedMonitors</c>（逗号分隔的显示器编号，1 起）。
    /// 非法项直接跳过——宁可少选也不要因为一个坏值整份失效。
    /// </summary>
    private static int[] ParseMonitorIndices(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<int>();
        var indices = new List<int>();
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(part, out int index) && index >= 1 && index <= 64 && !indices.Contains(index))
                indices.Add(index);
        return indices.ToArray();
    }

    /// <summary>
    /// 把界面上选中的显示器（按 Device 名记录）翻成配置里的序号串（1 起）。
    /// 顺序必须和 <see cref="_monitors"/> 一致，否则全屏会贴到错误的屏幕上。
    /// </summary>
    private string SerializeSelectedMonitors()
    {
        var indices = new List<int>();
        for (int i = 0; i < _monitors.Count; i++)
            if (_draft.SelectedMonitors.Contains(_monitors[i].Device))
                indices.Add(i + 1);
        return string.Join(",", indices);
    }
    private void SelectSettingsCategory(string category)
    {
        foreach (RadioButton tab in SettingsTabs.Children)
            if ((string)tab.Tag == category) { tab.IsChecked = true; break; }
    }
    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        _draft = new UiSettings();
        if (_monitors.Count > 0) _draft.SelectedMonitors.Add(_monitors[0].Device);
        RenderSettings();
        SettingsNotice.Text = "默认值已填入界面；实际连接设置未改变。";
    }

    /// <summary>
    /// 把当前配置落盘到用户数据目录。成功返回 true。
    ///
    /// <para>失败时<b>只记日志不抛</b>——设置保存失败不该让程序崩，
    /// 但必须让调用方知道（界面要提示「没存上，重启会丢」）。</para>
    /// </summary>
    private bool TrySaveSettings()
    {
        try
        {
            SettingsStore.Save(_configuration);
            return true;
        }
        catch (Exception ex)
        {
            RunLog.Error("[settings] 保存设置失败：" + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    private sealed record MonitorInfo(string Device, int X, int Y, int Width, int Height);

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct NativeMonitorInfo
    { public int Size; public NativeRect Monitor; public NativeRect Work; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; }
    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);
    private void ReadMonitors()
    {
        // 只读显示拓扑；不调用更改分辨率、注册表或系统设置的接口。
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, dc, rect, data) =>
            {
                var info = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>(), Device = "" };
                if (GetMonitorInfo(monitor, ref info) && info.Monitor.Right > info.Monitor.Left && info.Monitor.Bottom > info.Monitor.Top)
                    _monitors.Add(new MonitorInfo(info.Device, info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top));
                return true;
            }, IntPtr.Zero);
            if (_monitors.Count > 0) _draft.SelectedMonitors.Add(_monitors[0].Device);
        }
        catch (Exception ex) { RunLog.Warn($"[monitor] {ex.GetType().Name}"); }
    }
    private void DrawMonitors(Canvas canvas)
    {
        canvas.Children.Clear();
        if (_monitors.Count == 0 || canvas.ActualWidth < 1) return;
        int left = _monitors.Min(m => m.X), top = _monitors.Min(m => m.Y);
        int width = _monitors.Max(m => m.X + m.Width) - left, height = _monitors.Max(m => m.Y + m.Height) - top;
        double scale = Math.Min((canvas.ActualWidth - 12) / width, (canvas.Height - 12) / height);
        double offsetX = (canvas.ActualWidth - width * scale) / 2, offsetY = (canvas.Height - height * scale) / 2;
        for (int i = 0; i < _monitors.Count; i++)
        {
            var monitor = _monitors[i];
            bool selected = _draft.SelectedMonitors.Contains(monitor.Device);
            var toggle = new ToggleButton
            {
                Style = (Style)FindResource("DarkToggle"),
                Margin = new Thickness(0),
                Content = new TextBlock { Text = $"{i + 1}\n{monitor.Width} × {monitor.Height}", TextAlignment = TextAlignment.Center, FontSize = 10 },
                IsChecked = selected,
                IsEnabled = _draft.DisplayMode == "选定显示器全屏",
                Width = Math.Max(1, monitor.Width * scale), Height = Math.Max(1, monitor.Height * scale),
                Foreground = (Brush)FindResource("TextBrush"),
                Background = (Brush)FindResource(selected ? "AccentSoftBrush" : "CardHoverBrush"),
                BorderBrush = (Brush)FindResource(selected ? "AccentBrush" : "Stroke2Brush"), BorderThickness = new Thickness(2),
                ToolTip = $"显示器 {i + 1} · {monitor.Width} × {monitor.Height}",
            };
            AutomationProperties.SetName(toggle, (string)toggle.ToolTip);
            toggle.Click += (_, _) =>
            {
                if (toggle.IsChecked == true) _draft.SelectedMonitors.Add(monitor.Device); else _draft.SelectedMonitors.Remove(monitor.Device);
                DrawMonitors(canvas);
                SettingsNotice.Text = "显示器选择已保留在草稿，尚未应用到会话。";
            };
            Canvas.SetLeft(toggle, offsetX + (monitor.X - left) * scale);
            Canvas.SetTop(toggle, offsetY + (monitor.Y - top) * scale);
            canvas.Children.Add(toggle);
        }
    }

    private static readonly IReadOnlyDictionary<string, string> IconPaths = new Dictionary<string, string>
    {
        ["connect"] = "M5,12 H19 M14,7 L19,12 14,17",
        ["cancel"] = "M6,6 L18,18 M18,6 L6,18",
        ["history"] = "M3,10 A9,9 0 1 1 5,18 M3,4 V10 H9 M12,7 V12 L15,14",
        ["all"] = "M4,5 H20 M4,12 H20 M4,19 H20",
        ["settings"] = "M4,7 H20 M4,17 H20 M9,4 V10 M15,14 V20",
        ["info"] = "M12,11 V17 M12,7 V7.1 M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12",
        ["file"] = "M14,3 H5 V21 H19 V8 L14,3 V8 H19 M8,13 H16 M8,17 H13",
        ["save"] = "M4,3 H17 L21,7 V21 H3 V3 H4 M7,3 V9 H17 V3 M7,21 V13 H17 V21",
        ["delete"] = "M3,6 H21 M9,6 V3 H15 V6 M6,6 L7,21 H17 L18,6 M10,10 V17 M14,10 V17",
        ["edit"] = "M4,16 L16,4 20,8 8,20 H4 V16 M13,7 L17,11",
        ["refresh"] = "M20,7 V12 H15 M4,17 V12 H9 M5,8 A8,8 0 0 1 18,5 L20,8 M4,16 L6,19 A8,8 0 0 0 19,16",
        ["check"] = "M5,12 L9,16 19,6",
        // 本机共享：一块屏幕 + 向外发的信号弧。
        ["share"] = "M3,5 H15 V15 H3 Z M7,19 H11 M9,15 V19 M17,7 A6,6 0 0 1 17,13 M19,4 A10,10 0 0 1 19,16",
    };
    private void SetButton(Button button, string label, string icon) => SetLabel(button, label, icon);
    private void SetLabel(ContentControl control, string label, string icon)
        => SetLabel(control, label, icon, withUpdateBadge: false);

    /// <summary>导航项上的更新红点（#69）：有新版本时给「更新与关于」亮红点。</summary>
    private System.Windows.Shapes.Ellipse? _updateBadge;

    private void SetLabel(ContentControl control, string label, string icon, bool withUpdateBadge)
    {
        // 图标和文字必须显式垂直居中，否则两者基线不一致——按不同字体
        // 度量算出来的行高不同，看起来就是「文字没和图标对齐」。
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var path = new ShapePath
        {
            // 图标统一 16px、线宽 1.6：14px 时不同图标的视觉重量差太多
            // （横线类看着细、圆点类看着粗），统一到 16 才整齐。
            // 字体字号也在这里显式写死 13，不靠控件继承——NavButton 是 13、
            // NavToolButton 是 12，继承会让「载入配置」比「最近连接」小一号。
            Data = Geometry.Parse(IconPaths[icon]), Width = 16, Height = 16, Stretch = Stretch.Uniform,
            StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            // 保留等比缩放，但不让较窄的图标在 16 单位的占位内向右居中。
            HorizontalAlignment = HorizontalAlignment.Left,
            Focusable = false, IsHitTestVisible = false,
        };
        path.SetBinding(ShapePath.StrokeProperty, new System.Windows.Data.Binding("Foreground") { Source = control });
        panel.Children.Add(path);
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        if (withUpdateBadge)
        {
            /* 不变量（可判定）：红点只在「已确认存在更新且用户尚未看过更新页」时
               可见；进过更新与关于页后红点消失。红点是提示入口，不是状态存储——
               真正的「是否更新过」判断永远以版本比较（HasUpdate）为准。

               红点本体在**模板里**（NavButton 模板的 UpdateBadge 槽，
               Grid 绝对定位在按钮右上角），不在内容里——放内容里会压住
               「更新与关于」的最后一个字（2026-12-23 反馈）。

               模板槽在**首次调用 SetLabel 时还没应用**（构造函数早于
               模板展开），所以这里不急着取——由 ShowUpdateBadge 在
               真正要显示时现取（那时模板早已就绪）。 */
        }
        control.Content = panel;
        AutomationProperties.SetName(control, label);
    }

    /// <summary>
    /// 亮/灭更新红点。show=true 只在真的有新版本时由更新检查结果调用；
    /// 进入更新与关于页时清掉（用户已经看到了）。
    /// </summary>
    internal void ShowUpdateBadge(bool show)
    {
        /* 懒取模板槽：构造函数里模板还没展开，那时 FindName 返回 null。
           到这里（用户点了更新检查之后）模板一定就绪了。
           找不到就说明模板被改过——这时不该崩，只是不显示红点，
           用户仍能从「更新与关于」页里看到版本信息。 */
        _updateBadge ??= NavAbout.Template?.FindName("UpdateBadge", NavAbout) as System.Windows.Shapes.Ellipse;
        RunLog.Info($"[update] ShowUpdateBadge({show}): 模板槽={(_updateBadge is not null ? "找到" : "**没找到**")} template={NavAbout.Template?.ToString() ?? "null"}");
        if (_updateBadge is null) return;
        if (_updateBadge.Visibility != Visibility.Visible)
            AutomationProperties.SetName(_updateBadge, "有可用更新");
        _updateBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
}
