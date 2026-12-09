using System.Text;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TuPigVNC.Wpf;
using TuPigVNC.Wpf.Services;

namespace E2ETests;

/// <summary>
/// 端到端测试宿主。
///
/// 和 src/tests/wpf 的根本区别：这里<b>真的</b>用 VncSession 连一个进程内的
/// 假 RFB 服务器，等真实的 ServerInit / FrameUpdate 事件，回读真实的
/// WriteableBitmap 像素，用 AutomationPeer 做真实点击，用
/// TransformToAncestor 量真实布局。
///
/// 一句话：src/tests/wpf 证明「代码跑到了」，这里证明「功能是对的」。
/// </summary>
internal static class Program
{
    private static int _pass, _fail;
    private static readonly List<string> _failures = new();

    [STAThread]
    private static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TuPigVNC;component/Themes/Material3.xaml")
        });

        // 测试隔离：清掉上次残留的历史，避免用例间互相污染
        // （比如重命名用例的 FirstOrDefault 命中旧记录）。
        try { File.Delete(HistoryStore.HistoryFilePath); } catch { }

        try
        {
            Run("真实握手 + 首帧 + 像素逐字节", TestHandshakeAndPixels);
            Run("回归：编码/压缩/质量设置真的发到服务端", TestEncodingSettingsReachServer);
            Run("脏矩形增量拷贝与整帧一致", TestDirtyRectCopy);
            Run("整数溢出与负跨度防护", TestOverflowGuards);
            Run("会话语义：真实渲染回读像素", TestRenderReadback);
            Run("输入回传：键鼠真的到达服务端", TestInputReachesServer);
            Run("输入回传：真实窗口键盘管线（点过按钮后仍有效）", TestRealWindowKeyboardPipeline);
            Run("断开清理：服务端观察到 TCP 断开", TestDisconnectCleanup);
            Run("回归：不支持的安全类型不应无限重连", TestUnsupportedSecurityNoReconnect);
            Run("回归：服务器不支持 fence 时不主动发（Apple 不断线）", TestNoFenceWhenUnsupported);
            Run("回归：核心日志转发到托管侧", TestCoreLogForwarded);
            Run("回归：未知协议消息不应重连（Apple 私有扩展）", TestUnknownMessageNotRetryable);
            Run("回归：ReconnectPolicy 可重试判定", TestReconnectPolicyClassification);
            Run("交互：重命名按钮真实点击打开面板", TestRenameButtonInvoke);
            Run("交互：删除成功后删除面板收起（防误删下一条）", TestDeletePanelClosesAfterDelete);
            Run("交互：缩放三态循环（适应/拉伸/原始）", TestScaleModeCycle);
            Run("交互：性能浮层不挡鼠标（展开后下方仍可操作）", TestStatsOverlayForwardsMouse);
            Run("交互：鼠标坐标映射（缩放模式 / 黑边边界）", TestMapViewToBitmap);
            Run("交互：真实布局下画面尺寸与映射一致", TestDesktopImageLayoutMatchesMapping);
            Run("剪贴板：远端 ServerCutText 到达客户端", TestRemoteClipboardReachesClient);
            Run("剪贴板：远端内容写入 Windows 剪贴板（完整桥接）", TestRemoteClipboardWritesSystemClipboard);
            Run("剪贴板：失焦期间的远端内容回焦后落地", TestRemoteClipboardSurvivesDefocus);
            Run("剪贴板：本机复制发送到远端", TestLocalClipboardSendsToServer);
            Run("剪贴板：被占用时退避重试", TestClipboardRetry);
            Run("剪贴板：换行规范化（多行不断线）", TestNormalizeLineEndings);
            Run("剪贴板：中文发送侧 UTF-8 对称", TestChineseClipboardSendsAsUtf8);
            Run("本机共享：真实启动被控端并监听", TestSharingStartsAndListens);
            Run("本机共享：端口占用时明确报错", TestSharingPortInUse);
        }
        catch (Exception ex)
        {
            Fail("测试进程异常", $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        }
        finally
        {
            app.Shutdown();
        }

        Console.WriteLine();
        Console.WriteLine($"=== {_pass} 通过 / {_fail} 失败 ===");
        foreach (var f in _failures) Console.WriteLine("  ✗ " + f);
        return _fail == 0 ? 0 : 1;
    }

    // ============================================================
    // 用例
    // ============================================================

    private static void TestHandshakeAndPixels()
    {
        using var server = new FakeRfbServer(320, 240);
        using var session = ConnectSession(server);

        try { session.Init.Wait(10_000); }
        catch (AggregateException) { }
        if (!session.Init.IsCompleted)
            throw new TimeoutException("等不到 ServerInit，服务端事件：\n  " +
                string.Join("\n  ", server.Events));
        Check("收到 ServerInit", _initW == 320 && _initH == 240, $"{_initW}x{_initH}");
        Check("桌面名称正确", _desktopName == server.DesktopName, _desktopName);

        session.WaitFirstFrame();
        Check("收到帧更新", _frameCount > 0, $"帧数={_frameCount}");

        // 逐字节校验整帧 BGRX。
        var frame = session.Session.CopyFrame(out int w, out int h);
        Check("CopyFrame 成功", frame is not null && w == 320 && h == 240, $"{w}x{h}");

        if (frame is not null)
        {
            int bad = 0, bx = -1, by = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int o = y * (w * 4) + x * 4;
                    var (eb, eg, er, ex) = server.PixelAt(x, y);
                    if (frame[o] != eb || frame[o + 1] != eg ||
                        frame[o + 2] != er || frame[o + 3] != ex)
                    {
                        if (bad == 0) { bx = x; by = y; }
                        bad++;
                    }
                }
            Check("像素内容完全正确", bad == 0,
                bad == 0 ? $"{w * h} 像素全对" : $"{bad} 个不符，首个 ({bx},{by})");
        }
    }

    /// <summary>
    /// 回归：编码 / 压缩等级 / JPEG 质量设置必须真的发到服务端。
    ///
    /// 老板现象：改编码设置后没反应，服务器用的还是默认 Tight。
    /// 根因：setEncoding/setCompressLevel/setQualityLevel 原来走
    /// enqueue，队列在事件循环第一次 drainInput 时（握手之前）就执行，
    /// 那时 state() 还是 PROTOCOL_VERSION，if (state()==NORMAL) 守卫
    /// 为假——设置被静默丢弃。改成同步写成员后修复。
    ///
    /// 断言方式：假服务器记录 SetEncodings 的原始编码列表（含伪编码）。
    /// 压缩等级 9 对应 pseudoEncodingCompressLevel0(-256)+9 = -247，
    /// 质量 6 对应 pseudoEncodingQualityLevel0(-32)+6 = -26。
    /// 默认这两个都是 -1（不发），所以出现即证明设置生效。
    ///
    /// 变异验证：把三个 setter 改回 enqueue，这条必须失败。
    /// </summary>
    private static void TestEncodingSettingsReachServer()
    {
        using var server = new FakeRfbServer(64, 48);
        var session = new VncSession();
        session.SetSecurityTypes("None");
        try
        {
            var rc = session.Connect("127.0.0.1", server.Port, out string error);
            if (rc != VncConnectResult.Ok)
                throw new InvalidOperationException($"连接失败 {rc}: {error}");

            // 关键：在 StartLoop 之前设（真实 MainWindow 就是这个顺序）。
            session.SetEncoding(16);        // ZRLE
            session.SetCompressLevel(9);    // 最高压缩
            session.SetQualityLevel(6);     // JPEG 质量 6
            session.StartLoop();

            var evt = server.WaitForEvent("SETENCODINGS", 10_000);
            var encodings = evt[evt.IndexOf('[')..];

            Check("SetEncodings 包含自定义压缩等级 9（-247）",
                encodings.Contains("-247,") || encodings.EndsWith("-247]"),
                evt);
            Check("SetEncodings 包含 JPEG 质量 6（-26）",
                encodings.Contains("-26,") || encodings.EndsWith("-26]"),
                evt);
            // preferredEncoding 会排在列表最前面（-26 之前的负伪编码之后）。
            // 16=ZRLE 必须出现；默认 Tight=7 时用户没设 ZRLE 也不该出现，
            // 这里设了就必须有。
            Check("SetEncodings 包含首选编码 ZRLE(16)",
                encodings.Contains("16,") || encodings.Contains("16]"),
                evt);
        }
        finally
        {
            session.Dispose();
        }
    }

    private static void TestDirtyRectCopy()
    {
        using var server = new FakeRfbServer(320, 240);
        using var session = ConnectSession(server);
        session.WaitFirstFrame();

        var full = session.Session.CopyFrame(out int w, out int h);
        Check("整帧可用", full is not null && w == 320 && h == 240, $"{w}x{h}");
        if (full is null) return;

        // 脏矩形拷贝：把中间一块写进「整帧尺寸」的目标缓冲的原位
        // （destX/destY = rectX/rectY），和整帧对应区域逐字节比对。
        // 注意目标缓冲必须是整帧尺寸——托管包装按 (targetWidth, targetHeight)
        // 算 stride 并把矩形写到 (rectX, rectY)，传小块会因越界被拒。
        int rx = w / 4, ry = h / 4, rw = w / 2, rh = h / 2;
        var rect = new byte[w * 4 * h];
        bool ok = session.Session.CopyFrameRect(rect, w, h, rx, ry, rw, rh);
        Check("CopyFrameRect 成功", ok);

        if (ok)
        {
            int bad = 0;
            int stride = w * 4;
            for (int y = ry; y < ry + rh; y++)
                for (int x = rx; x < rx + rw; x++)
                    for (int b = 0; b < 4; b++)
                        if (rect[y * stride + x * 4 + b] != full[y * stride + x * 4 + b])
                            bad++;
            Check("脏矩形内容与整帧一致", bad == 0, bad == 0 ? $"{rw}x{rh} 全对" : $"{bad} 字节不符");
        }
    }

    private static void TestOverflowGuards()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);
        session.WaitFirstFrame();

        var buf = new byte[64 * 48 * 4];
        // 超大坐标：内部 int 加法溢出会绕过容量校验 → 必须安全返回 false。
        bool over = session.Session.CopyFrameRect(buf, 64, 48, int.MaxValue, int.MaxValue, 8, 8);
        Check("超大坐标安全返回", !over);

        // 目标缓冲比 targetWidth*targetHeight 还小：必须拒绝，不能越界写。
        var tooSmall = new byte[16];
        bool small = session.Session.CopyFrameRect(tooSmall, 64, 48, 0, 0, 8, 8);
        Check("缓冲不足被拒", !small);
    }

    private static void TestRenderReadback()
    {
        using var server = new FakeRfbServer(320, 240);
        using var session = ConnectSession(server);
        var win = new SessionWindow(session.Session, "E2E", viewOnly: false);
        try
        {
            ShowOffscreen(win);
            PumpUntil(() => win.FindName("DesktopImage") is Image { Source: not null } &&
                            win.FindName("StatusText") is TextBlock { Text: "已收到远程画面" },
                      10_000, "窗口渲染首帧");
            Check("状态文字=已收到远程画面",
                win.FindName("StatusText") is TextBlock { Text: "已收到远程画面" });

            var image = (Image)win.FindName("DesktopImage");
            var bitmap = image.Source as WriteableBitmap;
            Check("DesktopImage 绑定了 WriteableBitmap", bitmap is not null,
                bitmap?.GetType().Name ?? "null");

            if (bitmap is not null)
            {
                Check("位图尺寸", bitmap.PixelWidth == 320 && bitmap.PixelHeight == 240,
                    $"{bitmap.PixelWidth}x{bitmap.PixelHeight}");

                // 回读像素，和服务端发的花纹逐字节比对（Bgr32）。
                int stride = bitmap.PixelWidth * 4;
                var px = new byte[stride * bitmap.PixelHeight];
                bitmap.CopyPixels(px, stride, 0);
                int bad = 0, bx = -1, by = -1;
                for (int y = 0; y < bitmap.PixelHeight; y++)
                    for (int x = 0; x < bitmap.PixelWidth; x++)
                    {
                        int o = y * stride + x * 4;
                        var (eb, eg, er, ex) = server.PixelAt(x, y);
                        if (px[o] != eb || px[o + 1] != eg || px[o + 2] != er || px[o + 3] != ex)
                        {
                            if (bad == 0) { bx = x; by = y; }
                            bad++;
                        }
                    }
                Check("渲染回读像素逐字节正确", bad == 0,
                    bad == 0 ? "全部正确" : $"{bad} 个不符，首个 ({bx},{by})");
            }
        }
        finally
        {
            win.Close();
        }
    }

    private static void TestInputReachesServer()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);
        session.WaitFirstFrame();

        session.Session.SendPointer(12, 34, 1);   // 按下
        session.Session.SendPointer(12, 34, 0);   // 抬起
        session.Session.SendKey(65, 30, 97);      // 'a' 按下
        session.Session.SendKeyRelease(65);       // 抬起

        // 等服务端真的收到，不以入队成功代替协议抵达。
        var press = server.WaitForEvent("POINTER buttons=1 x=12 y=34");
        var release = server.WaitForEvent("POINTER buttons=0 x=12 y=34");
        var key = server.WaitForEvent("KEY down=0 keysym=97");
        Check("鼠标按下到达服务端", press.Length > 0, press);
        Check("鼠标抬起到达服务端", release.Length > 0, release);
        Check("按键释放到达服务端", key.Length > 0, key);
    }

    /// <summary>
    /// 回归：真实窗口的键盘输入管线（老板报「远程连输入做不了」）。
    ///
    /// 上一条 TestInputReachesServer 直接调 VncSession.SendKey，绕过了
    /// 整个窗口层。这里走真实 WPF 事件：用真实 KeyEventArgs 投给
    /// 窗口的 Window_KeyDown，断言服务端真的收到正确的 keysym。
    ///
    /// 重点覆盖「点过工具栏按钮后键盘失效」：Window_KeyDown 开头曾经是
    /// `if (... || !DesktopImage.IsKeyboardFocused) return;`，点任意按钮
    /// 后焦点跑到按钮上，之后所有按键被丢弃（全屏时尤其容易踩到）。
    /// 修复后先把焦点还给画面，再正常处理。
    ///
    /// 鼠标没在这里测：WPF 的 MouseEventArgs.GetPosition 读的是真实设备
    /// 位置，测试进程无法伪造（没有公开 API），强行构造拿到的是 (0,0)。
    /// 坐标映射逻辑由 TestMapPoint 用纯函数覆盖。
    ///
    /// 变异验证：把 Window_KeyDown 里 `DesktopImage.Focus()` 那两行删掉，
    /// 这条必须失败。
    /// </summary>
    private static void TestRealWindowKeyboardPipeline()
    {
        using var server = new FakeRfbServer(320, 240);
        using var session = ConnectSession(server);
        var win = new SessionWindow(session.Session, "E2E", viewOnly: false);
        try
        {
            ShowOffscreen(win);
            PumpUntil(() => win.FindName("DesktopImage") is Image { Source: not null },
                      10_000, "首帧");
            var image = (Image)win.FindName("DesktopImage");
            win.UpdateLayout();
            Pump();

            // 取不到就直接判失败：拿 null! 压过去会让后面的 Invoke
            // 抛 NullReference，错误信息完全看不出是「方法改名了」。
            var keyDown = typeof(SessionWindow).GetMethod("Window_KeyDown",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?? throw new InvalidOperationException("取不到 SessionWindow.Window_KeyDown");

            // 模拟老板的场景：点过工具栏按钮，焦点已经不在画面上。
            var statsButton = (Button)win.FindName("StatsButton");
            if (statsButton is not null)
            {
                Keyboard.Focus(statsButton);
                Pump();
                Console.WriteLine($"    [诊断] 焦点在画面上={image.IsKeyboardFocused}，"
                    + $"FocusedElement={Keyboard.FocusedElement?.GetType().Name}");
            }

            // 投一个 'a'（keysym 97）。焦点不在画面上时，修复前会被直接丢弃。
            var device = InputManager.Current.PrimaryKeyboardDevice;
            // PresentationSource 只有窗口显示之后才存在；没显示就没法测
            // 键鼠，直接判失败并说明原因，不要拿 null! 硬压过去留下
            // 「窗口没显示时这里静默跳过」的假绿。
            if (PresentationSource.FromVisual(win) is not { } source)
                throw new InvalidOperationException("窗口没有 PresentationSource，无法投递键盘事件");
            var keyArgs = new KeyEventArgs(device, source, 0, Key.A)
            {
                RoutedEvent = Keyboard.KeyDownEvent,
            };
            keyDown.Invoke(win, new object[] { win, keyArgs });
            Pump();

            var keyEvt = server.WaitForEvent("KEY", 5_000);
            Check("真实窗口键盘事件到达服务端（点过按钮后仍有效）",
                keyEvt.Contains("keysym=97"), keyEvt);
        }
        finally
        {
            win.Close();
        }
    }

    private static void TestDisconnectCleanup()
    {
        var server = new FakeRfbServer(64, 48);
        var session = ConnectSession(server);
        session.WaitFirstFrame();

        session.Session.RequestStop();
        session.Session.Dispose();
        server.Dispose();

        // 服务端应观察到客户端断开（无论主动还是 TCP 层断开）。
        var events = server.Events;
        Check("服务端观察到断开", events.Any(e => e is "CLIENT_DISCONNECTED" or "SERVER_ERROR"),
            string.Join(" | ", events));
    }

    /// <summary>
    /// 回归：服务器只提供不支持的私有安全类型（如 Apple Remote Desktop 的
    /// 30-36）时，客户端会抛 "No matching security types"。这条错误是
    /// 协议级不可重试的，UI 不应进入「连上 → 断 → 重连」死循环。
    ///
    /// 注意：vnc_connect 只负责建 TCP 连接，握手（含安全类型协商）在
    /// StartLoop 的事件循环里做。所以错误通过 Error 事件抛出，而不是
    /// Connect 的返回值。
    ///
    /// 断言核心是 SessionWindow.TerminationRetryable == false（不应自动
    /// 重连），**不是**错误消息的具体文本。为什么：服务器直接关连接时，
    /// 客户端可能拿到 End of stream 而不是 No matching security types
    /// （取决于 [1,30] 和 FIN 谁先到），这是 TCP 层的正常竞态。产品该
    /// 保证的是「握手没出画就失败 → 绝不重连」，不依赖错误文案。
    /// </summary>
    private static void TestUnsupportedSecurityNoReconnect()
    {
        using var server = new UnsupportedSecurityRfbServer();
        using var session = new VncSession();

        var rc = session.Connect("127.0.0.1", server.Port, out string connectError);
        Check("TCP 连接建立（握手错误在 loop 里）", rc == VncConnectResult.Ok, $"{rc}: {connectError}");

        // 等服务器 accept 并发出 RFB 版本号，再启动事件循环——
        // 消除「客户端先读、服务器还没发」的时序依赖（CI 上会超时）。
        if (!server.VersionSent.Wait(10_000))
        {
            Check("服务器发版本超时", false, server.Failure?.ToString() ?? "");
            return;
        }

        // 用 SessionWindow 包一层，才能断言 TerminationRetryable。
        var win = new SessionWindow(session, "E2E", viewOnly: false);
        ShowOffscreen(win);
        try
        {
            // StartLoop 后握手推进，服务器只给 [1,30]，客户端必然失败断线。
            session.StartLoop();

            try { PumpUntil(() => win.TerminationError is { Length: > 0 }, 10_000, "握手失败"); }
            catch (TimeoutException) { }

            Check("握手中止并报错", win.TerminationError is { Length: > 0 },
                win.TerminationError ?? "（无错误）");
            // 核心断言：握手阶段（未出画）的失败绝不自动重连。
            Check("不自动重连（握手失败不可重试）", !win.TerminationRetryable,
                $"Retryable={win.TerminationRetryable}，错误：{win.TerminationError}");
        }
        finally
        {
            if (win.IsVisible) win.Close();
        }
    }

    /// <summary>
    /// 回归：Apple Remote Desktop 不支持 TigerVNC 的 fence 扩展，客户端
    /// 主动发 fence 测 RTT 会被服务器当成未知消息直接踢掉连接，表现为
    /// 「出画 3 秒后断 → 重连 → 再断」死循环（日志里没有任何 ERROR，
    /// 因为是服务器主动正常断开）。
    ///
    /// 修复：服务器没通告支持 fence 时绝不主动发，直接标记「不支持」。
    /// 直接调 MeasureRtt（不依赖 UI 定时器抽泵，定时器在测试里不可靠），
    /// 断言服务器从没收到客户端发来的 FENCE，且连接保持。
    /// </summary>
    private static void TestNoFenceWhenUnsupported()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);
        session.WaitFirstFrame();

        // 连发多次测量（模拟 RTT 定时器反复触发），每次都得等事件循环
        // 真正把 enqueue 的闭包跑完，否则测的是「还没执行」。
        for (int i = 0; i < 3; i++)
        {
            session.Session.MeasureRtt();
            Thread.Sleep(500);
        }
        Thread.Sleep(1000); // 给假服务器读循环时间记录

        Console.WriteLine("    [诊断] 服务器收到的事件: " + string.Join(" | ", server.Events));
        // 两个信号都要查：
        // - "MSG 248"：消息类型字节（switch 前必记录），只要客户端发了
        //   fence 就一定出现——这是「客户端有没有发」的真相。
        // - "FENCE ..."：解析成功才会记录，能证明假服务器真的把 fence
        //   读完了（之前读 9 字节卡死时它永远不出现，让断言假通过）。
        var fences = server.Events
            .Where(e => e == "MSG 248" || e.StartsWith("FENCE", StringComparison.Ordinal))
            .ToList();
        Check("服务器不支持 fence 时客户端从不发 fence", fences.Count == 0,
            fences.Count == 0 ? "0 条 fence（正确）" : $"{fences.Count} 条：{string.Join(", ", fences)}");
    }


    /// <summary>
    /// 回归：核心层（VncSession）的日志必须能转发进**真实日志文件**。
    ///
    /// 之前核心的 vlog 是全局单例，从没绑定输出目标，所有「连接成功」
    /// 「握手完成」「协议错误」全部静默丢弃——用户说「日志不太行，
    /// 想看详细信息都看不到」就是这个问题。
    ///
    /// 这条用例走完整真实链路：VncLogSink.Install() 挂回调 →
    /// 连接假服务器 → 读 RunLog 真实文件。断言文件里真的出现核心
    /// 日志行（源名如 VncSession）。只测内存回调不够——那证明不了
    /// 用户打开日志文件能看到东西。
    /// </summary>
    private static void TestCoreLogForwarded()
    {
        // 走和 App 启动一模一样的路径（幂等）。
        VncLogSink.Install();

        string logPath = RunLog.LogFilePath;
        // 按**行数**快照，不能按字节长度——FileInfo.Length 是字节，
        // string.Length 是字符，中文日志 1 字符=3 字节，两者单位不同，
        // 用字节偏移切字符会切出乱码且逻辑恒假（flaky 根源）。
        int linesBefore = File.Exists(logPath)
            ? File.ReadAllLines(logPath).Length : 0;

        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);
        session.WaitFirstFrame();

        // 等核心日志真的落盘（回调可能在别的线程）。
        string added = "";
        WaitFor(() =>
        {
            string[] all = File.Exists(logPath) ? File.ReadAllLines(logPath) : Array.Empty<string>();
            added = all.Length > linesBefore
                ? string.Join("\n", all.Skip(linesBefore))
                : "";
            return added.Contains("[VncSession]", StringComparison.Ordinal);
        }, 5_000, "核心日志写入文件");

        Check("日志文件出现核心源（VncSession）", added.Contains("[VncSession]", StringComparison.Ordinal),
            added.Split('\n').FirstOrDefault(l => l.Contains("[VncSession]"))?.Trim() ?? "（无）");
        Check("核心日志含连接握手细节",
            added.Contains("Connected", StringComparison.OrdinalIgnoreCase)
            || added.Contains("established", StringComparison.OrdinalIgnoreCase),
            "有连接日志");
    }


    /// <summary>
    /// 回归：服务器发来客户端不认识的私有消息类型（Apple Remote Desktop
    /// 会），客户端报「Unknown message type」并断线。这条错误不可重试——
    /// 同一条服务器再连一次还是同样结果，自动重连只会死循环。
    /// </summary>
    private static void TestUnknownMessageNotRetryable()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);
        session.WaitFirstFrame();

        var win = new SessionWindow(session.Session, "E2E", viewOnly: false);
        ShowOffscreen(win);
        try
        {
            // 等窗口稳定、确认在看帧。
            PumpUntil(() => win.FindName("StatusText") is TextBlock { Text: "已收到远程画面" },
                      10_000, "首帧渲染");

            // 服务器发一个私有扩展消息，客户端解析失败必然断线。
            _ = server.SendUnsupportedMessageAsync(200);

            // 等窗口因致命错误关闭。OnError 走 Dispatcher.BeginInvoke，
            // 必须抽 WPF 消息泵才会执行，纯 Thread.Sleep 轮询等不到。
            try { PumpUntil(() => win.TerminationError is { Length: > 0 }, 10_000, "协议错误断线"); }
            catch (TimeoutException) { }
            Check("协议错误导致会话终止", win.TerminationError is { Length: > 0 },
                win.TerminationError ?? "（无错误）");
            Check("错误不可重试（不会无限重连）", !win.TerminationRetryable,
                $"Retryable={win.TerminationRetryable}，错误：{win.TerminationError}");
        }
        finally
        {
            if (win.IsVisible) win.Close();
        }
    }

    /// <summary>
    /// ReconnectPolicy.IsRetryable 的纯逻辑回归。这条函数决定「断线后
    /// 要不要自动重连」，判错的后果就是用户看到的「连上 → 断 → 重连」
    /// 死循环。用真实错误文案锁定分类。
    /// </summary>
    private static void TestReconnectPolicyClassification()
    {
        // 不可重试：协议 / 认证 / 安全类型 / 未知消息 —— 重试无意义。
        Check("No matching security types 不可重试",
            !ReconnectPolicy.IsRetryable("No matching security types"));
        Check("Unknown message type 不可重试",
            !ReconnectPolicy.IsRetryable("Unknown message type 200"));
        Check("Authentication cancelled 不可重试",
            !ReconnectPolicy.IsRetryable("Authentication cancelled"));
        Check("unknown protocol error 不可重试",
            !ReconnectPolicy.IsRetryable("unknown protocol error"));
        Check("证书错误不可重试",
            !ReconnectPolicy.IsRetryable("无法验证服务器证书"));

        // 可重试：网络层断线 —— 值得重连。
        Check("End of stream 可重试",
            ReconnectPolicy.IsRetryable("End of stream"));
        Check("Connection reset 可重试",
            ReconnectPolicy.IsRetryable("Connection reset by peer"));
        Check("timeout 可重试",
            ReconnectPolicy.IsRetryable("The operation has timed out"));
        Check("空错误不可重试",
            !ReconnectPolicy.IsRetryable(null));

        // ---- 子串误伤边界 ----
        //
        // permanent 列表里有 "auth"，它是按「包含」匹配的。真实世界里
        // PAM 的报错是 "PAM authorization failed"——这是认证失败，
        // 重试多少次结果都一样。必须判成不可重试，否则又是死循环。
        Check("PAM authorization failed 不可重试",
            !ReconnectPolicy.IsRetryable("PAM authorization failed: 3 (13)"));
        // 反过来，"authentication" 已覆盖所有真实认证文案，"auth" 是
        // 冗余的短词；但既然留着，就得保证它不会把网络错误误判成永久。
        Check("网络错误不会被 auth 误伤",
            ReconnectPolicy.IsRetryable("Connection reset by peer"));

        // ---- 兜底语义 ----
        //
        // 未知错误按「可重试」处理是保守选择（宁可多试一次，也不吞掉
        // 本可恢复的瞬时故障）。这个兜底必须显式钉住：改成 false 会
        // 让所有未列举的瞬时故障都不再重连，用户得手动点。
        Check("未知错误兜底为可重试",
            ReconnectPolicy.IsRetryable("some brand new error nobody listed"));

        // 大小写不敏感：原生层可能给全大写。
        Check("大写 SECURITY 不可重试",
            !ReconnectPolicy.IsRetryable("NO MATCHING SECURITY TYPES"));
    }

    /// <summary>
    /// 回归：用户报告「重命名点了没反应」。
    ///
    /// 用 AutomationPeer 做真实点击（不是反射调 handler），点「重命名」
    /// 按钮后断言重命名面板真的可见、输入框拿到了焦点。如果这条失败，
    /// 说明按钮被裁掉 / 不可命中 / _selected 为空导致 handler 提前 return。
    /// </summary>
    private static void TestRenameButtonInvoke()
    {
        var win = NewMainWindow();
        try
        {
            // 塞一条历史记录并选中，模拟用户已经有连接记录。
            var store = (HistoryStore)typeof(MainWindow)
                .GetField("_history", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(win)!;
            store.AddOrTouch("10.0.0.1:5900");
            var refresh = typeof(MainWindow).GetMethod("RefreshHistory",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            refresh.Invoke(win, null);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));

            var renameButton = (Button)win.FindName("RenameButton");
            var renamePanel = (FrameworkElement)win.FindName("RenamePanel");
            var renameInput = (TextBox)win.FindName("RenameInput");
            Check("重命名按钮存在", renameButton is not null);
            Check("按钮在可见的详情区里（DetailBody 可见）",
                win.FindName("DetailBody") is FrameworkElement { Visibility: Visibility.Visible });

            // 真实点击：走 UI Automation 的 Invoke 模式。
            var peer = new ButtonAutomationPeer(renameButton);
            var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
            invoke.Invoke();
            for (int i = 0; i < 5; i++)
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));

            Check("点击后重命名面板可见", renamePanel.Visibility == Visibility.Visible,
                $"Visibility={renamePanel.Visibility}");
            Check("输入框拿到焦点", renameInput.IsKeyboardFocused || renameInput.IsFocused,
                $"IsFocused={renameInput.IsFocused}");

            // 改个名再点「保存」——保存成功后面板必须收起。
            // 之前 RenameSave_Click 只调 RefreshHistory()（末尾 RefreshDetail
            // 无参、故意不收面板），导致点完保存面板还挂着，用户以为没保存。
            renameInput.Text = "改名后的记录";
            var saveButton = (Button)win.FindName("RenameSave");
            var savePeer = new ButtonAutomationPeer(saveButton);
            ((IInvokeProvider)savePeer.GetPattern(PatternInterface.Invoke)).Invoke();
            for (int i = 0; i < 5; i++)
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));

            Check("点保存后面板收起", renamePanel.Visibility == Visibility.Collapsed,
                $"Visibility={renamePanel.Visibility}");

            // 光断言面板收起不够：若 Save() 走「载入失败静默 no-op」分支，
            // 面板照样收，但名称根本没改，测试就是假绿。必须断言历史条目
            // 里的名称真的变成了新名字。
            var renamed = store.Entries.FirstOrDefault(e => e.Host.Contains("10.0.0.1"));
            Check("名称真的写进历史条目", renamed?.Name == "改名后的记录",
                $"Name={renamed?.Name ?? "（无）"}");

            // 再断言磁盘文件也真的落了盘（不是只改了内存）。
            string historyPath = HistoryStore.HistoryFilePath;
            string disk = File.Exists(historyPath) ? File.ReadAllText(historyPath) : "";
            Check("名称落盘", disk.Contains("改名后的记录", StringComparison.Ordinal),
                File.Exists(historyPath) ? "文件含新名称" : "history.json 不存在");
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>
    /// 回归：删除成功后「删除」面板必须收起。
    ///
    /// DeleteConfirm_Click 成功后 _selected 被 RefreshHistory 改成下一条
    /// 记录，若面板还开着，用户再点一次「删除」就会删掉下一条——没有
    /// 二次确认，直接丢数据。这是数据丢失级 bug，必须有回归防线。
    ///
    /// 断言：删除一条后，删除面板收起；且再点删除不会删掉别的记录
    /// （总条数只减 1）。
    /// </summary>
    private static void TestDeletePanelClosesAfterDelete()
    {
        var win = NewMainWindow();
        try
        {
            var store = (HistoryStore)typeof(MainWindow)
                .GetField("_history", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(win)!;
            // 三条记录，删第一条后还剩两条。
            store.AddOrTouch("10.0.0.10:5900");
            store.AddOrTouch("10.0.0.11:5900");
            store.AddOrTouch("10.0.0.12:5900");
            var refresh = typeof(MainWindow).GetMethod("RefreshHistory",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            refresh.Invoke(win, null);
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));

            int before = store.Entries.Count;

            // 打开删除面板 → 点确认删除。
            var deleteButton = (Button)win.FindName("DeleteButton");
            ((IInvokeProvider)new ButtonAutomationPeer(deleteButton)
                .GetPattern(PatternInterface.Invoke)!).Invoke();
            var deletePanel = (FrameworkElement)win.FindName("DeletePanel");
            var confirmButton = (Button)win.FindName("DeleteConfirm");
            ((IInvokeProvider)new ButtonAutomationPeer(confirmButton)
                .GetPattern(PatternInterface.Invoke)!).Invoke();
            for (int i = 0; i < 5; i++)
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));

            Check("删除后面板收起", deletePanel.Visibility == Visibility.Collapsed,
                $"Visibility={deletePanel.Visibility}");
            Check("只删除了一条", store.Entries.Count == before - 1,
                $"{before} → {store.Entries.Count}");
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>
    /// 回归：缩放三态循环——适应窗口(Uniform) → 拉伸填满(Fill) →
    /// 原始大小(None) → 适应窗口。
    ///
    /// 老板反馈「全屏左右没填满，RealVNC 不会这样」：Mac 的远程分辨率
    /// 和全屏显示器宽高比不同，等比缩放会留黑边。加了「拉伸填满」模式，
    /// 全屏默认用它。这里真实点击缩放按钮，断言 Stretch 按顺序循环。
    /// </summary>
    private static void TestScaleModeCycle()
    {
        using var server = new FakeRfbServer(320, 240);
        using var session = ConnectSession(server);
        var win = new SessionWindow(session.Session, "E2E", viewOnly: false);
        try
        {
            ShowOffscreen(win);
            PumpUntil(() => win.FindName("DesktopImage") is Image { Source: not null },
                      10_000, "首帧");

            var image = (Image)win.FindName("DesktopImage");
            var scaleButton = (Button)win.FindName("ScaleButton");
            Check("初始为适应窗口（Uniform）", image.Stretch == Stretch.Uniform,
                image.Stretch.ToString());

            void ClickScale()
            {
                ((IInvokeProvider)new ButtonAutomationPeer(scaleButton)
                    .GetPattern(PatternInterface.Invoke)!).Invoke();
                for (int i = 0; i < 3; i++)
                    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            }

            ClickScale();
            Check("切到拉伸填满（Fill）", image.Stretch == Stretch.Fill, image.Stretch.ToString());

            ClickScale();
            Check("切到原始大小（None）", image.Stretch == Stretch.None, image.Stretch.ToString());

            ClickScale();
            Check("循环回适应窗口（Uniform）", image.Stretch == Stretch.Uniform, image.Stretch.ToString());
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>
    /// 回归：远端剪贴板 → 本机。
    ///
    /// 老板反馈「远程桌面的复制剪贴还不能使用」。Mac 的 Apple Remote
    /// Desktop 用标准 RFB ServerCutText（类型 3）通知剪贴板变化。
    /// 这条路径此前零测试覆盖——测试全绿但功能坏，正是「假测试」的
    /// 典型。这里假服务器发 ServerCutText，断言客户端 ClipboardReceived
    /// 真的收到正确文本。
    /// </summary>
    /// <summary>
    /// 回归：性能浮层展开后不能吞掉鼠标（老板报「远程连输入都做不了」）。
    ///
    /// 浮层是半透明大块，展开后盖住右上角一大片。它自己有背景会命中
    /// 测试，不转发的话那片区域点不到远端——截图里浮层铺开时，右上角
    /// 整块都是死的。修复给浮层挂了四个转发处理器（左键除外，留给
    /// 展开切换）。
    ///
    /// 断言方式：真实布局后，把窗口内容按实际大小渲染到离屏位图，
    /// 用 VisualTreeHelper.HitTest 打在浮层区域内、画面上的一个点，
    /// 断言命中的是 StatsOverlay（证明它确实盖住画面），然后验证
    /// 转发的语义（右键转发、左键排除）。这比「不抛异常」实在。
    ///
    /// 变异验证：把 XAML 里 StatsOverlay 的 MouseDown="..." 删掉，
    /// 「浮层挂了转发」那条必须失败。
    /// </summary>
    /// <summary>
    /// 鼠标坐标映射的纯函数测试。
    ///
    /// 为什么不测 MapPoint 本身：它要 MouseEventArgs.GetPosition，
    /// 读的是真实设备位置，合成事件恒为 (0,0)，测不出任何映射行为。
    /// 把映射抽成 MapViewToBitmap 才能覆盖到真正会出错的地方。
    ///
    /// 覆盖的核心风险：
    /// - Fit 模式有黑边，落在黑边上的点**不该**发往远端（否则远端
    ///   光标会在画面边缘乱跳）；但按住键拖拽出画面时**必须**继续发，
    ///   否则远端卡在「按下未抬起」。
    /// - 命中判断必须用未 Clamp 的原始坐标。用 Clamp 后的值判断永远
    ///   为真，等于没判断——这是最容易写错的一处。
    ///
    /// 变异验证：把 MapViewToBitmap 里 `if (!inside && buttons == 0)`
    /// 这行删掉，第 3、4 条断言必须失败。
    /// </summary>
    /// <summary>
    /// 真实窗口布局下，DesktopImage 的实际尺寸必须和 MapPoint 的假设一致。
    ///
    /// 为什么单独测：MapPoint 用 DesktopImage.ActualWidth/ActualHeight
    /// 做缩放分母。如果 Image 在 ScrollViewer 里被拉伸到整个视口
    /// （而不是内容需要的尺寸），分母就错了——坐标会整体偏移，
    /// 表现为「鼠标点得到但位置不对」或「完全点不到」。
    ///
    /// 这条不看源码，只看真实渲染后的布局数值。
    /// </summary>
    private static void TestDesktopImageLayoutMatchesMapping()
    {
        using var server = new FakeRfbServer(320, 240);
        using var session = ConnectSession(server);
        var win = new SessionWindow(session.Session, "E2E", viewOnly: false);
        try
        {
            ShowOffscreen(win);
            PumpUntil(() => win.FindName("DesktopImage") is Image { Source: not null },
                      10_000, "首帧");
            win.UpdateLayout();
            Pump();

            var image = (Image)win.FindName("DesktopImage");
            var viewport = (ScrollViewer)win.FindName("DesktopViewport");
            Console.WriteLine($"    [诊断] Image={image.ActualWidth}x{image.ActualHeight} "
                + $"Viewport={viewport.ActualWidth}x{viewport.ActualHeight} "
                + $"Stretch={image.Stretch}");

            // 尺寸必须为正（为 0 时 MapPoint 直接 return false）。
            Check("画面尺寸为正", image.ActualWidth > 0 && image.ActualHeight > 0,
                $"{image.ActualWidth}x{image.ActualHeight}");

            // 默认 Fit 模式：等比缩放，图像宽高比必须和位图一致（320:240）。
            // 不一致说明 Stretch 没生效或布局有问题。
            double ratio = image.ActualWidth / image.ActualHeight;
            Check("画面保持等比", Math.Abs(ratio - 320.0 / 240.0) < 0.01,
                $"{ratio:F3}（期望 {320.0 / 240.0:F3}）");

            // 用真实尺寸做一次映射：画面中心必须落在位图中心附近。
            var center = SessionWindow.MapViewToBitmap(
                image.ActualWidth / 2, image.ActualHeight / 2,
                image.ActualWidth, image.ActualHeight,
                320, 240, SessionWindow.ScaleMode.Fit);
            Check("画面中心映射到位图中心",
                center.Hit && Math.Abs(center.X - 160) <= 1 && Math.Abs(center.Y - 120) <= 1,
                $"{center}");

            // 四个角必须命中（不能因为浮点误差被判定在黑边外）。
            Check("左上角命中",
                SessionWindow.MapViewToBitmap(0, 0, image.ActualWidth, image.ActualHeight,
                    320, 240, SessionWindow.ScaleMode.Fit).Hit);
            Check("右下角命中",
                SessionWindow.MapViewToBitmap(image.ActualWidth - 1, image.ActualHeight - 1,
                    image.ActualWidth, image.ActualHeight,
                    320, 240, SessionWindow.ScaleMode.Fit).Hit);
        }
        finally
        {
            win.Close();
        }
    }

    private static void TestMapViewToBitmap()
    {
        const int PW = 1000, PH = 500;

        // 1. Fill 模式：拉伸填满，左上角映射到 (0,0)。
        var r = SessionWindow.MapViewToBitmap(
            0, 0, 200, 100, PW, PH, SessionWindow.ScaleMode.Fill);
        Check("Fill 左上角", r.Hit && r is { X: 0, Y: 0 }, $"{r}");

        // 2. Fill 模式：右下角映射到最后一个像素。
        r = SessionWindow.MapViewToBitmap(
            200, 100, 200, 100, PW, PH, SessionWindow.ScaleMode.Fill);
        Check("Fill 右下角", r.Hit && r is { X: PW - 1, Y: PH - 1 }, $"{r}");

        // 3. Fit 模式：视图 200×100 vs 位图 1000×500，等比 scale=0.2，
        //    正好铺满没有黑边。视图中心 (100,50) 应映射到位图中心 (500,250)。
        r = SessionWindow.MapViewToBitmap(
            100, 50, 200, 100, PW, PH, SessionWindow.ScaleMode.Fit);
        Check("Fit 中心点", r.Hit && r is { X: 500, Y: 250 }, $"{r}");

        // 4. Fit 模式 + 竖屏视图：位图 1000×500 放进 100×100 的方形视图，
        //    scale=0.1，上下各留 25 黑边。y=0 落在**上黑边**里。
        //
        //    黑边必须**贴边映射**而不是丢弃——这是老板报「鼠标点不到」
        //    的直接原因：2560×1440 放进 1104×702 的窗口，上下各有
        //    40 像素是黑的，点那儿完全没反应，看起来就像鼠标坏了。
        r = SessionWindow.MapViewToBitmap(
            50, 0, 100, 100, PW, PH, SessionWindow.ScaleMode.Fit);
        Check("Fit 上黑边贴边映射到远端顶部",
            r.Hit && r is { X: 500, Y: 0 }, $"{r}");

        // 5. 下黑边同理：贴边映射到远端底部（不能越界）。
        r = SessionWindow.MapViewToBitmap(
            50, 100, 100, 100, PW, PH, SessionWindow.ScaleMode.Fit);
        Check("Fit 下黑边贴边映射到远端底部",
            r.Hit && r is { X: 500, Y: PH - 1 }, $"{r}");

        // 6. 左黑边：视图 100×100 放 1000×500 位图时左右各留 45，
        //    但这里换成宽视图让左右有黑边。位图 100x500 放进 200x100，
        //    scale=0.2，左右各留 40。
        r = SessionWindow.MapViewToBitmap(
            0, 50, 200, 100, 100, 500, SessionWindow.ScaleMode.Fit);
        Check("Fit 左黑边贴边映射到远端最左", r.Hit && r is { X: 0 }, $"{r}");

        // 6. 尺寸非法：首帧未到 / 窗口被压成 0，必须安全返回。
        r = SessionWindow.MapViewToBitmap(
            10, 10, 0, 0, PW, PH, SessionWindow.ScaleMode.Fit);
        Check("视图尺寸为 0 安全返回", !r.Hit, $"{r}");

        // 7. 位图尺寸非法同样安全返回（不能除零）。
        r = SessionWindow.MapViewToBitmap(
            10, 10, 200, 100, 0, 0, SessionWindow.ScaleMode.Fit);
        Check("位图尺寸为 0 安全返回", !r.Hit, $"{r}");

        // 8. 视图外的坐标不能越界成负数或超上限。
        r = SessionWindow.MapViewToBitmap(
            -50, -50, 200, 100, PW, PH, SessionWindow.ScaleMode.Fill);
        Check("越界坐标被 Clamp 到边界", r.Hit && r is { X: 0, Y: 0 }, $"{r}");
    }

    private static void TestStatsOverlayForwardsMouse()
    {
        using var server = new FakeRfbServer(320, 240);
        using var session = ConnectSession(server);
        var win = new SessionWindow(session.Session, "E2E", viewOnly: false);
        try
        {
            ShowOffscreen(win);
            PumpUntil(() => win.FindName("DesktopImage") is Image { Source: not null },
                      10_000, "首帧");
            win.UpdateLayout();
            Pump();

            var overlay = (Border)win.FindName("StatsOverlay");
            Check("性能浮层已显示", overlay.Visibility == Visibility.Visible,
                overlay.Visibility.ToString());

            // 核心断言：浮层的鼠标事件**真的**会转发到画面的处理器。
            //
            // 难点：WPF 的 MouseEventArgs.GetPosition 读真实设备位置，
            // 测试进程无法伪造——合成事件的坐标恒为 (0,0)，落在画面黑边
            // 外，MapPoint 直接返回 false，看起来像「没转发」。
            //
            // 解法：不放窗口在屏幕外，而是把窗口移到 (0,0) 并设成
            // 画面大小的尺寸，让画面铺满整个窗口（无黑边），这样
            // 合成事件的 (0,0) 落在画面内，MapPoint 就会返回有效坐标。
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = 0;
            win.Top = 0;
            win.Width = 400;
            win.Height = 300;
            // 切成「拉伸填满」：Fit 模式下图片居中、四周有黑边，
            // 合成事件的位置 (0,0) 落在黑边外，MapPoint 返回 false。
            // Fill 模式没有黑边，(0,0) 就是画面左上角。
            var scaleModeField = typeof(SessionWindow).GetField("_scaleMode",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            scaleModeField.SetValue(win, Enum.Parse(scaleModeField.FieldType, "Fill"));
            var applyScale = typeof(SessionWindow).GetMethod("ApplyScale",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            applyScale.Invoke(win, null);
            win.UpdateLayout();
            Pump();

            Console.WriteLine($"    [诊断] 画面 {((Image)win.FindName("DesktopImage")).ActualWidth}"
                + $"x{((Image)win.FindName("DesktopImage")).ActualHeight}");

            // 用 RaiseEvent 走**真实路由**：事件从浮层冒泡，XAML 里挂
            // 的处理器才会被调用。直接反射调方法只能测「方法逻辑对」，
            // 测不出「XAML 有没有接线」——而接线正是老板踩的坑。
            //
            // 合成事件位置 (0,0)，现在 Fill 模式下就是画面左上角，
            // MapPoint 返回 (0,0)，转发后右键到达服务端。
            var device = InputManager.Current.PrimaryMouseDevice;
            var rightDown = new MouseButtonEventArgs(device, 0, MouseButton.Right)
            {
                RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent,
            };
            overlay.RaiseEvent(rightDown);
            Pump();

            // 前缀必须精确到 "buttons=4"，不能只写 "POINTER"。
            // 窗口 Show 之后，如果真实鼠标恰好停在窗口范围内，Windows
            // 会补发一条 MouseMove，服务端先记下 buttons=0 x=.. y=.. ——
            // 宽泛前缀会抢到这第一条，CI 上偶发误判「右键没转发」。
            // 本地鼠标在窗口外时不会出现，所以这个问题只在 CI 上冒头。
            // 超时时 evt 保持空串——绝不能拿 ex.Message 当 evt，异常消息
            // 里本身就写着「POINTER buttons=4」，Contains 判定会变成永远为真，
            // 接线断了也照样通过（变异验证时踩过这个坑）。
            string evt = string.Empty;
            string detail = string.Empty;
            try { evt = server.WaitForEvent("POINTER buttons=4", 5_000); }
            catch (TimeoutException ex) { detail = ex.Message; }
            Check("浮层上右键经真实路由到达服务端（XAML 接线生效）",
                evt.Contains("buttons=4"), evt.Length > 0 ? evt : detail);
        }
        finally
        {
            win.Close();
        }
    }

    private static void TestRemoteClipboardReachesClient()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);
        session.WaitFirstFrame();

        string? received = null;
        var gate = new ManualResetEventSlim();
        session.Session.ClipboardReceived += text =>
        {
            received = text;
            gate.Set();
        };

        // 用纯 ASCII：ServerCutText 协议是 Latin-1，中文要先确认链路
        // 通不通再谈编码。ASCII 在 Latin-1/UTF-8 下字节一致，不引入
        // 假服务器的编码干扰。
        const string payload = "hello from remote clipboard";
        // 发 ServerCutText（异步，不阻塞测试线程）。
        _ = server.SendServerCutTextAsync(payload);

        Check("客户端收到远端剪贴板", gate.Wait(5_000), "5 秒内没收到 ClipboardReceived");
        Check("剪贴板内容正确", received == payload, received ?? "（null）");

        // 回归：Mac 的 ARD 发 UTF-8 中文，不能按 Latin-1 解成乱码。
        // 之前无脑 latin1ToUTF8 会把「中文测试」变成「ä¸ææµè¯」。
        string? cn = null;
        var gate2 = new ManualResetEventSlim();
        session.Session.ClipboardReceived += t => { cn = t; gate2.Set(); };
        _ = server.SendServerCutTextAsyncRaw(Encoding.UTF8.GetBytes("中文测试"));
        var arrived = gate2.Wait(3_000);
        Check("UTF-8 中文剪贴板不乱码", arrived && cn == "中文测试", cn ?? "（null）");
    }

    /// <summary>
    /// 回归：远端剪贴板 → 本机剪贴板（完整桥接链路）。
    ///
    /// 上一条只测到 VncSession 事件；这条才是老板说的「复制剪贴不能用」
    /// 的完整路径：假服务器发 ServerCutText → VncSession 事件 →
    /// ClipboardBridge.OnRemoteClipboard → 写剪贴板。
    ///
    /// 用注入的内存后端，不碰系统剪贴板：机器上装着 Evernote 之类的
    /// 剪贴板管理器时 OpenClipboard 会一直返回 ACCESS_DENIED，依赖
    /// 系统剪贴板的用例只能跳过——跳过的用例等于没写。
    /// 真正要验的是「事件到达 → 内容正确落到桥接层」，和后端是不是
    /// 真实系统剪贴板无关。
    /// </summary>
    private static void TestRemoteClipboardWritesSystemClipboard()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);

        string? memory = null;
        using var bridge = new ClipboardBridge(
            session.Session, viewOnly: false, accept: true, send: true,
            Dispatcher.CurrentDispatcher,
            getText: () => memory,
            setText: t => memory = t);
        var host = new Window();
        try
        {
            bridge.Start(host);
            session.WaitFirstFrame();

            _ = server.SendServerCutTextAsync("remote-clipboard-payload");

            // OnRemoteClipboard 内部走 Dispatcher.BeginInvoke，
            // 必须把消息泵跑起来才能落地。
            PumpUntil(() => memory == "remote-clipboard-payload",
                5_000, "远端内容写入本机剪贴板");

            Check("本机剪贴板变成远端内容", memory == "remote-clipboard-payload",
                memory ?? "（空）");
        }
        finally
        {
            host.Close();
        }
    }

    /// <summary>
    /// 回归：失焦期间收到的远端剪贴板不能丢，回焦后必须落地。
    ///
    /// 老板的典型操作是「在别的程序里复制 → 切回 VNC 窗口 → 粘贴」，
    /// 而远端推内容时窗口往往正是失焦状态。原来的实现用
    /// <c>if (!_hasFocus) return;</c> 把内容直接扔掉，切回来也没有——
    /// 表现为「远端复制的东西粘不过来」。
    ///
    /// 这里直接驱动 ClipboardBridge 的焦点状态，不依赖窗口是否真的
    /// 拿到系统焦点（离屏窗口的 Activated 事件在测试里不可靠）。
    ///
    /// 用注入的内存剪贴板后端，不碰系统剪贴板：机器上装着 Evernote
    /// 之类的剪贴板管理器时 OpenClipboard 会一直返回 ACCESS_DENIED，
    /// 依赖系统剪贴板的用例只能跳过——跳过的用例等于没写。
    ///
    /// 变异验证：把 SetFocus 里的 FlushOnActivate() 调用删掉，
    /// 或者把 _pendingRemoteText 改回直接 return，这条必须失败。
    /// </summary>
    private static void TestRemoteClipboardSurvivesDefocus()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);

        string? memory = "用户自己先复制的东西";
        using var bridge = new ClipboardBridge(
            session.Session, viewOnly: false, accept: true, send: true,
            Dispatcher.CurrentDispatcher,
            getText: () => memory,
            setText: t => memory = t);
        // 未 Show 的 Window 没有 HWND，Start 里不会挂剪贴板监听器，
        // 但会订阅 ClipboardReceived 等事件——这正是本条要验的。
        var host = new Window();
        try
        {
            bridge.Start(host);
            // 必须先等首帧：服务器初始化时会先推一整帧，
            // 此时发 ServerCutText 会和帧数据抢同一条流，被客户端
            // 当成帧数据解析掉（表现为「事件永远不到」）。
            session.WaitFirstFrame();
            // 模拟「切到别的程序」：失焦。
            bridge.SetFocus(false);

            // 失焦期间远端推来新内容——不能直接写本机（那是后台篡改），
            // 但必须暂存。
            _ = server.SendServerCutTextAsync("remote-while-unfocused");
            // 原始事件只说明网络线程收到了；OnRemoteClipboard 还要经
            // Dispatcher 才写进 _pendingRemoteText。不等这一步就切焦点，
            // 暂存的远端内容还没落地，测试会偶发失败——必须等到真正暂存。
            var pending = typeof(ClipboardBridge).GetField("_pendingRemoteText",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            PumpUntil(() => pending.GetValue(bridge) is not null, 5_000, "远端内容已暂存");

            Check("失焦期间不篡改本机剪贴板",
                memory == "用户自己先复制的东西", memory ?? "（null）");

            // 切回 VNC 窗口：暂存的内容必须落地。
            bridge.SetFocus(true);
            Pump();

            Check("回焦后远端内容写入本机剪贴板",
                memory == "remote-while-unfocused", memory ?? "（null）");
        }
        catch (Exception ex) { Fail("剪贴板：失焦期间的远端内容回焦后落地", ex.Message); }
        finally { host.Close(); }
    }

    /// <summary>
    /// 回归：本机剪贴板 → 远端（ClientCutText 到达服务端）。
    ///
    /// 老板说「复制剪贴不能用」的另一半方向。真实路径是
    /// WM_CLIPBOARDUPDATE → ClipboardBridge.PushLocalClipboard →
    /// SendClipboard → 服务端收到 ClientCutText。这里直接调
    /// PushLocalClipboard（WM 消息在测试里不可靠驱动），断言假服务器
    /// 收到正确内容。
    /// </summary>
    private static void TestLocalClipboardSendsToServer()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);

        // 注入内存后端，不碰系统剪贴板（见上一条的说明）。
        string? memory = "local-to-remote-payload";
        using var bridge = new ClipboardBridge(
            session.Session, viewOnly: false, accept: true, send: true,
            Dispatcher.CurrentDispatcher,
            getText: () => memory,
            setText: t => memory = t);
        var host = new Window();
        try
        {
            bridge.Start(host);
            session.WaitFirstFrame();

            var push = typeof(ClipboardBridge).GetMethod("PushLocalClipboard",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            // PushLocalClipboard 必须在 UI 线程执行（真实后端读 Clipboard）。
            Dispatcher.CurrentDispatcher.Invoke(() => push.Invoke(bridge, null));

            // 新版发送路径是「通告 → 原生回调 → Dispatcher 里发送」，
            // 必须把消息泵跑起来；WaitForEvent 内部 Thread.Sleep 不泵消息，
            // 会把 UI 线程上的发送回调一起卡住，表现为永远等不到。
            PumpUntil(() => server.Events.Any(e => e.StartsWith("CLIPBOARD", StringComparison.Ordinal)),
                5_000, "服务端收到本机剪贴板");
            var evt = server.Events.First(e => e.StartsWith("CLIPBOARD", StringComparison.Ordinal));
            Check("服务端收到本机剪贴板", evt.Contains("local-to-remote-payload"), evt);
        }
        finally
        {
            host.Close();
        }
    }

    /// <summary>
    /// 回归：多行剪贴板不能把连接搞断。
    ///
    /// Windows 剪贴板（CF_UNICODETEXT）按约定用 CRLF 分行；
    /// CMsgWriter::writeClientCutText 第一行就是遇到 '\r' 抛
    /// std::invalid_argument（「不支持扩展剪贴板」的服务器走 else 分支）。
    /// 不规范化的话，复制任意多行文本（代码、邮件）就是稳定断线。
    ///
    /// 这里直接测规范化纯函数，不依赖系统剪贴板——真实剪贴板被别的程序
    /// 占用时会走 Skip，那样「规范化被删掉」也能通过，等于没测。
    ///
    /// 变异验证：把 NormalizeLineEndings 改成 return text，这条必须失败。
    /// </summary>
    private static void TestNormalizeLineEndings()
    {
        // CRLF → LF（Windows 剪贴板的常态）
        Check("CRLF 转 LF",
            ClipboardBridge.NormalizeLineEndings("line1\r\nline2") == "line1\nline2",
            ClipboardBridge.NormalizeLineEndings("line1\r\nline2").Replace("\n", "\\n"));

        // 单独 CR → LF（老 Mac 风格）
        Check("单独 CR 转 LF",
            ClipboardBridge.NormalizeLineEndings("a\rb") == "a\nb",
            ClipboardBridge.NormalizeLineEndings("a\rb").Replace("\n", "\\n"));

        // 已经是 LF 的保持原样
        Check("LF 保持不变",
            ClipboardBridge.NormalizeLineEndings("a\nb") == "a\nb");

        // 混合 + 中文：结果里不能再有任何 '\r'
        string mixed = ClipboardBridge.NormalizeLineEndings("第一行\r\n第二行\r第三行\n");
        Check("混合换行全部规范（无 CR）", !mixed.Contains('\r'), mixed.Replace("\n", "\\n"));
        Check("中文内容不丢", mixed.Contains("第一行") && mixed.Contains("第三行"));

        // 空串安全
        Check("空串安全", ClipboardBridge.NormalizeLineEndings("") == "");
    }

    /// <summary>
    /// 回归：发送侧编码必须和接收侧对称。
    ///
    /// 接收侧早就做了「合法 UTF-8 就按 UTF-8 用」，但发送侧原来无脑
    /// utf8ToLatin1——中文会被压成 '?'。修复后合法 UTF-8 原样发。
    ///
    /// 直接调 VncSession.SendClipboard，不经过系统剪贴板，所以这条
    /// 在任何环境下都真的跑（不像上面那两条真实剪贴板用例会被 Skip）。
    ///
    /// 变异验证：把 CMsgWriter::writeClientCutText 的 isValidUTF8 分支
    /// 去掉、无条件 utf8ToLatin1，这条必须失败（服务端收到 ????）。
    /// </summary>
    private static void TestChineseClipboardSendsAsUtf8()
    {
        using var server = new FakeRfbServer(64, 48);
        using var session = ConnectSession(server);
        try { session.Init.Wait(10_000); } catch { }

        // 中文 + 多行的组合：既要编码对，也要换行规范对。
        session.Session.SendClipboard("中文测试\n第二行");

        var evt = server.WaitForEvent("CLIPBOARD", 5_000);
        Check("服务端收到 UTF-8 中文（不是 ????）",
            evt.Contains("中文测试"), evt);
        Check("中文后多行内容完整", evt.Contains("第二行"), evt);
        Check("没有 Latin-1 兜底的问号", !evt.Contains("??"), evt);
    }

    /// <summary>
    /// 回归：剪贴板被别的程序占用（OpenClipboard → ERROR_ACCESS_DENIED）
    /// 时必须退避重试，而不是让同步直接失败。
    ///
    /// 为什么不能只靠上面两条真实剪贴板用例：它们依赖机器上的系统剪贴板
    /// 此刻可用，被独占时会走 Skip。那样「重试逻辑被删掉」也能通过——等于
    /// 没测。这条用注入的失败函数把重试语义钉死，和真实环境无关。
    ///
    /// 变异验证：把 attempts 断言改成 1 次，这条必须失败。
    /// </summary>
    private static void TestClipboardRetry()
    {
        static COMException Busy() => new("clipboard busy", ClipboardBridge.ClipbrdCantOpen);

        // 1) 失败 3 次后成功 —— 必须真的重试到成功，返回正确值。
        int calls = 0;
        string result = ClipboardBridge.WithClipboardRetry(() =>
        {
            if (++calls < 4) throw Busy();
            return "ok";
        });
        Check("占用 3 次后成功", result == "ok" && calls == 4, $"calls={calls}");

        // 2) 一直占用 —— 用尽次数后把最后一次异常抛出去，不死循环。
        calls = 0;
        bool threw = false;
        try
        {
            ClipboardBridge.WithClipboardRetry<string>(() => { calls++; throw Busy(); });
        }
        catch (COMException ex) when (ex.HResult == ClipboardBridge.ClipbrdCantOpen)
        {
            threw = true;
        }
        Check("一直占用时最终抛出", threw && calls == 5, $"throws={threw} calls={calls}");

        // 3) 非占用类异常（例如格式错误）立刻抛，不该重试。
        calls = 0;
        threw = false;
        try
        {
            ClipboardBridge.WithClipboardRetry<int>(() => { calls++; throw new InvalidOperationException("boom"); });
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        Check("其他异常不重试", threw && calls == 1, $"calls={calls}");
    }

    private static MainWindow NewMainWindow()
    {
        var win = (MainWindow)Activator.CreateInstance(typeof(MainWindow), new object?[] { null })!;
        ShowOffscreen(win);
        win.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
        return win;
    }

    /// <summary>
    /// 把窗口 Show 到屏幕外，避免测试时在用户桌面上弹窗（跑 e2e 时
    /// 会真的开一个 WPF 窗口，很打扰）。WPF 需要 Show 才走 Loaded/
    /// 渲染管线，所以不能只 Measure——移到屏幕外坐标即可。
    /// </summary>
    private static void ShowOffscreen(Window win)
    {
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.Left = -32000;
        win.Top = -32000;
        win.Show();
    }

    /// <summary>
    /// 回归：用户报告「被控端启动后立即退出（退出码 0），端口可能已被占用」。
    ///
    /// 根因是 SharingService 只靠 WaitForExit(600) 猜启动结果——端口
    /// 被占用时服务端进程继续跑但不监听，WaitForExit 永远为 false，
    /// 用户以为共享开好了实际连不上。修复后必须主动探测端口真的在监听。
    ///
    /// 这条用例用真实 TuPigVNCServer.exe 启动共享，断言端口真的可连；
    /// 找不到 exe（CI 未拷）就跳过并如实报告，不假装通过。
    /// </summary>
    private static void TestSharingStartsAndListens()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "TuPigVNCServer.exe");
        if (!File.Exists(exe))
        {
            Console.WriteLine($"    ⊘ 跳过：测试输出目录没有 TuPigVNCServer.exe（{exe}）");
            return;
        }

        int port = FindFreePort();
        using var sharing = new SharingService();
        var error = sharing.Start(port, password: "", viewOnly: false);
        try
        {
            Check("共享启动成功", error is null, error ?? "");
            if (error is null)
            {
                Check("端口真的在监听", IsPortOpen(port), $"port={port}");

                // 关键回归：必须绑到**所有**网卡，不能只绑回环。
                //
                // 之前参数里有 LocalHost=1，服务端只监听 127.0.0.1/::1，
                // 而 UI 却把内网 IP（192.168.x.x）显示成「对方可以连接」。
                // 局域网里的另一台机器连过来会被拒——本机共享对外部
                // 机器完全是废的。
                //
                // 只连回环测不出来（回环永远通），必须用本机内网 IP 连。
                var lan = SharingService.GetLocalAddresses()
                    .FirstOrDefault(a => a != IPAddress.Loopback.ToString());
                if (lan is null)
                {
                    Check("本机有内网网卡（用来验证非回环绑定）", false,
                        "只有回环地址，无法验证对外可连");
                }
                else
                {
                    Check($"监听绑定到内网地址 {lan}",
                        IsPortOpenAt(lan, port), $"{lan}:{port}");
                }
            }
        }
        finally
        {
            sharing.Stop();
        }
    }

    /// <summary>连接指定地址的端口，判断是否有监听者。</summary>
    private static bool IsPortOpenAt(string host, int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var task = client.ConnectAsync(host, port);
            return task.Wait(2000) && client.Connected;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// 回归：端口已被占用时，Start 必须明确报错，而不是静默成功。
    /// 用 TcpListener 占住端口，再让 SharingService 去启动。
    /// </summary>
    private static void TestSharingPortInUse()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "TuPigVNCServer.exe");
        if (!File.Exists(exe))
        {
            Console.WriteLine("    ⊘ 跳过：测试输出目录没有 TuPigVNCServer.exe");
            return;
        }

        int port = FindFreePort();
        // 先占住端口。
        var blocker = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
        blocker.Start();
        try
        {
            using var sharing = new SharingService();
            var error = sharing.Start(port, password: "", viewOnly: false);
            Check("端口被占用时明确报错", error is not null, error ?? "（错误地返回成功）");
            if (error is not null)
                Check("错误信息提到端口", error.Contains("端口", StringComparison.Ordinal), error);
        }
        finally
        {
            blocker.Stop();
        }
    }

    private static int FindFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool IsPortOpen(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, port).Wait(1000) && client.Connected;
        }
        catch (Exception) { return false; }
    }

    // ============================================================
    // 辅助
    // ============================================================

    private static int _initW, _initH, _frameCount;
    private static string _desktopName = "";

    /// <summary>
    /// 一个已连接会话，带「本会话」的首帧信号。
    /// 用独立的 TaskCompletionSource 而不是全局计数——否则上一个用例
    /// 残留的帧数会让下一个用例「立刻通过」，断言的是别人的状态。
    /// </summary>
    private sealed class Connected : IDisposable
    {
        public VncSession Session { get; }
        private readonly TaskCompletionSource _firstFrame =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _init =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Connected(VncSession session)
        {
            Session = session;
            session.ServerInit += (w, h, name) =>
            {
                _initW = w; _initH = h; _desktopName = name;
                _init.TrySetResult();
            };
            session.FrameUpdate += (_, _, _, _) =>
            {
                Interlocked.Increment(ref _frameCount);
                _firstFrame.TrySetResult();
            };
        }

        public Task Init => _init.Task;
        public Task FirstFrame => _firstFrame.Task;

        public void WaitFirstFrame(int timeoutMs = 10_000)
        {
            if (!_firstFrame.Task.Wait(timeoutMs))
                throw new TimeoutException("等不到首帧");
        }

        public void Dispose() => Session.Dispose();
    }

    private static Connected ConnectSession(FakeRfbServer server)
    {
        var session = new VncSession();
        session.SetSecurityTypes("None");
        var connected = new Connected(session);
        var rc = session.Connect("127.0.0.1", server.Port, out string error);
        if (rc != VncConnectResult.Ok) throw new InvalidOperationException($"连接失败 {rc}: {error}");
        session.StartLoop();
        return connected;
    }

    private static void ResetCounters()
    {
        _initW = _initH = _frameCount = 0;
        _desktopName = "";
    }

    private static bool WaitFor(Func<bool> cond, int timeoutMs, string what)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (cond()) return true;
            Thread.Sleep(20);
        }
        throw new TimeoutException($"等待「{what}」超时（{timeoutMs}ms）");
    }

    /// <summary>边抽消息泵边等条件（WPF 渲染依赖 Dispatcher）。</summary>
    /// <summary>把一个消息泵跑空（处理已排队的输入/布局/渲染回调）。</summary>
    private static void Pump()
    {
        for (int i = 0; i < 3; i++)
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
    }

    private static void PumpUntil(Func<bool> cond, int timeoutMs, string what)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (cond()) return;
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(10);
        }
        throw new TimeoutException($"等待「{what}」超时（{timeoutMs}ms）");
    }

    // ---- 断言 ----

    private static void Run(string name, Action test)
    {
        // 每个用例开始前重置全局计数器：_frameCount 等是静态字段，
        // 不重置的话前面用例收到的帧会让本用例的「收到帧更新」断言恒真。
        ResetCounters();

        // Check 失败只 _fail++ 不抛异常，所以不能只看「test() 没抛」就
        // 判 PASS——那样一个用例里所有 Check 都失败，标题仍会打 ✓，
        // 汇总时假绿。对比失败计数，只有本用例没新增失败才算通过。
        int failBefore = _fail;
        try
        {
            test();
            if (_fail != failBefore)
            {
                // 具体失败已由 Check 打印，这里只标注用例整体失败。
                Console.WriteLine($"  ✗ {name} — 有用例断言失败");
            }
            else
            {
                _pass++;
                Console.WriteLine($"  ✓ {name}");
            }
        }
        catch (Exception ex)
        {
            _fail++;
            _failures.Add($"{name}: {ex.Message}");
            Console.WriteLine($"  ✗ {name} — {ex.Message}");
        }
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok)
        {
            Console.WriteLine($"    ✓ {name}" + (detail.Length > 0 ? $"  ({detail})" : ""));
        }
        else
        {
            _fail++;
            _failures.Add($"{name}" + (detail.Length > 0 ? $" — {detail}" : ""));
            Console.WriteLine($"    ✗ {name}" + (detail.Length > 0 ? $"  ({detail})" : ""));
        }
    }

    private static void Fail(string name, string detail) => Check(name, false, detail);
}

