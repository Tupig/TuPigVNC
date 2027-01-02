using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TuPigVNC.Wpf.Services;

namespace TuPigVNC.Wpf;

public partial class SessionWindow : Window
{
    private void FileTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (_viewOnly || _closing) return;
        new Dialogs.SftpDialog { Owner = this }.ShowDialog();
    }

    /// <summary>
    /// 手动发送剪贴板（活 2D）。三态禁用（大脑审核）：viewOnly / 关发送 /
    /// 会话断开——前两个在按钮 IsEnabled 上，断开时整窗工具栏本就失效。
    /// 点击反馈写状态栏，文案由 ClipboardBridge.SendFeedback（纯函数）
    /// 按可观测事实分类：null=没东西可发，其余按事实给整句。
    /// </summary>
    private void SendClipboard_Click(object sender, RoutedEventArgs e)
    {
        string? feedback = _clipboard.SendClipboardNow();
        StatusText.Text = feedback switch
        {
            null => "剪贴板里没有可发送的文本。",
            // 空串分支已删：SendClipboardNow() 现在只返回 null 或非空串
            // （未发送由 SendFeedback 返回带原因的整句），空串是旧契约残留。
            _ => feedback,
        };
    }

    private readonly VncSession _session;
    private readonly bool _viewOnly;

    /// <summary>
    /// macOS 快捷键映射：开了之后把 Windows 的 Ctrl 当 Command 发，
    /// 这样用户按 Ctrl+C 就是 Mac 的复制，不用去记 ⌘ 在哪。
    /// </summary>
    private readonly bool _macShortcuts;
    private readonly ClipboardBridge _clipboard;
    private readonly MiddleButtonEmulator? _middle;
    private readonly PointerThrottle _pointer;
    /// <summary>滚轮幅度放大器：对端（尤其 macOS 屏幕共享）对一格的响应
    /// 幅度小于本地，客户端按乘数+加速放大。见 WheelAmplifier 不变量。</summary>
    private readonly WheelAmplifier _wheelAmp;
    private readonly KeyboardGrabber? _grabber;
    private ForegroundRawKeyboard? _rawKeyboard;
    private bool _rawNoticeShown;
    private readonly Dictionary<Key, uint> _rawRecordedKeys = new();
    private readonly ShortcutHandler? _shortcut;
    private readonly bool _alwaysCursor;
    /// <summary>光标回退形态（issue #80 接线，2026-12-29）：对端没发
    /// 自定义光标（或光标数据非法）时用哪种。「圆点」= 小实心圆，
    /// 「系统」= 系统箭头。其他值一律按系统处理。</summary>
    private readonly bool _dotCursor;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _middleTimer;
    private readonly DispatcherTimer _statsTimer;
    /// <summary>Dispatcher 忙闲度探针（#65）：量 UI 线程被占用的程度。</summary>
    private readonly Services.DispatcherLoadProbe _dispatcherLoad;
    // 测试钩子：注入状态来源；生产中为 null，仍从核心读取，不改变行为。
    internal Func<uint>? AppleChannelStateOverrideForTest { get; set; }
    private (uint Updates, uint Pixels, ulong Bytes, ulong BitsPerSecond) _lastStats;
    private long _lastStatsTicks;

    /// <summary>性能浮层是否展开（默认收起，只显示一行）。</summary>
    private bool _statsExpanded;

    /// <summary>
    /// 浮层收起时的 perf 快照计数器：每秒 +1，到 10 才真正写一条。
    ///
    /// 为什么要这个：每秒一条让日志 1 小时涨到 7MB（[perf] 占 55%），
    /// 真出问题时要在几千行噪音里捞线索。收起时 10 秒一条体积降 90%，
    /// 展开时仍每秒一条（基线对比需要密度）。
    /// </summary>
    private int _perfSnapshotTick;

    /// <summary>浮层是否可见（默认可见）。</summary>
    private bool _statsVisible = true;

    /// <summary>RTT 测量的倒计数器：每 N 次刷新发一次 fence，别每次都发。</summary>
    private int _rttCountdown;

    /// <summary>RTT 状态日志去重：0=测量中, 1=已测到, 2=不支持。变了才记日志。</summary>
    private int rttStatusLogged;

    /// <summary>会话录制器。null 表示没在录。</summary>
    private SessionRecorder? _recorder;
    private readonly HashSet<int> _keys = new();
    private WriteableBitmap? _bitmap;

    /// <summary>整帧像素缓冲（BGRX）。脏矩形只更新其中变化的部分。</summary>
    private byte[]? _frameBuffer;
    /// <summary>录制脏矩形用的复用缓冲（见 RecordRegion）。</summary>
    private byte[]? _regionBuffer;
    private int _frameWidth;
    private int _frameHeight;

    /// <summary>
    /// 本渲染周期内积累的脏矩形。核心线程写、UI 线程读，必须加锁。
    /// 4K 下整帧 33MB，只搬变化区域能省掉绝大部分拷贝。
    /// </summary>
    private readonly List<Int32Rect> _dirtyRects = new();
    private readonly object _dirtyLock = new();

    /// <summary>
    /// 拖影诊断（2026-12-25）：记录鼠标按住期间服务端下发的矩形序列。
    /// 用来判定「拖动时的画面残留」是服务端漏发旧位置，还是客户端显示层问题。
    /// </summary>
    private readonly Services.DragGhostDiagnostics _dragGhost = new();

    /// <summary>
    /// 拖影兜底（2026-12-25）：检测到「服务端这帧没覆盖上一帧更新过的区域」
    /// 就请求一次重发，把旧位置的残留像素刷掉。
    /// </summary>
    private readonly Services.GhostRefreshController _ghostFix = new();

    /// <summary>
    /// #65 性能诊断。单帧/单批指标与会话累计指标严格分开，
    /// 每个字段名自带口径，避免再把累计值当单帧值用。
    /// </summary>
    private readonly PerformanceDiagnostics _perf = new();

    private bool _closing;
    private bool _closed;
    private bool _fullscreen;

    /// <summary>画面缩放模式。点工具栏「大小」按钮在三种之间循环。</summary>
    /// <summary>
    /// 缩放模式。internal 是为了让 e2e 测试能直接验证
    /// <see cref="MapViewToBitmap"/>——这条坐标映射逻辑没有其他可测入口。
    /// </summary>
    internal enum ScaleMode
    {
        /// <summary>等比缩放，完整显示（可能留黑边）。默认。</summary>
        Fit,
        /// <summary>拉伸填满窗口，宽高比不同会变形——但边缘内容都在，
        /// 不会像裁切那样丢菜单/任务栏。服务器不支持改分辨率时用它填满。</summary>
        Fill,
        /// <summary>一个远程像素对一个 WPF 单位，可滚动。</summary>
        Original,
    }

    private ScaleMode _scaleMode = ScaleMode.Fit;
    /// <summary>进入全屏前的缩放模式，退出全屏时恢复。</summary>
    private ScaleMode _scaleModeBeforeFullscreen = ScaleMode.Fit;
    private WindowState _windowedState;
    private Rect? _windowedBounds;
    private readonly string _displayMode;
    private readonly IReadOnlyCollection<int> _selectedMonitors;
    private readonly bool _remoteResize;
    private readonly DispatcherTimer _resizeTimer;
    private string _fullscreenNotice = "";
    internal string? TerminationError { get; private set; }

    /// <summary>
    /// 会话因致命错误结束时，这条错误是否值得自动重连。
    /// 网络断线→true；协议/认证/安全类型不支持→false（重试也没用，
    /// 只会变成死循环）。见 <see cref="Services.ReconnectPolicy.IsRetryable"/>。
    /// </summary>
    internal bool TerminationRetryable { get; private set; }

    /// <summary>
    /// 是否已经收到过至少一帧画面。用来区分「握手阶段的失败」和「运行中
    /// 断线」：握手没完成就失败，重试也是连同一台服务器、同样失败，绝不
    /// 该自动重连——不管错误消息看起来像不像网络断线。
    /// </summary>
    private bool _receivedFrame;

    private ushort _buttons;
    private (int X, int Y) _lastPoint;

    internal SessionWindow(VncSession session, string name, bool viewOnly)
        : this(session, name, viewOnly, acceptClipboard: true, sendClipboard: true,
            emulateMiddle: false, grabSystemKeys: false)
    {
    }

    internal SessionWindow(VncSession session, string name, bool viewOnly,
        bool acceptClipboard, bool sendClipboard, bool emulateMiddle, bool grabSystemKeys,
        bool alwaysCursor = true, string displayMode = "窗口",
        ShortcutHandler.Modifier shortcutModifiers = ShortcutHandler.Modifier.None,
        IReadOnlyCollection<int>? selectedMonitors = null, bool remoteResize = false,
        int pointerEventInterval = 17, bool foregroundRawInput = false,
        bool macShortcuts = false, int wheelMultiplier = 3, string cursorType = "系统")
    {
        InitializeComponent();
        // 工具栏按钮点击后焦点圈滞留（2026-12-29 用户报告）：WPF 按钮被
        // 点击即拿键盘焦点，不点别处圈一直在；且焦点不在 DesktopImage 上
        // 时部分键盘路径会断。统一处理：任何按钮点完把焦点还给远程画面。
        // 用 AddHandler 挂 ButtonBase.Click 路由事件，覆盖工具栏全部按钮
        // （性能/刷新/全屏/录制/断开…），以后加按钮自动带这条行为。
        AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
            new RoutedEventHandler((_, _) =>
            {
                if (!_closing && DesktopImage.Visibility == Visibility.Visible)
                    DesktopImage.Focus();
            }), handledEventsToo: true);
        // 滚轮乘数：0/负数/超界由 WheelAmplifier 钳回 3（放大变吞格是缺陷）。
        _wheelAmp = new WheelAmplifier(wheelMultiplier);
        _session = session;
        _viewOnly = viewOnly;
        _macShortcuts = macShortcuts;
        // 2026-12-28 用户要求屏蔽这两个入口（XAML 里 Visibility=Collapsed）。
        // 原 viewOnly 可见性逻辑删掉——屏蔽是全局的，不受 viewOnly 翻回 Visible。
        // 活 2 三态禁用①注释失效同步删除：按钮都不显示了，禁用态无意义。
        _alwaysCursor = alwaysCursor;
        _dotCursor = cursorType == "圆点";
        _displayMode = displayMode;
        _selectedMonitors = selectedMonitors ?? Array.Empty<int>();
        _remoteResize = remoteResize && !viewOnly;
        // 远程调整大小限速：原版是 100ms 一次，避免拖拽窗口时
        // 每像素都发一个 SetDesktopSize。用局部变量避免「可能为空」的警告。
        DispatcherTimer? resizeTimer = null;
        resizeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100),
            DispatcherPriority.Background, (_, _) => { resizeTimer?.Stop(); PushRemoteSize(); }, Dispatcher);
        // 4 参构造会自动 Start。不立刻停的话，窗口构造约 100ms 后就
        // 触发一次 PushRemoteSize——那时首帧可能已经到了，会给服务器
        // 发一条用户没操作的 SetDesktopSize，把远程分辨率改成当前视口。
        resizeTimer.Stop();
        _resizeTimer = resizeTimer;
        // 修饰键组合来自设置；空组合表示不拦截任何按键（全部直接发给远端）。
        if (shortcutModifiers != ShortcutHandler.Modifier.None)
        {
            _shortcut = new ShortcutHandler();
            _shortcut.SetModifiers(shortcutModifiers);
        }
        _clipboard = new ClipboardBridge(session, viewOnly, acceptClipboard, sendClipboard, Dispatcher);
        _clipboard.UnsupportedLocalContent += message => StatusText.Text = message;
        // 活 2 三态禁用②：随按钮屏蔽（2026-12-28）一并失效——按钮不显示，
        // 禁用态无意义。send 开关仍约束自动同步路径（ClipboardBridge 内部）。
        // 鼠标限速：按键变化立即发，纯移动按 PointerEventInterval 合并。
        // 录制挂在「实际发送」这条路径上而不是 MouseMove 上：MouseMove 的
        // 频率是鼠标回报率（1000Hz 很常见），录制它会让录像体积膨胀约
        // 17 倍，而且录的是「没合并过的原始轨迹」，和实际发给远端的
        // 事件对不上。
        _pointer = new PointerThrottle(
            SendPointerAndRecord,
            pointerEventInterval, Dispatcher);
        if (emulateMiddle && !viewOnly)
        {
            _middleTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(MiddleButtonEmulator.TimeoutMs),
                DispatcherPriority.Input, (_, _) => { _middleTimer!.Stop(); _middle?.HandleTimeout(); }, Dispatcher);
            _middleTimer.Stop();   // 4 参构造会自动 Start，先停掉，等状态机真正延迟时才启动
            _middle = new MiddleButtonEmulator(
                SendPointerAndRecord,
                _ => _middleTimer.Start(),
                () => _middleTimer.Stop());
        }
        else _middleTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher);

        // 全屏接管系统组合键：只有本窗口全屏且是前台窗口时才拦，别的时候完全放行。
        if (foregroundRawInput && !viewOnly)
        {
            SourceInitialized += (_, _) =>
            {
                if (PresentationSource.FromVisual(this) is HwndSource source)
                    _rawKeyboard = new ForegroundRawKeyboard(source, CanUseRawKeyboard,
                        (key, scan, down) => ForwardPhysicalKey(key, down, scan), ResetKeyboardInput);
            };
            DesktopImage.IsKeyboardFocusedChanged += (_, _) =>
            {
                // 失焦立即停止；取得焦点时等本次 WPF 按键分发结束再切换来源。
                if (!DesktopImage.IsKeyboardFocused) UpdateRawKeyboard();
                else Dispatcher.InvokeAsync(UpdateRawKeyboard, DispatcherPriority.Background);
            };
        }
        if (grabSystemKeys && !viewOnly && !foregroundRawInput)
            _grabber = new KeyboardGrabber(
                (key, down) => ForwardGrabbedKey(key, down),
                () => _fullscreen && IsActive && !_closing);
        Title = $"{name} — TuPigVNC";
        ConnectionText.Text = viewOnly ? $"{name} · 仅查看" : name;
        /* 定时器间隔为正，渲染操作在 UI 线程执行。
           8ms 是现有设置，不保证实际刷新率；调度延迟和绘制成本均会影响结果。
           历史输入到画面的数据没有建立因果关联，不能用于评估收益。 */
        const int RenderIntervalMs = 8;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(RenderIntervalMs),
            DispatcherPriority.Render, (_, _) => RenderFrame(), Dispatcher);
        // 网络统计 1 秒刷新一次：太频繁只会让界面抖动，看不出趋势。
        _statsTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => RefreshStats(), Dispatcher);
        // Dispatcher 忙闲度探针（#65）：每秒采一次「最低优先级回调的排队延迟」，
        // 直接反映 UI 线程有多忙。渲染耗时和核心耗时都测不到非渲染部分的阻塞。
        _dispatcherLoad = new Services.DispatcherLoadProbe(Dispatcher);
        // 不变量：即使一直没有首帧，也必须轮询通道状态并显示降级提示；
        // 统计数字仍等首帧后才更新。四参构造已自动启动计时器。
        SourceInitialized += (_, _) => App.ApplyDarkTitleBar(this);
        SourceInitialized += (_, _) => _clipboard.Start(this);
        Loaded += (_, _) => DesktopImage.Focus();
        Activated += Window_Activated;
        // 窗口尺寸变化时，如果开了远程调整大小就把新尺寸发给服务器。
        // 用 ClientSize 而不是 Window 尺寸：边框不算进远程桌面。
        SizeChanged += Window_SizeChanged;
        _session.Error += OnError;
        _session.CursorChanged += OnRemoteCursor;
        _session.Bell += OnRemoteBell;
        _session.NameChanged += OnRemoteName;
        // 核心线程记录脏矩形，UI 线程由定时器驱动渲染。
        _session.FrameUpdate += OnFrameUpdate;
        if (_session.FatalError is { } reason) OnError(reason, true);

        // 定时器轮询首帧并处理后续脏矩形。
        _timer.Start();
    }

    /// <summary>服务器响铃。原版就是系统提示音，不自定义音效。</summary>
    private void OnRemoteBell() => Dispatcher.BeginInvoke(() =>
    {
        if (!_closing) System.Media.SystemSounds.Beep.Play();
    });

    /// <summary>桌面名称改变（比如服务器重启换了名字）。标题要跟着变，不能一直显示旧名。</summary>
    private void OnRemoteName(string name) => Dispatcher.BeginInvoke(() =>
    {
        if (_closing || string.IsNullOrWhiteSpace(name)) return;
        Title = $"{name} — TuPigVNC";
        ConnectionText.Text = _viewOnly ? $"{name} · 仅查看" : name;
        System.Windows.Automation.AutomationProperties.SetName(ConnectionText, name);
    });

    /// <summary>
    /// 远端光标形状。服务器给了自定义光标就用它替换本机鼠标指针，
    /// 热点按原版语义对齐；空光标表示恢复系统默认。
    /// </summary>
    private void OnRemoteCursor(int width, int height, int hotX, int hotY, byte[] rgba)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing) return;
            // 关掉"显示本地光标"时不接管指针，交给系统默认。
            if (!_alwaysCursor) { Cursor = null; return; }
            try
            {
                Cursor = width <= 0 || height <= 0 || rgba.Length < (long)width * height * 4
                    ? FallbackCursor()
                    : BuildCursor(width, height, hotX, hotY, rgba);
            }
            catch (Exception ex)
            {
                // 自定义光标失败不影响画面和输入，退回配置的回退形态。
                RunLog.Warn($"[cursor] {ex.GetType().Name}");
                Cursor = FallbackCursor();
            }
        });
    }

    /// <summary>光标回退形态：圆点（配置选「圆点」时）或系统箭头。</summary>
    private System.Windows.Input.Cursor FallbackCursor()
    {
        if (!_dotCursor) return System.Windows.Input.Cursors.Arrow;
        // 12×12 实心圆（.cur 流）：WPF 只吃 .cur，用内置 Cross/Hand 都不像
        // 「圆点」，直接构造一个小圆位图。构造失败退回箭头（防御不外抛）。
        try
        {
            const int size = 12;
            var pixels = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    // 圆心 (6,6) 半径 5：内部实心黑、边缘 1px 白描边（深浅背景都可见）
                    double d = Math.Sqrt((x - 5.5) * (x - 5.5) + (y - 5.5) * (y - 5.5));
                    int i = (y * size + x) * 4;
                    if (d <= 4.0) { pixels[i] = 0; pixels[i + 1] = 0; pixels[i + 2] = 0; pixels[i + 3] = 255; }
                    else if (d <= 5.0) { pixels[i] = 255; pixels[i + 1] = 255; pixels[i + 2] = 255; pixels[i + 3] = 255; }
                }
            // 走 BuildCursor 同款 .cur 流构造（Cursor 没有 (source,x,y) 构造，
            // 只吃 .cur 流——RemoteCursorImage.BuildCursorStream 现成）。
            var stream = RemoteCursorImage.BuildCursorStream(size, size, 6, 6, pixels);
            return new System.Windows.Input.Cursor(stream);
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[cursor] 圆点构造失败退回箭头：{ex.GetType().Name}");
            return System.Windows.Input.Cursors.Arrow;
        }
    }

    private static System.Windows.Input.Cursor BuildCursor(int width, int height,
        int hotX, int hotY, byte[] rgba)
    {
        // WPF 的 Cursor 只吃 .cur 流，不能直接塞位图。
        // 转成 32 位 DIB 再用 CreateIconIndirect 造 HICON，最后包成 Cursor。
        var stream = RemoteCursorImage.BuildCursorStream(width, height, hotX, hotY, rgba);
        return new System.Windows.Input.Cursor(stream);
    }

    private void OnError(string message, bool fatal)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing) return;
            StatusText.Text = message;
            if (fatal)
            {
                TerminationError = message;
                // 握手阶段（还没收到任何画面）的失败一律不重连：重试也是
                // 连同一台服务器、同样失败。只有「已经正常出画、之后才断」
                // 才值得按网络断线重连。这比只看错误消息文本可靠——
                // 服务器直接关连接时客户端只会看到 End of stream，分不清
                // 是网络抖动还是「服务器根本不支持我们」。
                TerminationRetryable = _receivedFrame
                    && Services.ReconnectPolicy.IsRetryable(message);
                // 断连原因写进日志：排查「连上就断」时，这行是关键证据
                // （到底是什么错误、出画了没有、会不会自动重连）。
                RunLog.Error($"会话终止：{message}（fatal=1, 已出画={_receivedFrame}, "
                    + $"将重连={TerminationRetryable}）");
                Close();
            }
        }));
    }

    /// <summary>
    /// 把一块刚画到屏幕上的区域录进录像。
    /// 从 _frameBuffer 里抠出这块的像素（BGRX），交给录制器。
    /// 录制失败不能影响画面显示——直接吞掉异常。
    /// </summary>
    private void RecordRegion(int x, int y, int w, int h)
    {
        if (_recorder is null || _frameBuffer is null) return;
        if (w <= 0 || h <= 0) return;

        try
        {
            int stride = _frameWidth * 4;
            // 复用缓冲：这是逐帧、逐脏矩形调用的热路径，每帧 new 一块
            // 几十 MB 的数组会把 GC 打爆。按最大脏区扩容，之后原地覆盖。
            long need = (long)w * h * 4;
            if (_regionBuffer is null || _regionBuffer.LongLength < need)
                _regionBuffer = new byte[need];
            var region = _regionBuffer;
            for (int row = 0; row < h; row++)
            {
                // srcOffset 用 long 算：大分辨率下 (y+row)*stride 会溢出 int。
                long srcOffset = (long)(y + row) * stride + (long)x * 4;
                Buffer.BlockCopy(_frameBuffer, (int)srcOffset, region, row * w * 4, w * 4);
            }
            _recorder.RecordFrame(x, y, w, h, region);
        }
        catch (Exception ex)
        {
            // 录帧失败会丢录像数据，必须能在发布版日志里看到——
            // Debug.WriteLine 在 Release 下是空操作。
            RunLog.Error($"[record] 录帧失败：{ex}");
        }
    }

    private void RenderFrame()
    {
        if (_closing) return;
        // 渲染耗时计时器。#65 基线用：区分「这一批花了多久」和
        // 「这一批多少个矩形」，两个都是**单批值**，不与会话累计混用。
        long renderStart = System.Diagnostics.Stopwatch.GetTimestamp();
        // 渲染调用耗时不等于输入到画面响应的延迟。
        _lastRenderedRectCount = 0;
        _lastRenderWasFullFrame = false;
        try
        {
            RenderFrameCore();
        }
        finally
        {
            double renderMs = (System.Diagnostics.Stopwatch.GetTimestamp() - renderStart)
                * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            _perf.NoteFrameRendered(renderMs, _lastRenderedRectCount, _lastRenderWasFullFrame);
        }
    }

    /// <summary>本批渲染的脏矩形个数（单批值，供诊断用）。</summary>
    private int _lastRenderedRectCount;
    /// <summary>本批是否走了整帧一次写（单批值，供诊断用）。</summary>
    private bool _lastRenderWasFullFrame;

    private void RenderFrameCore()
    {
        if (_closing) return;
        try
        {
            // 首帧（或尺寸变化后重建）：整帧拷贝一次，建立位图。
            if (_bitmap is null)
            {
                var pixels = _session.CopyFrame(out int w, out int h);
                if (pixels is null) return;
                InitializeBitmap(pixels, w, h);
                RecordRegion(0, 0, w, h);
                lock (_dirtyLock) _dirtyRects.Clear();
                _lastRenderedRectCount = 1;
                _lastRenderWasFullFrame = true;
                return;
            }

            // 取出本帧积累的脏矩形。
            Int32Rect[] dirty;
            lock (_dirtyLock)
            {
                if (_dirtyRects.Count == 0) return;   // 没有新画面，跳过
                dirty = _dirtyRects.ToArray();
                _dirtyRects.Clear();
            }
            _lastRenderedRectCount = dirty.Length;
            _lastRenderWasFullFrame = false;

            // 拖影诊断：这一批 dirty 就是服务端这一轮下发的东西。
            // 鼠标按住期间才记录（不在拖动 → 没有拖影可查）。
            if (_dragGhost.IsRecording)
            {
                var rects = new int[dirty.Length][];
                for (int i = 0; i < dirty.Length; i++)
                    rects[i] = new[] { dirty[i].X, dirty[i].Y, dirty[i].Width, dirty[i].Height };
                _dragGhost.RecordFrame(rects);
            }

            /* 分辨率**缩小**必须单独判一次。
               下面「矩形越界 → 整帧重建」只能抓到放大的情况：1920×1080
               缩到 1280×720 时，新帧的脏矩形整个落在旧位图内部，一条都
               不越界，位图就不会重建——右侧和底部会一直残留上一次的画面。
               直接问核心当前尺寸，和位图比对，不一致就重建。 */
            if (_session.TryGetFrameSize(out int curW, out int curH) &&
                (curW != _bitmap.PixelWidth || curH != _bitmap.PixelHeight))
            {
                var resized = _session.CopyFrame(out int rw, out int rh);
                if (resized is null) return;
                InitializeBitmap(resized, rw, rh);
                return;
            }

            // 拖影兜底：服务端这一帧的更新没盖住上一帧更新过的区域 →
            // 旧位置留着的还是上一帧的像素（拖影）。请求服务端重发一次。
            //
            // 放在尺寸检查**之后**：尺寸变了的话矩形坐标与位图对不上，
            // 判据的「覆盖率」就没有意义了（而且这时已经整帧重建过，不会有残影）。
            if (_ghostFix.Dragging)
            {
                var frameRects = new int[dirty.Length][];
                for (int i = 0; i < dirty.Length; i++)
                    frameRects[i] = new[] { dirty[i].X, dirty[i].Y, dirty[i].Width, dirty[i].Height };
                if (_ghostFix.OnFrame(frameRects, _frameWidth, _frameHeight,
                        Environment.TickCount64))
                {
                    _session.Refresh();
                }
            }

            // 有矩形越界 = 远程分辨率变了，整帧重建。
            //
            // 关键：这里必须用 _bitmap 的真实尺寸校验，不能只看
            // _frameWidth/_frameHeight。窗口缩放（全屏/拖拽）会让服务器
            // 改远程分辨率，核心线程随即发来新尺寸的 dirty rect；
            // 若此时 _bitmap 还是旧尺寸，WritePixels 收到超出位图的矩形
            // 会在原生层越界写 → 进程直接闪退（WPF 异常处理器抓不到，
            // 因为栈已经坏了）。用 _bitmap 尺寸兜底，超了就整帧重建。
            int bmpW = _bitmap.PixelWidth, bmpH = _bitmap.PixelHeight;
            foreach (var r in dirty)
            {
                if (r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 ||
                    r.X + r.Width > bmpW || r.Y + r.Height > bmpH)
                {
                    var full = _session.CopyFrame(out int fw, out int fh);
                    if (full is null) return;
                    InitializeBitmap(full, fw, fh);
                    return;
                }
            }

            // 只搬脏区：CopyFrameRect 拷进整帧缓冲，WritePixels 只刷那块。
            //
            /* 不变量（#65，可判定）：**每帧的 WritePixels 调用次数必须有上界**。
               设 MAX_PER_RECT_WRITES 为直接逐个写允许的最大矩形数，
               则对任意一帧，走到逐个分支时 dirty.Length <= MAX_PER_RECT_WRITES
               必然成立；超过这个数一律退回整帧一次写。

               ⚠️ **更正（2026-12-22）**：这个上界原先的理由是错的。
               原注释说「Mac 把画面切得极碎，单次会话汇总到 42,713 个
               矩形、平均 3,571 像素/矩形，于是走逐个分支 →
               42,713 次 WritePixels」——**不成立**：

               · 42,713 是**整场会话累计**的矩形数，不是单帧的。
                 （`DecodeManager::logStats()` 只在析构时调用，
                  `stats[encoding].rects` 从不重置。）
               · 真机实测（Mac 2560×1440）：**单帧只有 P50=1～2 个矩形、
                 max=7 个**，而且平均 11,995～42,836 像素/矩形 —— 是大块，
                 **并不碎片**。

               所以这个 256 的阈值在真实数据下**几乎从不触发**
               （实测 `PerBatch.FullFrame[1/1773]`，整帧路径几乎不走）。
               它保留下来是**防御性上界**：万一将来某个对端真的送来
               单帧几百个矩形，逐个 WritePixels 的锁开销会掉帧，
               有这个上界能兜住。

               **#65 真正的根因是渲染定时器周期**（见构造函数里的注释），
               不是矩形数量。更正记录见 issue #65。

               整帧一次写的代价是固定的：一次 memcpy（帧缓冲已在内存里，
               尺寸没变时不 new）+ 一次 WritePixels。3.7M 像素 2560×1440
               约 14 MB，现代内存带宽下是毫秒级。 */
            const int MAX_PER_RECT_WRITES = 256;
            const int mergeThreshold = 64;
            const double mergeAreaRatio = 0.5;   // 脏区总面积超过 50% 也整帧
            int stride = _frameWidth * 4;
            long dirtyArea = 0;
            long totalArea = (long)_frameWidth * _frameHeight;
            foreach (var r in dirty) dirtyArea += (long)r.Width * r.Height;
            bool tooManyRects = dirty.Length > MAX_PER_RECT_WRITES;
            bool bigArea = dirty.Length > mergeThreshold &&
                           dirtyArea > totalArea * mergeAreaRatio;
            if (tooManyRects || bigArea)
            {
                _lastRenderWasFullFrame = true;
                // 尺寸没变就用已有 _frameBuffer 整帧拷一次——不要 CopyFrame
                // 每次 new 44MB。7680×1440 下每帧 new 一个 44MB 数组，
                // GC 会被反复撑爆，内存和 CPU 双高。
                if (_frameBuffer is not null &&
                    _session.CopyFrameRect(_frameBuffer, _frameWidth, _frameHeight,
                        0, 0, _frameWidth, _frameHeight))
                {
                    _bitmap.WritePixels(new Int32Rect(0, 0, _frameWidth, _frameHeight),
                        _frameBuffer, stride, 0);
                    RecordRegion(0, 0, _frameWidth, _frameHeight);
                    return;
                }
                // 帧缓冲不可用（理论不该发生），退回整帧重建。
                var full = _session.CopyFrame(out int fw, out int fh);
                if (full is null) return;
                InitializeBitmap(full, fw, fh);
                return;
            }

            foreach (var r in dirty)
            {
                if (!_session.CopyFrameRect(_frameBuffer!, _frameWidth, _frameHeight,
                        r.X, r.Y, r.Width, r.Height))
                    continue;
                // offset 用 long 算再校验：超大分辨率（8K / 多屏拼接）下
                // r.Y * stride 会溢出 int 变负数，WritePixels 收到负偏移
                // 直接越界崩溃。先算 long，超出 int 范围就整帧重画兜底。
                long offset = (long)r.Y * stride + (long)r.X * 4;
                if (offset < 0 || offset > int.MaxValue)
                {
                    var full = _session.CopyFrame(out int fw, out int fh);
                    if (full is null) return;
                    InitializeBitmap(full, fw, fh);
                    return;
                }
                _bitmap.WritePixels(r, _frameBuffer!, stride, (int)offset);
                RecordRegion(r.X, r.Y, r.Width, r.Height);
            }
        }
        catch (Exception ex)
        {
            // 必须写日志：渲染异常会关窗，主窗口随后自动重连，日志里
            // 只剩「连接成功」没有任何错误，排查时完全看不出是渲染崩了。
            RunLog.Error($"渲染失败（窗口将关闭并重连）：{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            TerminationError = "显示失败：" + ex.Message;
            // 渲染失败是本地问题，重连同一台服务器大概率还是同样的帧、
            // 同样的崩溃。明确标为不可重试，别让用户陷入重连死循环。
            TerminationRetryable = false;
            StatusText.Text = TerminationError;
            Close();
        }
    }

    /// <summary>首次拿到画面（或分辨率变化）时建立位图并初始化界面状态。</summary>
    private void InitializeBitmap(byte[] pixels, int w, int h)
    {
        // 分辨率变了而还在录制：录制文件的头（宽高）是最开始写死的，
        // 后续帧按新矩形写进去，回放侧会用旧宽高做边界检查，
        // 超出部分整块丢弃——后半段回放空白。
        // 录像格式没有「中途改分辨率」的记录类型，只能停录并明确告诉
        // 用户，不能录出一个看着成功、回放却残缺的文件。
        string? recordStopReason = null;
        if (_recorder is not null && (_frameWidth != 0 || _frameHeight != 0)
            && (w != _frameWidth || h != _frameHeight))
        {
            RunLog.Warn($"[录制] 远程分辨率 {_frameWidth}×{_frameHeight} → {w}×{h}，"
                + "录制无法继续，已自动停止并保存");
            recordStopReason = $"远程分辨率已改变（{w}×{h}），录制已自动停止并保存。";
            StopRecording(recordStopReason);
            // StopRecording 里已经处理了按钮状态，这里继续初始化新位图。
        }

        _receivedFrame = true;
        _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
        _frameBuffer = pixels;
        _frameWidth = w;
        _frameHeight = h;
        DesktopImage.Source = _bitmap;
        FrameInfoText.Text = $"{w} × {h}";
        // 停录提示要留到最后设：下面这条「已收到远程画面」会把它盖掉，
        // 用户就永远看不到「录像被自动停了」。
        StatusText.Text = recordStopReason is null
            ? "已收到远程画面"
            : recordStopReason;
        WaitingPanel.Visibility = Visibility.Collapsed;
        ScaleButton.IsEnabled = true;
        ApplyScale();
        _bitmap.WritePixels(new Int32Rect(0, 0, w, h), _frameBuffer, checked(w * 4), 0);
        // 第一帧到了才开始统计：之前的数据都是 0，显示出来没意义。
        _lastStats = _session.GetStats();
        _lastStatsTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    /// <summary>核心的帧更新回调（在核心线程上触发），只记录脏矩形。</summary>
    private void OnFrameUpdate(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        lock (_dirtyLock) _dirtyRects.Add(new Int32Rect(x, y, w, h));
    }

    /// <summary>
    /// 刷新网络统计。算法对照原版 CConn 的每秒采样：
    /// 帧率 = 一秒内的更新数；带宽 = 一秒内新增字节数 × 8；
    /// 像素率直接给累计值。计数器可能回退（重连后归零），
    /// <summary>
    /// 带宽显示值：字节差分 → Mbps。纯函数（#82，供属性测试直接调）。
    ///
    /// 不变量（可判定）：对任意 (bytesDelta, seconds)，返回值必须等于
    /// bytesDelta × 8 / seconds / 1_000_000，且输入异常（负差、零秒、
    /// 巨大字节量）时不得产出 Infinity/NaN/负数——异常输入回落为 0
    /// （该秒不可信就不显示，比显示天文数字诚实）。
    /// </summary>
    internal static double ComputeBandwidthMbps(double bytesDelta, double seconds)
    {
        if (bytesDelta < 0 || seconds <= 0 || !double.IsFinite(bytesDelta)
            || !double.IsFinite(seconds))
            return 0;
        double mbps = bytesDelta * 8.0 / seconds / 1_000_000.0;
        return double.IsFinite(mbps) ? mbps : 0;
    }

    /// <summary>
    /// 64 位累计字节差分（#82 补全，供属性测试直接调）。
    /// 不变量（可判定）：对任意 current >= previous，返回值精确等于
    /// current - previous（超 4GB 后仍成立，绝不截成 32 位或钳位导致
    /// 差分恒 0）；current < previous 的异常跳变返回 0，不绕回天文数字。
    /// </summary>
    internal static ulong DeltaBytes64(ulong current, ulong previous) =>
        current >= previous ? current - previous : 0;

    /// <summary>
    /// perf 快照的写入节拍（纯函数，#65 降频，供属性测试直接调）。
    ///
    /// 不变量（可判定，对任意 tick 输入与任意展开/收起切换序列成立）：
    ///   P1 展开时**每次都写**，且 tick 保持不变（展开不累加也不重置）
    ///   P2 收起时只有 tick 累计到 10 才写，写完归零
    ///   P3 收起状态下任意连续 100 次调用恰好写 10 次
    ///   P4 tick 只反映「收起态已经过了几秒」，不受展开期间影响
    ///
    /// 为什么要纯函数：这段节拍涉及「展开/收起切换 + 计数器跨调用保持」，
    /// 状态组合容易写错。上一版我在操作日志里直接写 if/else，属性测试
    /// 只能复刻逻辑（假绿风险），抽出来才能直接调产品代码验证。
    /// 与 <see cref="ComputeBandwidthMbps"/>、<see cref="DeltaBytes64"/> 同一做法。
    /// </summary>
    internal static bool ShouldWritePerfSnapshot(bool expanded, ref int tick)
    {
        if (expanded)
        {
            // 展开：每次都写，tick 不动。
            // 不能在这里清零——清零会让「展开后切回收起」从 0 起算，
            // 间隔变成 19 秒；也不能累加——累加会让间隔缩短到 2 秒。
            return true;
        }
        if (++tick < 10)
            return false;
        tick = 0;
        return true;
    }

    /// <summary>每秒采样刷新性能浮层。</summary>
    private void RefreshStats()
    {
        if (_closing) return;
        try
        {
            // 发起一次 Dispatcher 忙闲度采样（#65）。不阻塞：排队和执行
            // 都在 Dispatcher 上，结果下次快照取。
            _dispatcherLoad.Sample();
            AppleChannelWarning.Visibility = (AppleChannelStateOverrideForTest?.Invoke() ?? _session.GetAppleChannel().ChannelState) == 2
                ? Visibility.Visible : Visibility.Collapsed;
            if (!_receivedFrame) return;
            var now = _session.GetStats();
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp();
            double seconds = _lastStatsTicks == 0
                ? 1.0
                : Math.Max(0.001, (ticks - _lastStatsTicks) / (double)System.Diagnostics.Stopwatch.Frequency);

            static uint Delta(uint current, uint previous) =>
                current >= previous ? current - previous : 0;

            double fps = Delta(now.Updates, _lastStats.Updates) / seconds;
            double mps = Delta(now.Pixels, _lastStats.Pixels) / seconds / 1_000_000.0;
            /* 带宽 = **累计字节的每秒差分**（#82，2026-12-31 改）。
               旧口径用核心的 `updateBandwidthEstimate()`（BitsPerSecond）：
               它量的是「单帧字节 ÷ 单帧耗时」，帧越慢数字越大——是单帧
               处理吞吐不是链路带宽（活 12 定位、活 9 实测证实口径错误）。
               字节差分是链路真实入站速率：与 fps/mps 同一差分口径，
               seconds 是两次采样间的实测墙钟，采样抖动不引入偏差。
               首次采样（_lastStatsTicks==0）时 Delta 为 0，显示 0 Mbps，
               下一秒起出真值——比旧的「初始 20 Mbps 默认值」诚实。
               计算本体抽成 ComputeBandwidthMbps（internal static），
               属性测试直接调它（property-test-gate）。 */
            double mbps = ComputeBandwidthMbps(
                DeltaBytes64(now.Bytes, _lastStats.Bytes), seconds);

            var ext = _session.GetExtendedStats();
            _lastStats = now;
            _lastStatsTicks = ticks;

            // 延迟每 3 秒测一次：fence 是带外消息，发太勤会挤占
            // 正常画面的带宽，反而让统计本身变成负担。
            if (--_rttCountdown <= 0)
            {
                _rttCountdown = 3;
                _session.MeasureRtt();
            }

            // 传输方式：VNC 走 TCP。以后加了 UDP relay 再改这里。
            const string transport = "TCP";

            // RTT 是否测到：不能用 RttMs > 0 判断——本地/局域网连接
            // 往返 < 1ms 取整就是 0，那样会永远显示「测量中…」。
            bool rttMeasured = _session.IsRttMeasured();

            // RTT 状态只记一次（首次确定），别每秒刷屏。这是排查
            // 「延迟一直不支持/一直测量中」的关键证据。
            if (rttStatusLogged != (rttMeasured ? 1 : ext.RttUnsupported ? 2 : 0))
            {
                rttStatusLogged = rttMeasured ? 1 : ext.RttUnsupported ? 2 : 0;
                if (rttStatusLogged == 1) RunLog.Info($"RTT 测量成功：{ext.RttMs} ms");
                else if (rttStatusLogged == 2) RunLog.Info("RTT 不可用：服务器未通告 fence 支持");
            }

            // 还没收到任何帧时，所有指标都是无意义的默认值（带宽估算
            // 初始 20 Mbps、帧率 0）。显示「等待远程画面」，别让人误以为
            // 真的在跑 20 Mbps。
            bool hasData = now.Updates > 0 || rttMeasured;

            if (!hasData)
            {
                StatsCollapsed.Text = $"{transport} · 等待远程画面…";
                if (_statsExpanded)
                {
                    StatsFps.Text = "—";
                    StatsBandwidth.Text = $"待连接 ({transport})";
                    StatsRtt.Text = "—";
                    StatsDropped.Text = "—";
                    StatsResolution.Text = _frameWidth > 0 ? $"{_frameWidth} × {_frameHeight}" : "—";
                    StatsTotal.Text = "—";
                }
                return;
            }

            // 收起态：一行，最关键的三项（和截图对齐）。
            // 延迟双路（2026-12-29 用户指出 Mac 上此前有数）：fence 精确值
            // 优先；对端不支持 fence（macOS 屏幕共享等）时回退「帧请求
            // 时间差」估算——它不依赖 fence，连 Mac 也能测。都没有才显示「—」。
            var (reqMedian, reqCount, reqContinuous) = _session.GetFrameRequestSamples();
            string rttText = rttMeasured ? $"{ext.RttMs} ms"
                : (!reqContinuous && reqCount > 0) ? $"≈{reqMedian} ms"
                : "—";
            StatsCollapsed.Text =
                $"{transport} · {fps:0} fps · {mbps:0.0} Mbps · {rttText}";

            // 展开态：全部指标。只在展开时拼，省 CPU。
            if (_statsExpanded)
            {
                StatsFps.Text = $"{fps:0.0} fps";
                StatsBandwidth.Text = $"{mbps:0.0} Mbps ({transport})";
                // 延迟：fence 精确值优先；不支持 fence 时回退帧请求估算
                // （标注 ≈ 与口径），两者都不可用才显示「—」。
                StatsRtt.Text = rttText;

                /* 丢帧格子改显「帧间隔」（#82）：droppedFrames_ 全项目零累加
                   点，恒 0——TCP 上不存在应用层丢帧（丢包由协议栈重传，
                   解码失败是直接断连不是跳帧）。显示恒 0 是假指标；帧间隔
                   的抖动才是稳定性信号。ABI 的 droppedFrames 出参保持不动
                   （只许末尾追加不许改序的规矩），只是 UI 不再消费。 */
                StatsDropped.Text = ext.FrameGapMs > 0 ? $"{ext.FrameGapMs} ms" : "—";
                StatsResolution.Text = $"{_frameWidth} × {_frameHeight}";
                StatsTotal.Text = $"{now.Bytes / 1024.0 / 1024.0:0.0} MB · {mps:0.00} Mpx/s";
            }

            // 带宽趋势每秒采一个点，和浮层展开与否无关。放在展开判断
            // 外面：否则用户收起浮层一段时间再展开，波形只剩零星几点，
            // 看不出这段时间的带宽变化。
            UpdateBandwidthWave(mbps);

            // #65 基线：写性能快照到日志。
            //
            // 为什么写日志而不是只显示在浮层上：浮层是自绘 HUD，
            // 截图读不准也不便做前后对比；日志是可解析的事实，
            // 改动前后能直接 diff。
            //
            // 口径说明（重要）：每个字段名都带口径前缀——
            // PerBatch = 单批值，Total = 会话累计。上一次优化把
            // 会话累计的矩形数当单帧数用，据此加了个永远触发不了的
            // 阈值，等于没改。字段名必须能自己说明是哪一种。
            //
            // 【2027-01-01 降频】浮层收起时改为每 10 秒一条。
            // 实测（v1.1.172 连 Mac 真机）：每秒一条让日志涨到 7MB /
            // 约 1 小时，其中 [perf] 占 55%（4439/8072 行），把真正
            // 要查的剪贴板/协议线索淹没了——排查时得先过一遍噪音。
            // 展开浮层时仍保持每秒一条：那是人工观察/基线对比的场景，
            // 密度有价值。收起时 10 秒一条足够留趋势，体积降 90%。
            //
            // 计数器用「每秒 tick 累加、到 10 才写」，不用墙钟差值：
            // tick 本身就是 1 秒定时器，省掉一次时钟读取，也不会因为
            // 系统时间跳变而漏写。
            //
            // tick 的语义（2027-01-01 属性测试抓出的边界，改了两版才定）：
            //   · **只在收起态累加**。展开态每秒都写，累加没有意义；
            //     若展开时也累加，用户展开 8 秒再切回收起，2 秒后就写了
            //     一条，间隔只有 2 秒，比设计的 10 秒短。
            //   · **展开时不重置**。若展开时清零，切回收起后从 0 起，
            //     前 9 秒不写，实际间隔变成 19 秒，比设计稀疏一倍。
            // 两个错误的共同点都是「让间隔偏离 10 秒」；正确做法就是
            // 让 tick 只反映「收起状态已经过了几秒」。
            if (ShouldWritePerfSnapshot(_statsExpanded, ref _perfSnapshotTick))
                WritePerformanceSnapshot();
        }
        catch (Exception ex)
        {
            // 统计失败不该影响会话本身，也**不能停掉定时器**——一次瞬时
            // 异常（比如某一帧 GetStats 撞上重连）就永久停摆，浮层会
            // 一直卡在最后一帧的旧数据上，看起来像卡死。下个 tick 重试即可。
            RunLog.Error($"[stats] {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 写一条 #65 性能快照到日志。
    ///
    /// 除了托管侧的单批指标，还带上原生侧的每帧计时
    /// （解码 / 拷贝 / 整帧墙钟）——这组数据原生层<b>一直在采集</b>
    /// （<c>vnc_get_frame_timing</c>），但此前从来没有人读过它，
    /// 是「已采集未使用」的现成证据。
    /// </summary>
    private void WritePerformanceSnapshot()
    {
        try
        {
            // 取回上次采样的 Dispatcher 忙闲度（#65）。取回后 LastQueueDelayMs
            // 才是最新值——不取回的话打出来的永远是上上次的数据。
            _dispatcherLoad.TryCollect();
            var snap = _perf.GetSnapshot();
            var (decodeUs, copyUs, frameUs, completedFrames) = _session.GetFrameTiming();

            // 原生侧也是累计口径，同样必须标明。
            // 核心完成更新的次数与 UI 调用次数口径不同，不能相减得出丢帧数。
            long coreFrames = (long)completedFrames;

            // 累计微秒必须换算成**单帧均值**才有判断意义：
            // 累计值会随会话时长一直变大，光看累计分不出「每帧都慢」
            // 和「会话长」。帧数为 0 时不写这组（避免除零造出假数字）。
            string perFrame = coreFrames > 0
                ? $"PerFrame.DecodeUs[{decodeUs / (ulong)coreFrames}] " +
                  $"PerFrame.CopyUs[{copyUs / (ulong)coreFrames}] " +
                  $"PerFrame.FrameUs[{frameUs / (ulong)coreFrames}]"
                : "PerFrame.DecodeUs[n/a] PerFrame.CopyUs[n/a] PerFrame.FrameUs[n/a]";

            RunLog.Info(
                $"[perf] {snap.ToLogLine()} " +
                $"Core.DecodeUsTotal[{decodeUs}] " +
                $"Core.CopyUsTotal[{copyUs}] " +
                $"Core.FrameUsTotal[{frameUs}] " +
                $"{perFrame} " +
                $"Core.CompletedFramesTotal[{coreFrames}] " +
                // #65：指针节流口径（因果清晰：发出去了就是发出去了）。
                $"Pointer.SentMovesTotal[{_pointer.SentMoves}] " +
                // #79：因事件队列满而被丢弃的操作数。滚轮滚两圈只动一点，
                // 排查时必须先看这个数——不为 0 就说明是**客户端**丢的，
                // 不是对端响应幅度小。
                $"Session.DroppedQueuedEvents[{_session.GetDroppedQueuedEvents()}] " +
                // 缝迁移第 1 步：ABI 行车记录仪快照（每次调用/回调计数）。
                // 后续每步迁完跑同样场景对比这张表，数字不变 = 行为未漂移。
                $"{_session.GetAbiSnapshot()} " +
                $"Pointer.SentButtonChangesTotal[{_pointer.SentButtonChanges}] " +
                $"Pointer.MergedDropsTotal[{_pointer.MergedDrops}] " +
                // 定时器**真实触发周期**（#65，2026-12-24 修正）：
                // 测的是「上一跳触发 → 这一跳触发」，不是「入队 → 触发」。
                // 旧指标在鼠标持续涌入时永远报几毫秒，把饿死完全掩盖了
                // （实测真周期 68.5ms 时它报 5.2ms）——12-23 的验收判据
                // 「≈17ms 就算修好」因此是无效的。
                // 现在这几行是**验收依据**：真实周期 ≤ 24ms 才算修好。
                $"Pointer.TimerPeriodAvgMs[{(_pointer.PeriodCount > 0 ? (double)_pointer.PeriodSumMs / _pointer.PeriodCount : 0):F1}] " +
                $"Pointer.TimerPeriodMaxMs[{_pointer.PeriodMaxMs}] " +
                $"Pointer.TimerPeriodCount[{_pointer.PeriodCount}] " +
                // 定时器回调触发次数：真实周期 = 拖动时长 / 触发次数。
                // 必须单独计数——「发出次数」在空闲跳不计数，用它做分母
                // 会把周期算小。
                $"Pointer.TimerFireCount[{_pointer.TimerFireCount}] " +
                // **发出周期**（用户直接感受到的量）：上一跳发出 → 这一跳发出。
                // 判据：≤ 24ms（名义 17ms 的 1.4 倍）。
                $"Pointer.SentPeriodAvgMs[{(_pointer.SentPeriodCount > 0 ? (double)_pointer.SentPeriodSumMs / _pointer.SentPeriodCount : 0):F1}] " +
                $"Pointer.SentPeriodMaxMs[{_pointer.SentPeriodMaxMs}] " +
                $"Pointer.SentPeriodCount[{_pointer.SentPeriodCount}] " +
                // Dispatcher 忙闲度（#65）：最低优先级回调的排队延迟。
                // 接近 0 = UI 线程空闲；明显大于 = 被占住了。
                // 这是**直接**测「UI 线程有多忙」的指标——
                // 渲染耗时和核心耗时都测不到非渲染部分的阻塞。
                $"Dispatcher.QueueDelayMs[{_dispatcherLoad.LastQueueDelayMs}]");
        }
        catch (Exception ex)
        {
            RunLog.Error($"[perf] 写快照失败：{ex.GetType().Name}");
        }
    }

    /* 带宽趋势历史：每秒采一个点，保留最近 60 个（约 1 分钟）。
       用 Queue 而不是 List.RemoveAt(0)——后者每次 O(n) 移动。 */
    private readonly Queue<double> _bandwidthHistory = new();
    private const int BandwidthHistorySize = 60;

    /// <summary>把最新带宽点推进历史，并按比例重画折线（Y 轴自适应峰值）。</summary>
    private void UpdateBandwidthWave(double mbps)
    {
        _bandwidthHistory.Enqueue(mbps);
        while (_bandwidthHistory.Count > BandwidthHistorySize)
            _bandwidthHistory.Dequeue();

        // 峰值兜底 1 Mbps，避免全是 0 时除零、或微小波动被放大成满屏锯齿。
        double peak = 1.0;
        foreach (double v in _bandwidthHistory)
            if (v > peak) peak = v;

        // 少于 2 个点画不出趋势线，而且 Polyline 在 Points 不足时
        // 配 Stretch="Fill" 会画出横跨整个渲染区域的对角线（WPF 已知行为）。
        // 这时直接隐藏，等攒够点再显示。
        int count = _bandwidthHistory.Count;
        if (count < 2)
        {
            StatsWave.Visibility = Visibility.Collapsed;
            return;
        }
        StatsWave.Visibility = Visibility.Visible;

        const double width = 100.0, height = 100.0;
        var points = new PointCollection(count);
        int i = 0;
        foreach (double v in _bandwidthHistory)
        {
            double x = i * width / (count - 1);
            // Y 反转：0 Mbps 在底部，峰值在顶部。
            double y = height - Math.Clamp(v / peak, 0, 1) * height;
            points.Add(new Point(x, y));
            i++;
        }
        StatsWave.Points = points;
    }

    /// <summary>
    /// 录制按钮：开始录 / 停止并保存。
    ///
    /// 停止时必须把录制器 Dispose——它内部有缓冲，不 Dispose
    /// 文件尾部会缺数据，回放时最后一截画面丢失。
    /// </summary>
    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null)
        {
            StopRecording(null);
            return;
        }

        // ---- 开始录制 ----
        if (_frameWidth <= 0 || _frameHeight <= 0)
        {
            StatusText.Text = "还没有远程画面，无法开始录制。";
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存会话录像",
            Filter = "TuPigVNC 会话录像 (*.tvnc)|*.tvnc|所有文件 (*.*)|*.*",
            DefaultExt = ".tvnc",
            FileName = $"TuPigVNC-{DateTime.Now:yyyyMMdd-HHmmss}.tvnc",
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            _recorder = new SessionRecorder(dialog.FileName, _frameWidth, _frameHeight)
            {
                Path = dialog.FileName,
            };
            // 先录一张**当前整屏**做底图。
            //
            // 录像只存脏矩形（整帧 1080p 一分钟好几个 G）。开始时如果
            // 只录后续变化，那些从头到尾没动过的区域（壁纸、任务栏、
            // 静止的窗口）在文件里从来没被写过，回放时是黑的——用户
            // 中途点录制，回放出来半个屏幕发黑，像是录坏了。
            // 底图让「第一次出现」的每个像素都有值，之后脏矩形再叠加。
            if (_frameBuffer is not null)
                RecordRegion(0, 0, _frameWidth, _frameHeight);
            SetRecordingVisual(true);
            StatusText.Text = "正在录制…再点一次「停止录制」保存。";
        }
        catch (Exception ex)
        {
            _recorder = null;
            StatusText.Text = $"开始录制失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 停止录制并落盘。手点「停止录制」和「远程分辨率变了」两条路径共用。
    ///
    /// 为什么必须抽出来：录制器是按启动时的 _frameWidth/_frameHeight 建的文件头，
    /// 分辨率一变，后续帧的尺寸对不上，录像直接废掉。所以 InitializeBitmap
    /// 检测到尺寸变化必须先停录保存，而不是让它继续写坏文件。
    ///
    /// reason 非空时拼在状态栏前面，告诉用户为什么自动停了。
    /// </summary>
    private void StopRecording(string? reason)
    {
        var recorder = _recorder;
        if (recorder is null) return;

        // 先摘掉引用再 Dispose：Dispose 内部若有回调重入，
        // 不会再走进来第二次。
        _recorder = null;
        try
        {
            var duration = recorder.Elapsed;
            long frames = recorder.FrameCount;
            long events = recorder.EventCount;
            string? path = recorder.Path;
            recorder.Dispose();

            SetRecordingVisual(false);
            string saved =
                $"录制已保存（{duration:mm\\:ss}，{frames} 帧，{events} 个事件）：\n{path}";
            StatusText.Text = string.IsNullOrEmpty(reason) ? saved : $"{reason}\n{saved}";
        }
        catch (Exception ex)
        {
            SetRecordingVisual(false);
            StatusText.Text = $"保存录像失败：{ex.Message}";
        }
    }

    /// <summary>切换录制按钮的视觉：录制中变红 + 红点，否则恢复。</summary>
    private void SetRecordingVisual(bool recording)
    {
        RecordButtonText.Text = recording ? "停止" : "录制";
        RecordDot.Fill = recording
            ? new SolidColorBrush(Color.FromRgb(0xE0, 0x5C, 0x5C))
            : (Brush)FindResource("Text2Brush");
        RecordButton.Foreground = recording
            ? new SolidColorBrush(Color.FromRgb(0xE0, 0x5C, 0x5C))
            : (Brush)FindResource("TextBrush");
    }

    /// <summary>点浮层：展开/收起详细指标。</summary>
    private void StatsOverlay_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _statsExpanded = !_statsExpanded;
        StatsExpanded.Visibility = _statsExpanded ? Visibility.Visible : Visibility.Collapsed;
        // 立即刷一次，别等下一秒——点了要有反馈。
        RefreshStats();
    }

    /// <summary>工具栏按钮：显示/隐藏整个浮层。</summary>
    private void Stats_Click(object sender, RoutedEventArgs e)
    {
        _statsVisible = !_statsVisible;
        StatsOverlay.Visibility = _statsVisible ? Visibility.Visible : Visibility.Collapsed;
        // 按钮文字固定「性能」不跟着变：其他按钮（刷新/全屏/录制）都是
        // 名词或动作词，只有它变来变去反而不一致；浮层在不在画面上一眼可见。
        StatsButton.ToolTip = _statsVisible
            ? "隐藏性能浮层（点浮层本身可展开详细指标）"
            : "显示性能浮层";
    }

    /// <summary>
    /// 把「视图坐标」换算成「远程位图坐标」。纯函数，不碰任何 WPF 状态，
    /// 因此可以脱离 UI 直接测——否则这条逻辑在测试里根本跑不起来
    /// （MouseEventArgs.GetPosition 读真实设备，伪造出来只有 (0,0)）。
    /// </summary>
    /// <param name="viewX">鼠标在图控件内的 X（DIP）。</param>
    /// <param name="viewY">鼠标在图控件内的 Y（DIP）。</param>
    /// <param name="viewW">图控件布局宽。</param>
    /// <param name="viewH">图控件布局高。</param>
    /// <param name="pixelW">远程位图宽。</param>
    /// <param name="pixelH">远程位图高。</param>
    /// <param name="mode">当前缩放模式。</param>
    /// <returns>
    /// <c>Hit=false</c> 只在尺寸非法时出现（首帧未到 / 窗口被压成 0）。
    /// 其余情况一律 <c>Hit=true</c>，坐标已 Clamp 到位图范围内。
    /// </returns>
    internal static (bool Hit, int X, int Y) MapViewToBitmap(
        double viewX, double viewY, double viewW, double viewH,
        int pixelW, int pixelH, ScaleMode mode)
    {
        // 尺寸非法（首帧未到 / 窗口被压成 0）时无从映射。
        if (viewW <= 0 || viewH <= 0 || pixelW <= 0 || pixelH <= 0)
            return (false, 0, 0);

        // 拉伸填满：没有黑边，宽高各自独立缩放。
        if (mode == ScaleMode.Fill)
        {
            int fx = Math.Clamp((int)(viewX / viewW * pixelW), 0, pixelW - 1);
            int fy = Math.Clamp((int)(viewY / viewH * pixelH), 0, pixelH - 1);
            return (true, fx, fy);
        }

        // 适应窗口 / 原始大小：等比缩放 + 居中，可能留黑边。
        // 原始大小时 viewW==pixelW 且 scale==1，同一套公式成立。
        double scale = Math.Min(viewW / pixelW, viewH / pixelH);
        if (scale <= 0) return (false, 0, 0);

        double left = (viewW - pixelW * scale) / 2;
        double top = (viewH - pixelH * scale) / 2;

        // 黑边**不丢弃**，贴边映射到远端边界。
        //
        // 为什么不能 return false：Fit 模式下黑边可能很宽。实测
        // 2560×1440 的远程画面放进 1104×702 的窗口，上下各有 40 像素
        // 是黑的；320×240 这种窄画面放进宽窗口，左右黑边能到 84 像素。
        // 用户点那几条完全没反应——而且没有任何提示，看起来就像
        // 「鼠标坏了」。用户截图里点的很可能就是这块。
        //
        // 贴边映射符合直觉：点画面左边外面 = 点远端最左边，
        // 点上面外面 = 点远端最上面。原版 Viewport 也是这么做的
        // （把坐标 Clamp 到画面范围，不丢弃）。
        double rawX = (viewX - left) / scale;
        double rawY = (viewY - top) / scale;
        return (true,
            Math.Clamp((int)rawX, 0, pixelW - 1),
            Math.Clamp((int)rawY, 0, pixelH - 1));
    }

    private bool MapPoint(MouseEventArgs e, out int x, out int y)
    {
        x = y = 0;
        // 三条静默失败路径必须留痕：鼠标完全不动时，用户只能看到
        // 「点不到远端」，日志里却一个字都没有，根本没法定位。
        // 只在 Debug 级输出，正常操作不刷屏（RunLog 按需开）。
        if (_bitmap is null)
        {
            RunLog.Debug("[鼠标] 映射失败：位图还没初始化（首帧未到）");
            return false;
        }
        var pos = e.GetPosition(DesktopImage);
        double w = DesktopImage.ActualWidth;
        double h = DesktopImage.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            RunLog.Debug($"[鼠标] 映射失败：画面尺寸无效 {w}×{h}");
            return false;
        }

        // 映射本身抽成纯函数，这样能脱离 WPF 直接测（MapPoint 依赖
        // MouseEventArgs.GetPosition，测试里伪造不出真实设备坐标）。
        var result = MapViewToBitmap(pos.X, pos.Y, w, h,
            _bitmap.PixelWidth, _bitmap.PixelHeight, _scaleMode);
        if (!result.Hit)
        {
            RunLog.Debug($"[鼠标] 落在画面外，忽略：视图 ({pos.X:F1}, {pos.Y:F1}) "
                + $"视图尺寸 {w:F0}×{h:F0}，位图 {_bitmap.PixelWidth}×{_bitmap.PixelHeight}，"
                + $"模式 {_scaleMode}，按钮 {_buttons}");
            return false;
        }
        x = result.X;
        y = result.Y;
        return true;
    }

    /// <summary>
    /// 发送指针事件并录制——录制必须挂在真实发送路径上，
    /// 不能挂在 MouseMove 上（见构造函数里的说明）。
    /// </summary>
    private void SendPointerAndRecord(int x, int y, ushort mask)
    {
        _session.SendPointer(x, y, mask);
        // RecordPointer 的 mask 是 int（录制格式只存 1 字节）。
        _recorder?.RecordPointer(x, y, mask);
    }

    private void Desktop_MouseMove(object sender, MouseEventArgs e)
    {
        if (_closing || _viewOnly || !MapPoint(e, out int x, out int y)) return;
        _lastPoint = (x, y);
        // 限速和录制都在 PointerThrottle 的发送回调里做（SendPointerAndRecord）。
        if (_middle is not null) _middle.Move(x, y, _buttons);
        else _pointer.Move(x, y, _buttons);
    }
    private static ushort ButtonMask(MouseButton button) => button switch
    { MouseButton.Left => 1, MouseButton.Middle => 2, MouseButton.Right => 4,
      MouseButton.XButton1 => 128, MouseButton.XButton2 => 256, _ => 0 };
    private void Desktop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing || _viewOnly || !MapPoint(e, out int x, out int y)) return;
        DesktopImage.Focus();
        // CaptureMouse 返回 false 表示捕获失败（另一个窗口已经捕获、
        // 或鼠标设备被独占）。失败不致命——按下事件照样发给远端，
        // 只是拖出画面后收不到 MouseUp，远端会卡在「按下未抬起」。
        // 至少记一条日志，用户报「拖拽粘住」时能查到原因。
        if (!DesktopImage.CaptureMouse())
            RunLog.Debug("[鼠标] 捕获鼠标失败，拖出画面后可能收不到松开事件");
        _buttons |= ButtonMask(e.ChangedButton);
        _lastPoint = (x, y);
        // 拖影诊断：按住鼠标 = 正在拖动，从现在开始记录服务端下发的矩形。
        _dragGhost.BeginDrag();
        // 拖影兜底：同一时刻开始判定「旧位置有没有被覆盖」。
        _ghostFix.BeginDrag();
        // 按下是**按键状态变化**，必须跑模拟状态机（Update），不能走
        // Move。Move 会把左右键位（& ~0x5）清成 0 只发位置——开了中键
        // 模拟时左键单击按下这一位永远发不出去，远端收不到点击。
        // 状态机负责决定：延迟 50ms 后补发左键，还是合并成中键。
        if (_middle is not null) _middle.Update(x, y, _buttons);
        else _pointer.Move(x, y, _buttons);
        e.Handled = true;
    }
    private void Desktop_MouseUp(object sender, MouseButtonEventArgs e)
    {
        // 只读会话也会 early-return，但拖影诊断要照样工作：
        // 「只查看」模式下拖动远端窗口同样会看到残影，那正是要查的场景。
        // 所以这里把「结束记录 + 转储」放在早退**之前**。
        bool wasAnyPressed = (_buttons & ButtonMask(e.ChangedButton)) != 0;
        if (_closing || _viewOnly)
        {
            if (_closing) return;   // 正在关窗，不再产出日志
            _buttons &= (ushort)~ButtonMask(e.ChangedButton);
            if (_buttons == 0) EndDragAndDump();
            e.Handled = true;
            return;
        }
        bool wasPressed = wasAnyPressed;
        // 清除按钮前先映射：捕获期间画面外的释放也必须送到远端。
        bool mapped = MapPoint(e, out int x, out int y);
        _buttons &= (ushort)~ButtonMask(e.ChangedButton);
        if (wasPressed)
        {
            if (mapped) _lastPoint = (x, y);
            if (_middle is not null) _middle.Update(_lastPoint.X, _lastPoint.Y, _buttons);
            else _pointer.Move(_lastPoint.X, _lastPoint.Y, _buttons);
        }
        // 模拟状态机可能还攥着延迟中的按键，不能在这时松掉鼠标捕获。
        if (_buttons == 0 && (_middle is null || !_middle.HasPendingButtons))
            DesktopImage.ReleaseMouseCapture();
        // 拖影诊断：松开 = 这次拖动结束，把期间服务端下发的矩形序列转储成一条日志。
        // 只在「所有按键都松开」时转储一次 —— 中途松一根手指不算拖动结束。
        if (_buttons == 0) EndDragAndDump();
        e.Handled = true;
    }

    /// <summary>
    /// 结束本次拖动的诊断记录并写日志（没有记录到内容时不写）。
    /// </summary>
    private void EndDragAndDump()
    {
        var dump = _dragGhost.EndDrag();
        if (dump is not null) RunLog.Info(dump);
        // 拖影兜底：拖动结束，停止判定。
        _ghostFix.EndDrag();
    }
    private void Desktop_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_closing || _viewOnly || !MapPoint(e, out int x, out int y)) return;
        // 模拟出的中键位也要带上，同时**保留**真实的侧键 / 中键按下位。
        // 只取 EmulatedMask 会把 XButton1/2 清成 0，远端以为松开——
        // 比如浏览器会把 XButton1 弹起直接当「后退」执行。
        // 左右键（0x5）交给状态机，其余位原样保留。对照 MiddleButtonEmulator.Move。
        ushort buttons = _middle is null
            ? _buttons
            : (ushort)((_buttons & ~0x5) | _middle.EmulatedMask);
        ushort wheel = e.Delta > 0 ? (ushort)8 : (ushort)16;
        // 诊断：记录滚轮事件的原始 Delta 与放大后的格数。
        // #79 续：对端（macOS 屏幕共享）对每格滚动的响应幅度小于 Windows
        // 本地（本地一格 = WheelScrollLines(3) 行），客户端用 WheelAmplifier
        // 按乘数+连滚加速放大（用户 2026-12-28 拍板的智能加速方案）。
        // 放大器保证：不丢格、不变向、至少 1 格、方向翻转加速清零。
        int notches = _wheelAmp.Amplify(e.Delta);
        RunLog.Debug($"[滚轮] Delta={e.Delta} 方向={(e.Delta > 0 ? "上" : "下")} "
                     + $"格数={notches} boost={_wheelAmp.BoostLevel}");
        // 用 long 取幅度：Math.Abs(int.MinValue) 在 .NET 8+ 抛 OverflowException
        // （issue #95）。当前 Amplify 已保证 notches 为正且不超过
        // MaxNotchesPerEvent，这里的写法是为了不再依赖那个上游保证——
        // 一旦 Amplify 的不变量被改坏，这里不会跟着崩。
        for (int i = 0; i < (notches < 0 ? -(long)notches : notches); i++)
        {
            // 必须走 SendPointerAndRecord，不能用 _session.SendPointer
            // 直调——那样录制收不到滚轮，回放里「滚动网页」的画面
            // 完全不动。鼠标移动/按下早就走了这条路，这里之前漏了。
            SendPointerAndRecord(x, y, (ushort)(buttons | wheel));
            SendPointerAndRecord(x, y, buttons);
        }
        e.Handled = true;
    }

    // ---- 底部状态浮层的鼠标转发 ----
    //
    // 浮层有非空背景，会命中测试，盖住画面底边一条。若不转发，点击
    // 远端任务栏 / 托盘区域就没反应（全屏时尤其明显）。这里把事件
    // 交给画面处理器，坐标由 MapPoint 自己的 GetPosition(DesktopImage)
    // 算，和 sender 无关，转发后位置正确。
    //
    // 例外：「查看状态」按钮和性能浮层在同一片区域，但它们是独立控件，
    // 点它们时 OriginalSource 落在按钮子树内，这里跳过，交给按钮自己。

    private static bool IsFromStatusButton(object source)
    {
        return source is DependencyObject node && FindAncestor<Button>(node) is not null;
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        for (var cur = node; cur is not null; cur = VisualTreeHelper.GetParent(cur))
            if (cur is T match) return match;
        return null;
    }

    private void StatusOverlay_MouseMove(object sender, MouseEventArgs e)
    {
        if (IsFromStatusButton(e.OriginalSource)) return;
        Desktop_MouseMove(sender, e);
    }

    private void StatusOverlay_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsFromStatusButton(e.OriginalSource)) return;
        // 只读会话不捕获鼠标：Desktop_MouseDown / Desktop_MouseUp 都会在
        // _viewOnly 处提前返回，这里若先 CaptureMouse 就永远等不到
        // ReleaseMouseCapture，之后整个窗口的鼠标都被 DesktopImage 吞掉，
        // 工具栏按钮点不动，直到窗口失焦才恢复。
        // 捕获本身由 Desktop_MouseDown 负责，这里不重复调用。
        Desktop_MouseDown(sender, e);
    }

    private void StatusOverlay_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (IsFromStatusButton(e.OriginalSource)) return;
        Desktop_MouseUp(sender, e);
    }

    private void StatusOverlay_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (IsFromStatusButton(e.OriginalSource)) return;
        Desktop_MouseWheel(sender, e);
    }

    // ---- 性能浮层的鼠标转发 ----
    //
    // 和状态浮层同样的道理：性能浮层有半透明背景，会命中测试，展开后
    // 盖住右上角一大片。不转发的话那片区域点不到远端——用户截图里
    // 浮层展开时「远程连输入都做不了」，很大一部分就是这个。
    // 左键抬起留给 StatsOverlay_Click（切换展开），其余全部转给画面。

    private void StatsOverlay_MouseMove(object sender, MouseEventArgs e) => Desktop_MouseMove(sender, e);

    // 左键是「点浮层切换展开」，按下/抬起都不转发给远端：只转一个方向
    // 会让远端停在「按下未抬起」的悬挂状态（拖选/拖拽会一直粘着）。
    // 中间/右键照常转发。
    private void StatsOverlay_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) return;
        Desktop_MouseDown(sender, e);
    }

    private void StatsOverlay_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) return;
        Desktop_MouseUp(sender, e);
    }

    private void StatsOverlay_MouseWheel(object sender, MouseWheelEventArgs e) => Desktop_MouseWheel(sender, e);

    /// <summary>
    /// 当前键盘焦点是否落在本窗口的文本输入类控件上。
    /// 只有这类控件才该独占键盘；Button / Slider 等「点一下就完事」的
    /// 控件抢走焦点后，用户紧接着敲的键仍然应该发给远端。
    /// </summary>
    private static bool IsTextInputFocused()
    {
        return Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox;
    }

    private bool CanUseRawKeyboard() => _fullscreen && IsActive && !_closing && !_viewOnly && DesktopImage.IsKeyboardFocused;

    private void UpdateRawKeyboard()
    {
        if (_rawKeyboard is not { } raw) return;
        if (!CanUseRawKeyboard())
        {
            raw.Stop();
            _rawNoticeShown = false;
            return;
        }
        if (raw.IsActive) return;
        ResetKeyboardInput();
        if (!raw.Start() && !_rawNoticeShown)
        {
            StatusText.Text = "原始键盘输入不可用（目前仅支持美式键盘布局），已使用普通输入。";
            _rawNoticeShown = true;
        }
    }

    private void ResetKeyboardInput()
    {
        ReleaseKeyboardKeys();
        _shortcut?.Reset();
    }

    private void ReleaseKeyboardKeys()
    {
        foreach (int key in _keys) _session.SendKeyRelease(key);
        _keys.Clear();
        foreach (uint symbol in _rawRecordedKeys.Values) _recorder?.RecordKey(symbol, down: false);
        _rawRecordedKeys.Clear();
    }

    /// <summary>
    /// Mac 键盘映射：把 Windows 的 Ctrl 换成 Mac 的 Command。
    ///
    /// 为什么需要：用户在 Windows 上按 Ctrl+C 想复制，但 Mac 的复制是
    /// ⌘+C。不映射的话，按 Ctrl+C 在 Mac 上是「中断」，什么都不发生。
    /// 开了这个开关，客户端在发送前把 Ctrl 替换成 Super（Command），
    /// 用户不用去记 Mac 的键位。
    ///
    /// 只换左右 Ctrl，不动 Alt/Shift——Mac 的 Option 和 Shift 语义
    /// 和 Windows 基本一致，换了反而打不出 @ 之类的字符。
    ///
    /// 按下和松开必须走同一套映射：只换按下会导致「Command 一直按着」。
    /// </summary>
    private Key MapMacShortcut(Key key, bool down) => MapMacShortcutStatic(key, _macShortcuts);

    /// <summary>
    /// 纯函数版本：开开关时把左右 Ctrl 换成 Super。抽成静态便于
    /// 直接测边界，不用构造窗口和原生会话。
    /// </summary>
    internal static Key MapMacShortcutStatic(Key key, bool macShortcuts)
    {
        if (!macShortcuts) return key;
        return key switch
        {
            Key.LeftCtrl => Key.LWin,    // XK_Control_L -> XK_Super_L
            Key.RightCtrl => Key.RWin,   // XK_Control_R -> XK_Super_R
            _ => key,
        };
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (_closing || _viewOnly) return;
        if (_rawKeyboard is { IsActive: true }) { e.Handled = true; return; }
        // 点过工具栏按钮后 WPF 会把键盘焦点给按钮，直接 return 会让远程
        // 键盘输入失效（全屏时尤其明显：点「全屏」再打字，全丢）。
        // 焦点不在文本输入控件上就把焦点还给画面，然后照常处理。
        if (!DesktopImage.IsKeyboardFocused)
        {
            if (IsTextInputFocused()) return;
            DesktopImage.Focus();
        }
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        // Mac 快捷键映射：Ctrl 当 Command 发（见 MapMacShortcut 注释）。
        key = MapMacShortcut(key, down: true);
        uint sym = RemoteKeyMapper.SpecialKey(key);
        if (sym == 0) sym = RemoteKeyMapper.CharacterKey(key);
        if (sym == 0) return;

        // 会话快捷键：识别出「修饰键 + 字母」就执行本地动作，不发给远端。
        // 必须在记录 _keys 之前判断，否则快捷键键会被当成普通键留在按下状态。
        if (_shortcut is not null)
        {
            int physical = RemoteKeyMapper.ScanCode(key) switch {
                var code when code != 0 => (int)code,
                _ => (int)key,
            };
            switch (_shortcut.HandleKeyPress(physical, sym))
            {
                case ShortcutHandler.KeyAction.Ignore:
                    e.Handled = true;
                    return;
                case ShortcutHandler.KeyAction.Shortcut:
                    e.Handled = true;
                    FireShortcut(key);
                    return;
            }
        }

        int id = (int)key;
        _keys.Add(id);
        _recorder?.RecordKey(sym, down: true);
        _session.SendKey(id, RemoteKeyMapper.ScanCode(key), sym);
        e.Handled = true;
    }
    private void Window_KeyUp(object sender, KeyEventArgs e)
    {
        // 关窗时原生会话可能已经在后台线程被 Dispose（Window_Closing 里
        // await Task.Run(_session.Dispose)）。KeyDown 有这个判断，KeyUp
        // 之前漏了——极端时序下会拿已经 delete 的原生指针发包，
        // 表现为偶发崩溃/堆损坏。
        if (_closing) return;
        if (_rawKeyboard is { IsActive: true }) { e.Handled = true; return; }

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        // 和 KeyDown 用同一套映射，否则按下发的是 Command、松开只剩 Ctrl，
        // 远端会一直以为 Command 还按着。
        key = MapMacShortcut(key, down: false);

        if (_shortcut is not null)
        {
            int physical = RemoteKeyMapper.ScanCode(key) switch {
                var code when code != 0 => (int)code,
                _ => (int)key,
            };
            switch (_shortcut.HandleKeyRelease(physical))
            {
                case ShortcutHandler.KeyAction.Ignore:
                case ShortcutHandler.KeyAction.Shortcut:
                    // 这个键在按下时已经被吃掉，松开也不能漏给远端。
                    _keys.Remove((int)key);
                    e.Handled = true;
                    return;
                case ShortcutHandler.KeyAction.Unarm:
                    // 修饰键全松开：解除键盘抓取（退出全屏）。
                    if (_fullscreen) Fullscreen_Click(this, new RoutedEventArgs());
                    break;
            }
        }

        if (_keys.Remove((int)key))
        {
            // 松开的按键必须也录下来。只录 KeyDown 的话，回放里所有键
            // 都停留在「按住」状态——做「按住 Shift 拖选」「Ctrl+C」
            // 这类操作的回放会完全错乱。
            // sym 要和按下时算得一模一样（SpecialKey 优先，再 CharacterKey）。
            uint sym = RemoteKeyMapper.SpecialKey(key);
            if (sym == 0) sym = RemoteKeyMapper.CharacterKey(key);
            if (sym != 0) _recorder?.RecordKey(sym, down: false);

            _session.SendKeyRelease((int)key);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 执行会话快捷键。对照原版 <c>Viewport::handleKeyPress</c> 的动作表：
    /// 修饰键 + G（抓取键盘）、+ M（会话菜单）、+ Enter（全屏）、+ Space（发组合键）。
    /// 本窗口没有独立菜单，M 改成「最小化」；Space 表示「只发修饰键、不带字母」，
    /// 这里把当前按着的修饰键原样发给远端。
    /// </summary>
    private void FireShortcut(Key key)
    {
        switch (key)
        {
            case Key.G:
            case Key.M:
            case Key.Enter:
                // 原版这三个动作都需要「先松开远端按住的键」再执行，
                // 否则远端会停留在按住状态。
                ReleaseAllKeys();
                // 只有全屏时抓取键盘才有意义：KeyboardGrabber 的 shouldGrab
                // 是「全屏且前台」，窗口模式下装了钩子也是全程放行，纯属
                // 无谓地占用一个低级钩子。窗口模式按 Ctrl+G 本就不该有动作。
                if (key == Key.G && _fullscreen) _grabber?.Start();
                // Enter 是双向切换（原版 fullscreen_active() 真假各走一支）：
                // 不能加 && _fullscreen，否则窗口态按不出全屏。
                else if (key == Key.Enter) Fullscreen_Click(this, new RoutedEventArgs());
                else if (key == Key.M) WindowState = WindowState.Minimized;
                break;

            case Key.Space:
                // 修饰键 + 空格：只发修饰键，让用户接着按别的键组成组合。
                // 按下时已经在 _keys 里记录过修饰键，这里不需要补发。
                break;
        }
    }

    /// <summary>
    /// 窗口尺寸变化：节流后把新尺寸发给服务器（RemoteResize）。
    /// 全屏也要发——否则远程分辨率停在进入全屏前的大小，
    /// 画面等比缩放后四周留黑边（用户实机反馈）。
    /// </summary>
    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_remoteResize || _closing) return;
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    /// <summary>
    /// 把当前客户端区域尺寸发给服务器。服务器不支持 SetDesktopSize 时
    /// 会忽略这次请求——这是协议允许的，不当作错误。
    /// </summary>
    private void PushRemoteSize()
    {
        if (!_remoteResize || _closing || _bitmap is null) return;
        // 用 DIP 尺寸：WPF 已经按 DPI 缩放过，发远程像素要有意义。
        int width = (int)Math.Round(DesktopViewport.ActualWidth);
        int height = (int)Math.Round(DesktopViewport.ActualHeight);
        if (width <= 0 || height <= 0) return;
        _session.RequestRemoteSize(width, height);
    }

    /// <summary>松开所有远端按住的键。快捷键触发和失焦清理都要用。</summary>
    private void ReleaseAllKeys()
    {
        ReleaseKeyboardKeys();
        // 限速器里可能还压着一条「按下」状态的待发事件。下面那条松开是
        // 绕过它直发的，若不作废旧状态，定时器到点会把按住补发回去，
        // 而松开事件已经发过了——远端那个键就永久卡住。
        // 必须调 CancelPending 而不是 Flush：Flush 发的正是要作废的那条。
        _pointer.CancelPending();
        // 中键模拟可能还攥着延迟中的按键，一起清掉。
        if (_buttons != 0 || _middle is { EmulatedMask: not 0 })
            _session.SendPointer(_lastPoint.X, _lastPoint.Y, 0);
        _buttons = 0;
        _middleTimer.Stop();
        _middle?.Reset();
    }
    private void Window_Deactivated(object? sender, EventArgs e)
    {
        _rawKeyboard?.Stop();
        ReleaseAllKeys();
        // 失焦后状态机的按下记录已经和现实脱节，必须清空，
        // 否则回来后第一次松键会误判成快捷键。
        _shortcut?.Reset();
        DesktopImage.ReleaseMouseCapture();
        _clipboard.SetFocus(false);
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        _clipboard.SetFocus(true);

        /* 失焦期间用户在本机别的窗口复制过内容，那次自动同步被隐私闸门
           挡下（失焦不外传，这条不许削弱）。以前是**静默**——用户复制完
           切回来，远端没收到，界面上一个字都没有，只能以为产品坏了。
           现在给一句明确提示并指路：点工具栏「发送剪贴板」手动推过去。
           提示只出一次：展示后立刻清标志，避免每次切回都弹。
           【2027-01-01 补：标志原先在 SetFocus 里被清掉，UI 读不到，
             这个属性定义了但没人能消费——等于没做。】 */
        if (_clipboard.SkippedPushWhileBlurred)
        {
            _clipboard.ClearSkippedPushNotice();
            StatusText.Text = "刚才在本机其它窗口复制的内容没有自动发送（会话窗口失焦时不外传）。"
                + "需要发送请点工具栏「发送剪贴板」。";
        }

        UpdateRawKeyboard();
    }

    /// <summary>
    /// 低级键盘钩子转来的按键。这些是系统组合键（Alt+Tab、Win 等），
    /// 走和普通按键同一套映射，保证远端收到的是同一个键。
    /// </summary>
    private void ForwardGrabbedKey(Key key, bool down) => ForwardPhysicalKey(key, down);

    private void ForwardPhysicalKey(Key key, bool down, uint rawScan = 0)
    {
        if (_closing || _viewOnly || (rawScan != 0 && !CanUseRawKeyboard())) return;
        uint scan = rawScan != 0 ? rawScan : RemoteKeyMapper.ScanCode(key);

        /* 必须先过快捷键状态机，不能直接转发。

           为什么：钩子在 KeyboardGrabber 里装好之后，命中时直接 return 1
           把按键**从系统消息队列里吞掉**——Window_KeyDown / KeyUp 根本
           收不到。若这里直接发给远端，全屏状态下本地快捷键就全部失效了：
           用户按 Ctrl+Alt+Enter 想退出全屏，结果远端收到这组键，本机反而
           出不去（唯一能退出全屏的方式是点按钮）。
           两条路径的优先级必须完全一致，否则窗口模式和全屏模式行为不同。 */
        uint sym = RemoteKeyMapper.SpecialKey(key);
        if (sym == 0) sym = RemoteKeyMapper.CharacterKey(key);
        // 映射不出 keysym（输入法组合键等）：什么都不做。
        // 和 Window_KeyDown 的处理顺序一致——不能拿 sym=0 去喂状态机，
        // 那会被当成「不相关的键」把当前组合直接判死（Wedged）。
        if (down && sym == 0) return;

        if (_shortcut is not null)
        {
            int physical = scan != 0 ? (int)scan : (int)key;
            if (down)
            {
                switch (_shortcut.HandleKeyPress(physical, sym))
                {
                    // 已吃掉：既不发给远端，也不做本地动作。
                    case ShortcutHandler.KeyAction.Ignore:
                        return;
                    case ShortcutHandler.KeyAction.Shortcut:
                        FireShortcut(key);
                        return;
                }
            }
            else
            {
                switch (_shortcut.HandleKeyRelease(physical))
                {
                    case ShortcutHandler.KeyAction.Ignore:
                    case ShortcutHandler.KeyAction.Shortcut:
                        _keys.Remove((int)key);
                        return;
                    case ShortcutHandler.KeyAction.Unarm:
                        // 修饰键全松开：解除键盘抓取（退出全屏）。
                        // 和 Window_KeyUp 里的处理保持一致。
                        if (_fullscreen) Fullscreen_Click(this, new RoutedEventArgs());
                        break;
                }
            }
        }

        if (!down)
        {
            if (_keys.Remove((int)key))
            {
                if (_rawRecordedKeys.Remove(key, out uint recorded)) _recorder?.RecordKey(recorded, down: false);
                _session.SendKeyRelease((int)key);
            }
            return;
        }
        if (!_keys.Add((int)key)) return;
        if (rawScan != 0)
        {
            _rawRecordedKeys[key] = sym;
            _recorder?.RecordKey(sym, down: true);
        }
        _session.SendKey((int)key, scan, sym);
    }
    private void Scale_Click(object sender, RoutedEventArgs e)
    {
        // 循环：适应窗口 → 拉伸填满 → 原始大小 → 适应窗口…
        _scaleMode = _scaleMode switch
        {
            ScaleMode.Fit => ScaleMode.Fill,
            ScaleMode.Fill => ScaleMode.Original,
            _ => ScaleMode.Fit,
        };
        ApplyScale();
    }

    private void ApplyScale()
    {
        // 原始大小：一个远程像素对应一个 WPF 布局单位，支持滚动。
        bool original = _scaleMode == ScaleMode.Original;
        DesktopImage.Width = original && _bitmap is not null ? _bitmap.PixelWidth : double.NaN;
        DesktopImage.Height = original && _bitmap is not null ? _bitmap.PixelHeight : double.NaN;
        DesktopViewport.HorizontalScrollBarVisibility = original
            ? System.Windows.Controls.ScrollBarVisibility.Auto
            : System.Windows.Controls.ScrollBarVisibility.Disabled;
        DesktopViewport.VerticalScrollBarVisibility = original
            ? System.Windows.Controls.ScrollBarVisibility.Auto
            : System.Windows.Controls.ScrollBarVisibility.Disabled;
        // Fit=等比(留黑边) / Fill=拉伸填满(变形但不裁切) / Original=1:1。
        DesktopImage.Stretch = _scaleMode switch
        {
            ScaleMode.Original => Stretch.None,
            ScaleMode.Fill => Stretch.Fill,
            _ => Stretch.Uniform,
        };
        // 按钮文字显示「点它会切到的下一个模式」。
        (ScaleButtonText.Text, ScaleStatusText.Text) = _scaleMode switch
        {
            ScaleMode.Fit => ("拉伸填满", "适应窗口"),
            ScaleMode.Fill => ("原始大小", "拉伸填满"),
            _ => ("适应窗口", "原始大小 · 可滚动"),
        };
        string nextHint = _scaleMode switch
        {
            ScaleMode.Fit => "当前为适应窗口，切换为拉伸填满",
            ScaleMode.Fill => "当前为拉伸填满，切换为原始大小",
            _ => "当前为原始大小，切换为适应窗口",
        };
        System.Windows.Automation.AutomationProperties.SetName(ScaleButton, nextHint);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _session.Refresh();

    /// <summary>
    /// 底部状态条被压成一行，长错误信息会省略。点「查看状态」用消息框看全文。
    ///
    /// 为什么不直接给状态条换行：换行会把浮层撑高，越出错越挡画面；
    /// 单行 + 按需查看是「不挡视线」和「不丢信息」的折中。
    /// </summary>
    private void ShowStatusDetail_Click(object sender, RoutedEventArgs e)
    {
        string text = StatusText.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        MessageBox.Show(this, text, "会话状态", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e) => Close();
    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        string mode = _displayMode;

        if (!_fullscreen)
        {
            _windowedState = WindowState;
            // 先记下窗口位置，退出全屏时还原回去。
            _windowedBounds = new Rect(Left, Top, Width, Height);
        }

        _fullscreen = !_fullscreen;
        if (_fullscreen)
        {
            // 全屏时默认拉伸填满：远程分辨率（如 Mac 的 1280×1024）通常
            // 和全屏显示器的宽高比不同，等比缩放会左右留大黑边。全屏的
            // 目的就是占满屏幕，所以除非用户之前主动选了「原始大小」，
            // 进全屏一律切 Fill。退出时恢复原模式。
            _scaleModeBeforeFullscreen = _scaleMode;
            if (_scaleMode == ScaleMode.Fit) _scaleMode = ScaleMode.Fill;

            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            // 三种模式对照原版 fullscreen_on()：全部显示器 / 选定显示器 / 当前显示器。
            //
            // 关键：只有「当前显示器全屏」能走 Maximized。WPF 在窗口已经
            // Maximized 之后，对 Left/Top/Width/Height 的赋值只当「还原尺寸」
            // 缓存，不会立即改变实际位置和大小——多屏并集根本铺不满，退化成
            // 当前屏最大化。跨屏模式必须先保持 Normal，手动定位后再确保不
            // 被系统的最大化逻辑覆盖。
            switch (mode)
            {
                case "全部显示器全屏":
                    ExpandToAllMonitors();
                    break;
                case "选定显示器全屏":
                    if (!ExpandToSelectedMonitors())
                        _fullscreenNotice = "选中的显示器无法读取，已按当前显示器全屏。";
                    break;
                default:
                    FitToCurrentMonitor();
                    WindowState = WindowState.Maximized;
                    break;
            }
            // 钩子装不上（被安全软件拦截等）时，系统组合键会切走本机窗口。
            // 这是用户能感知的差异，必须明确告知，不能静默。
            if (_grabber is not null && !_grabber.Start())
                _fullscreenNotice = "无法接管系统组合键（Alt+Tab、Win 等仍会切走本机窗口）。";
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _windowedState;
            if (_windowedBounds is { } bounds && _windowedState == WindowState.Normal)
            {
                Left = bounds.Left;
                Top = bounds.Top;
                Width = bounds.Width;
                Height = bounds.Height;
            }
            _grabber?.Stop();
            // 退出全屏恢复进入前的缩放模式。
            _scaleMode = _scaleModeBeforeFullscreen;
        }

        UpdateRawKeyboard();
        ApplyScale();
        FullscreenButtonText.Text = _fullscreen ? "退出全屏" : "进入全屏";
        System.Windows.Automation.AutomationProperties.SetName(FullscreenButton, FullscreenButtonText.Text);
        if (_fullscreenNotice is { Length: > 0 })
        {
            StatusText.Text = _fullscreenNotice;
            _fullscreenNotice = "";
        }

        // 全屏切换会同时改 WindowStyle + WindowState，SizeChanged 未必
        // 按最终尺寸触发一次。显式补发，保证远程分辨率跟上全屏后的
        // 客户端尺寸——不发的话画面等比缩放四周留黑边。
        if (_remoteResize)
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }
    }

    /// <summary>
    /// 把窗口铺满「选中的若干台显示器」的并集。对照原版
    /// <c>DesktopWindow::fullscreen_on</c> 的 selectedMonitors 分支：
    /// 取所有选中屏幕的并集矩形；一台都没选中时回落到当前显示器。
    /// 返回 false 表示读不到显示器，调用方负责说明。
    /// </summary>
    private bool ExpandToSelectedMonitors()
    {
        // 显示器编号是 1 起的连续序号（和设置页的显示顺序一致）。
        var selected = _selectedMonitors;
        var monitors = EnumerateMonitors();
        if (monitors.Count == 0) return false;

        var chosen = new List<NativeRect>();
        foreach (int index in selected)
            if (index >= 1 && index <= monitors.Count)
                chosen.Add(monitors[index - 1]);

        if (chosen.Count == 0)
        {
            // 原版语义：没选中任何屏幕就用窗口当前所在的那台。
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero || !TryGetMonitorBounds(handle, out var area)) return false;
            ApplyMonitorRect(area);
            return true;
        }

        var bounds = new NativeRect
        {
            Left = chosen.Min(r => r.Left),
            Top = chosen.Min(r => r.Top),
            Right = chosen.Max(r => r.Right),
            Bottom = chosen.Max(r => r.Bottom),
        };
        ApplyMonitorRect(bounds);
        return true;
    }

    /// <summary>
    /// 枚举本机所有显示器。用 Win32 的 <c>EnumDisplayMonitors</c>，
    /// 和设置页的 <c>MainWindow</c> 保持同一套编号和坐标语义。
    /// </summary>
    private static List<NativeRect> EnumerateMonitors()
    {
        var result = new List<NativeRect>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data) =>
            {
                var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
                // 只取整屏矩形。Device 名本类用不到——但 MonitorInfo 里
                // 那三个字段不能删，它们是 MONITORINFOEXW 的布局，
                // 删了结构体变小，GetMonitorInfo 会因 cbSize 不符失败。
                if (GetMonitorInfo(monitor, ref info))
                    result.Add(info.Monitor);
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception) { /* 枚举失败按「没有显示器」处理，调用方回落。 */ }
        return result;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    /// <summary>
    /// 把无边框窗口贴满当前显示器的整屏矩形（含任务栏）。
    /// 用 Win32 而不是 WinForms：项目没有启用 WinForms，不该为一次查询多引一个框架。
    /// </summary>
    private void FitToCurrentMonitor()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !TryGetMonitorBounds(handle, out var area)) return;
        ApplyMonitorRect(area);
    }

    /// <summary>
    /// 把 Win32 的物理像素矩形换算成 WPF 的 DIP 再赋给 Left/Top/Width/Height。
    ///
    /// 进程是 PerMonitorV2（app.manifest），EnumDisplayMonitors / GetMonitorInfo
    /// 返回的是物理像素；WPF 的窗口属性是 DIP。100% 缩放下两者相等碰巧没事，
    /// 150% / 200% 下直接赋值会把窗口放大 1.5 / 2 倍，右边和下边跑到屏幕外。
    /// MainWindow.GetWindowWorkArea 一直是这么换算的，这里对齐。
    /// </summary>
    private void ApplyMonitorRect(NativeRect area)
    {
        Point topLeft = new(area.Left, area.Top);
        Point bottomRight = new(area.Right, area.Bottom);
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } target)
        {
            topLeft = target.TransformFromDevice.Transform(topLeft);
            bottomRight = target.TransformFromDevice.Transform(bottomRight);
        }
        Left = topLeft.X;
        Top = topLeft.Y;
        Width = Math.Max(1, bottomRight.X - topLeft.X);
        Height = Math.Max(1, bottomRight.Y - topLeft.Y);
    }

    private const int MONITOR_DEFAULTTONEAREST = 2;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    // CharSet=Unicode 必须给：Device 是 ByValTStr，默认按 ANSI 算会让
    // 结构体大小变成 72 字节，而 x64 的 MONITORINFOEXW 是 104 字节。
    // GetMonitorInfo 校验 cbSize 不匹配直接返回 False → 枚举不到任何
    // 显示器，「选定显示器全屏」完全不可用。MainWindow 里同名结构体
    // 是带 CharSet 的，这里漏了。
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Sequential,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [System.Runtime.InteropServices.MarshalAs(
            System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor,
        ref MonitorInfo info);

    /// <summary>
    /// 取窗口当前所在显示器的**整屏**矩形（含任务栏区域）。
    ///
    /// 全屏一律用整屏而不是工作区：全屏的目的就是盖住任务栏，
    /// 用 WorkArea 会留出底部一条。这和「选定显示器全屏」用的
    /// MONITORINFO.rcMonitor 是同一套语义。
    /// </summary>
    private static bool TryGetMonitorBounds(IntPtr handle, out NativeRect bounds)
    {
        bounds = default;
        IntPtr monitor = MonitorFromWindow(handle, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return false;
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;
        bounds = info.Monitor;
        return true;
    }

    /// <summary>跨越所有显示器铺满整个虚拟桌面。</summary>
    private void ExpandToAllMonitors()
    {
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }
    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closed) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        // 拖影诊断：关窗时鼠标可能还按着（没收到 MouseUp），
        // 那次拖动的记录不能丢 —— 否则正好丢掉「出问题的那一次」。
        EndDragAndDump();
        _rawKeyboard?.Dispose();
        _timer.Stop();
        _statsTimer.Stop();
        _resizeTimer.Stop();
        // 关窗时自动保存录像：用户忘了点「停止录制」也要落盘，
        // 不能因为关窗就把录的东西丢了。
        try { _recorder?.Dispose(); } catch { }
        _recorder = null;
        _pointer.Dispose();
        _middleTimer.Stop();
        _middle?.Reset();
        _grabber?.Dispose();
        Window_Deactivated(this, EventArgs.Empty);
        Activated -= Window_Activated;
        _clipboard.ClearOnDisconnect();
        _clipboard.Dispose();
        _session.CursorChanged -= OnRemoteCursor;
        _session.Bell -= OnRemoteBell;
        _session.NameChanged -= OnRemoteName;
        _session.Error -= OnError;
        _session.FrameUpdate -= OnFrameUpdate;
        lock (_dirtyLock) _dirtyRects.Clear();
        _frameBuffer = null;
        _session.RequestStop();
        await Task.Run(_session.Dispose);
        // 清理可能立即完成；让第一次 Closing 先返回，再真正关闭窗口。
        await Dispatcher.InvokeAsync(() =>
        {
            _closed = true;
            Close();
        });
    }
}