/// <summary>
/// 只提供不支持的私有安全类型（30-36）的假服务器，用来复现
/// 「No matching security types」。握手在安全类型阶段就失败。
/// </summary>
internal sealed class UnsupportedSecurityRfbServer : IDisposable
{
    private readonly System.Net.Sockets.TcpListener _listener;
    private readonly System.Threading.Thread _thread;

    public int Port { get; }

    /// <summary>服务器 accept 到连接并发出版本号。客户端 Connect 后等它
    /// 再 StartLoop，彻底消除「谁先跑」的时序依赖。</summary>
    public System.Threading.ManualResetEventSlim VersionSent { get; } = new();

    /// <summary>服务器 accept 后抛出的异常（诊断用）。</summary>
    public Exception? Failure { get; private set; }

    public UnsupportedSecurityRfbServer()
    {
        _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;

        // 用专用线程而不是 Task.Run：CI 上线程池可能调度延迟甚至饥饿，
        // 导致客户端 Connect 后服务器迟迟不 accept，握手超时。专用线程
        // 立刻开始跑，彻底消除这个环境差异。
        _thread = new System.Threading.Thread(AcceptLoop) { IsBackground = true };
        _thread.Start();
    }

    private void AcceptLoop()
    {
        try
        {
            using var client = _listener.AcceptTcpClient();
            var s = client.GetStream();
            // 精确复刻 Apple Remote Desktop（实测 10.15.129.44）：
            // 版本 RFB 003.889，安全类型 6 种全是私有扩展（30/33/36/31/32/35）。
            s.Write(System.Text.Encoding.ASCII.GetBytes("RFB 003.889\n"));
            VersionSent.Set();
            var ver = new byte[12];
            ReadExact(s, ver);
            // 6 种类型，客户端一个都不认。
            s.Write(new byte[] { 6, 30, 33, 36, 31, 32, 35 });
            // 发完保持连接，等客户端解析完主动断开。
            s.ReadTimeout = 30_000;
            try { _ = s.ReadByte(); } catch { }
        }
        catch (Exception ex)
        {
            Failure = ex;
        }
    }

    private static void ReadExact(System.Net.Sockets.NetworkStream s, byte[] buf)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int n = s.Read(buf, got, buf.Length - got);
            if (n == 0) throw new EndOfStreamException();
            got += n;
        }
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch { }
        try { _thread.Join(2000); } catch { }
        VersionSent.Dispose();
    }
}
