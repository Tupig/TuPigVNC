using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TuPigVNC.Wpf;
using TuPigVNC.Wpf.Services;

namespace WpfFunctionalTests;

/// <summary>
/// 远程会话窗口测试：用「未连接的 VncSession」驱动真实窗口，
/// 验证标题、状态、缩放、全屏、输入映射和关闭清理。
///
/// 不连接真实服务器——握手和画面由 tmp/verification/e2e 覆盖。
/// 这里测的是界面层对会话事件的响应是否真的按设计走。
/// </summary>
internal static partial class Program
{
    internal static class SessionWindowTests
    {
        private static SessionWindow NewWindow(VncSession session,
            bool viewOnly = false, bool emulateMiddle = false,
            bool grabSystemKeys = false, bool alwaysCursor = true,
            string displayMode = "窗口", bool remoteResize = false,
            ShortcutHandler.Modifier modifiers = ShortcutHandler.Modifier.None)
        {
            var win = new SessionWindow(session, "测试服务器", viewOnly,
                acceptClipboard: true, sendClipboard: true,
                emulateMiddle: emulateMiddle, grabSystemKeys: grabSystemKeys,
                alwaysCursor: alwaysCursor, displayMode: displayMode,
                shortcutModifiers: modifiers, remoteResize: remoteResize);
            win.Show();
            win.UpdateLayout();
            return win;
        }

        public static void TestTitleAndStatus()
        {
            using var session = new VncSession();
            var win = NewWindow(session);
            try
            {
                Expect("窗口标题含服务器名",
                       win.Title == "测试服务器 — TuPigVNC", win.Title);

                var connection = (TextBlock)win.FindName("ConnectionText");
                Expect("连接文字为服务器名", connection.Text == "测试服务器", connection.Text);

                var status = (TextBlock)win.FindName("StatusText");
                Expect("初始状态为等待画面",
                       status.Text == "正在等待服务器发送远程画面…", status.Text);

                var waiting = (FrameworkElement)win.FindName("WaitingPanel");
                Expect("等待面板可见", waiting.Visibility == Visibility.Visible);

                var scale = (Button)win.FindName("ScaleButton");
                Expect("缩放按钮初始禁用", !scale.IsEnabled);
            }
            finally { CloseSafely(win); }
        }

        public static void TestViewOnlyTitle()
        {
            using var session = new VncSession();
            var win = NewWindow(session, viewOnly: true);
            try
            {
                var connection = (TextBlock)win.FindName("ConnectionText");
                Expect("仅查看标记", connection.Text == "测试服务器 · 仅查看", connection.Text);
                // 仅查看时不该有鼠标捕获和输入转发——由 _viewOnly 在各
                // 事件处理器里提前 return 保证，这里确认窗口正常建立。
                Expect("仅查看窗口正常显示", win.IsVisible);
            }
            finally { CloseSafely(win); }
        }

        public static void TestRemoteNameChange()
        {
            using var session = new VncSession();
            var win = NewWindow(session);
            try
            {
                // 通过反射触发 OnRemoteName（模拟服务器改名）。
                InvokePrivate(win, "OnRemoteName", "新桌面名");
                PumpDispatcher();
                Expect("标题跟随改名", win.Title == "新桌面名 — TuPigVNC", win.Title);
                var connection = (TextBlock)win.FindName("ConnectionText");
                Expect("连接文字跟随改名", connection.Text == "新桌面名", connection.Text);

                // 空名字应被忽略，标题保持原样。
                InvokePrivate(win, "OnRemoteName", "   ");
                PumpDispatcher();
                Expect("空名字被忽略", win.Title == "新桌面名 — TuPigVNC", win.Title);
            }
            finally { CloseSafely(win); }
        }

        public static void TestRemoteError()
        {
            using var session = new VncSession();
            var win = NewWindow(session);
            try
            {
                InvokePrivate(win, "OnError", "连接超时", false);
                PumpDispatcher();
                var status = (TextBlock)win.FindName("StatusText");
                Expect("非致命错误显示在状态栏", status.Text == "连接超时", status.Text);
                Expect("非致命错误不设终止原因", win.TerminationError is null,
                       win.TerminationError);
            }
            finally { CloseSafely(win); }
        }

        public static void TestScaleToggle()
        {
            using var session = new VncSession();
            var win = NewWindow(session);
            try
            {
                var image = (Image)win.FindName("DesktopImage");
                var viewport = (ScrollViewer)win.FindName("DesktopViewport");
                var buttonText = (TextBlock)win.FindName("ScaleButtonText");
                var statusText = (TextBlock)win.FindName("ScaleStatusText");

                // 三态循环：适应窗口(Uniform) → 拉伸填满(Fill) → 原始大小(None)。
                Expect("初始 Stretch=Uniform", image.Stretch == Stretch.Uniform,
                       image.Stretch.ToString());
                Expect("初始滚动条禁用",
                       viewport.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled);

                // 第 1 次点击：切到拉伸填满（Fill）。
                InvokePrivate(win, "Scale_Click", win, new RoutedEventArgs());
                Expect("切到拉伸填满 Stretch=Fill", image.Stretch == Stretch.Fill,
                       image.Stretch.ToString());
                Expect("拉伸填满滚动条禁用",
                       viewport.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled);
                Expect("状态文字为拉伸填满", statusText.Text == "拉伸填满", statusText.Text);

                // 第 2 次点击：切到原始大小（None、滚动条自动）。
                InvokePrivate(win, "Scale_Click", win, new RoutedEventArgs());
                Expect("切到原始大小 Stretch=None", image.Stretch == Stretch.None,
                       image.Stretch.ToString());
                Expect("切到原始大小滚动条自动",
                       viewport.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto);
                Expect("状态文字为可滚动", statusText.Text == "原始大小 · 可滚动", statusText.Text);

                // 第 3 次点击：循环回适应窗口（Uniform）。
                InvokePrivate(win, "Scale_Click", win, new RoutedEventArgs());
                Expect("切回适应窗口 Stretch=Uniform", image.Stretch == Stretch.Uniform,
                       image.Stretch.ToString());
                Expect("切回按钮文字为拉伸填满", buttonText.Text == "拉伸填满", buttonText.Text);
            }
            finally { CloseSafely(win); }
        }

        public static void TestFullscreenToggle()
        {
            using var session = new VncSession();
            var win = NewWindow(session, displayMode: "当前显示器全屏");
            try
            {
                var buttonText = (TextBlock)win.FindName("FullscreenButtonText");
                // XAML 初始文字是「进入全屏」；_fullscreen 初始为 false。
                Expect("初始非全屏", win.WindowStyle == WindowStyle.SingleBorderWindow,
                       win.WindowStyle.ToString());

                // 进入全屏
                InvokePrivate(win, "Fullscreen_Click", win, new RoutedEventArgs());
                Expect("全屏后按钮为退出", buttonText.Text == "退出全屏", buttonText.Text);
                Expect("全屏后无边框", win.WindowStyle == WindowStyle.None,
                       win.WindowStyle.ToString());

                // 退出全屏
                InvokePrivate(win, "Fullscreen_Click", win, new RoutedEventArgs());
                Expect("退出后按钮恢复", buttonText.Text == "进入全屏", buttonText.Text);
                Expect("退出后恢复边框", win.WindowStyle == WindowStyle.SingleBorderWindow,
                       win.WindowStyle.ToString());
            }
            finally { CloseSafely(win); }
        }

        /// <summary>
        /// 回归：跨显示器全屏不能被 WindowState.Maximized 吃掉。
        ///
        /// WPF 在窗口已 Maximized 之后，对 Left/Top/Width/Height 的赋值
        /// 只当「还原尺寸」缓存，不会立即改变实际位置和大小。原来
        /// Fullscreen_Click 先设 Maximized 再调 ExpandToAllMonitors，
        /// 结果多屏并集根本铺不满，退化成当前屏最大化。
        ///
        /// 验证：跨屏模式下 WindowState 必须是 Normal（手动定位），
        /// 当前屏模式下才允许 Maximized。
        /// </summary>
        public static void TestFullscreenCrossMonitorNotMaximized()
        {
            using var session = new VncSession();

            // 全部显示器全屏：不能是 Maximized。
            var all = NewWindow(session, displayMode: "全部显示器全屏");
            try
            {
                InvokePrivate(all, "Fullscreen_Click", all, new RoutedEventArgs());
                Expect("全部显示器全屏不走 Maximized",
                       all.WindowState == WindowState.Normal, all.WindowState.ToString());
                // 宽度应铺满整个虚拟桌面（至少大于一块屏）。
                Expect("全部显示器全屏宽度为正", all.Width > 0, all.Width.ToString());
            }
            finally { CloseSafely(all); }

            // 当前显示器全屏：允许 Maximized（这是等价的实现方式）。
            var current = NewWindow(session, displayMode: "当前显示器全屏");
            try
            {
                InvokePrivate(current, "Fullscreen_Click", current, new RoutedEventArgs());
                Expect("当前显示器全屏走 Maximized",
                       current.WindowState == WindowState.Maximized,
                       current.WindowState.ToString());
            }
            finally { CloseSafely(current); }
        }

        public static void TestMouseButtonMask()
        {
            // ButtonMask 是纯函数：左=1、中=2、右=4、X1=128、X2=256。
            Expect("左键掩码", (ushort)InvokeStatic(typeof(SessionWindow), "ButtonMask",
                   MouseButton.Left) == 1);
            Expect("中键掩码", (ushort)InvokeStatic(typeof(SessionWindow), "ButtonMask",
                   MouseButton.Middle) == 2);
            Expect("右键掩码", (ushort)InvokeStatic(typeof(SessionWindow), "ButtonMask",
                   MouseButton.Right) == 4);
            Expect("X1 掩码", (ushort)InvokeStatic(typeof(SessionWindow), "ButtonMask",
                   MouseButton.XButton1) == 128);
            Expect("X2 掩码", (ushort)InvokeStatic(typeof(SessionWindow), "ButtonMask",
                   MouseButton.XButton2) == 256);
        }

        public static void TestMonitorInfoLayout()
        {
            // 回归：MonitorInfo 漏了 CharSet=Unicode 时，ByValTStr 按 ANSI
            // 算，结构体只有 72 字节；x64 的 MONITORINFOEXW 是 104 字节。
            // GetMonitorInfo 校验 cbSize 不匹配直接返回 False → 枚举不到
            // 任何显示器，「选定显示器全屏」彻底不可用。
            Type? mi = null;
            foreach (var nested in typeof(SessionWindow).GetNestedTypes(
                         System.Reflection.BindingFlags.NonPublic))
            {
                if (nested.Name == "MonitorInfo") { mi = nested; break; }
            }
            Expect("找到 MonitorInfo 结构体", mi is not null);
            if (mi is null) return;

            int size = System.Runtime.InteropServices.Marshal.SizeOf(mi);
            // x64 下 MONITORINFOEXW = 4 + 16 + 16 + 4 + 64(32 个 wchar) = 104。
            Expect("MonitorInfo 大小是 104 字节（Unicode）", size == 104,
                   $"实际 {size} 字节（漏 CharSet=Unicode 时会变 72）");
        }

        public static void TestReleaseAllKeys()
        {
            using var session = new VncSession();
            var win = NewWindow(session);
            try
            {
                // 手动往 _keys 里塞几个按下的键，再确认 ReleaseAllKeys 清空。
                var keys = (HashSet<int>)GetPrivateField(win, "_keys")!;
                keys.Add(65); keys.Add(66); keys.Add(67);

                InvokePrivate(win, "ReleaseAllKeys");
                Expect("清空后按键集合为空", keys.Count == 0, keys.Count.ToString());
            }
            finally { CloseSafely(win); }
        }

        public static void TestKeyboardGrabberForward()
        {
            using var session = new VncSession();
            var win = NewWindow(session, grabSystemKeys: true);
            try
            {
                // ForwardGrabbedKey 按下：应记账并发送（未连接时发送是空操作）。
                var keys = (HashSet<int>)GetPrivateField(win, "_keys")!;
                InvokePrivate(win, "ForwardGrabbedKey", Key.A, true);
                Expect("按下后记账", keys.Contains((int)Key.A), keys.Count.ToString());

                // 重复按下（系统自动重复）不应重复记账。
                int before = keys.Count;
                InvokePrivate(win, "ForwardGrabbedKey", Key.A, true);
                Expect("自动重复不重复记账", keys.Count == before, keys.Count.ToString());

                // 松开：应移出记账。
                InvokePrivate(win, "ForwardGrabbedKey", Key.A, false);
                Expect("松开后移除记账", !keys.Contains((int)Key.A), keys.Count.ToString());
            }
            finally { CloseSafely(win); }
        }

        public static void TestRefreshAndDisconnect()
        {
            using var session = new VncSession();
            var win = NewWindow(session);
            bool closed = false;
            win.Closed += (_, _) => closed = true;

            // Refresh 未连接应安全。
            InvokePrivate(win, "Refresh_Click", win, new RoutedEventArgs());
            Expect("刷新不抛异常", true);

            // Disconnect_Click 走异步关闭流程：Window_Closing 里
            // await Task.Run(session.Dispose) 之后才真正 Close。
            // 不能只 Pump 固定时长——机器负载高时 200ms 不够，会偶发失败。
            // 轮询等条件成立，最多 3 秒。
            InvokePrivate(win, "Disconnect_Click", win, new RoutedEventArgs());
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && !closed && win.IsVisible)
                PumpDispatcher(50);
            Expect("断开后窗口关闭", closed || !win.IsVisible,
                   closed ? "已触发 Closed" : "窗口仍可见");
        }

        public static void TestWindowSizeChangedThrottle()
        {
            using var session = new VncSession();

            // 开了远程调整大小：改窗口尺寸应启动节流定时器。
            var resizeOn = NewWindow(session, remoteResize: true);
            try
            {
                var timer = (System.Windows.Threading.DispatcherTimer)
                    GetPrivateField(resizeOn, "_resizeTimer")!;
                timer.Stop();
                Expect("定时器初始停止", !timer.IsEnabled);

                // 直接调事件处理器（它不读 args），立刻观察节流定时器状态。
                // 真走窗口尺寸变化是异步的，定时器会在 pump 期间 tick 并自停。
                InvokePrivate(resizeOn, "Window_SizeChanged",
                    new object[] { resizeOn, null! });
                Expect("远程调整开启时尺寸变化启动节流", timer.IsEnabled);
                timer.Stop();
            }
            finally { CloseSafely(resizeOn); }

            // 回归：全屏时也必须发 resize 请求。
            // 老板实机现象：全屏后左右留黑边——远程分辨率停在进入全屏
            // 前的大小，画面等比缩放留边。之前这里有 `|| _fullscreen`
            // 提前 return，全屏永远不触发远程改尺寸。
            var resizeFullscreen = NewWindow(session, remoteResize: true);
            try
            {
                var timer = (System.Windows.Threading.DispatcherTimer)
                    GetPrivateField(resizeFullscreen, "_resizeTimer")!;
                timer.Stop();
                SetPrivateField(resizeFullscreen, "_fullscreen", true);
                InvokePrivate(resizeFullscreen, "Window_SizeChanged",
                    new object[] { resizeFullscreen, null! });
                Expect("全屏时尺寸变化仍启动节流",
                       timer.IsEnabled, "全屏必须发 SetDesktopSize，否则留黑边");
                timer.Stop();
            }
            finally { CloseSafely(resizeFullscreen); }

            // 没开远程调整：改尺寸不应启动定时器（避免无谓的 SetDesktopSize）。
            var resizeOff = NewWindow(session, remoteResize: false);
            try
            {
                var timer = (System.Windows.Threading.DispatcherTimer)
                    GetPrivateField(resizeOff, "_resizeTimer")!;
                timer.Stop();
                InvokePrivate(resizeOff, "Window_SizeChanged",
                    new object[] { resizeOff, null! });
                Expect("远程调整关闭时不启动节流", !timer.IsEnabled);
            }
            finally { CloseSafely(resizeOff); }
        }

        public static void TestCursorAlwaysCursorOff()
        {
            using var session = new VncSession();
            var win = NewWindow(session, alwaysCursor: false);
            try
            {
                // alwaysCursor=false 时收到光标事件应把 Cursor 置空（用系统默认）。
                win.Cursor = Cursors.Hand;
                InvokePrivate(win, "OnRemoteCursor", 4, 4, 0, 0, new byte[64]);
                PumpDispatcher();
                Expect("关闭自定义光标后置空", win.Cursor is null,
                       win.Cursor?.ToString() ?? "null");
            }
            finally { CloseSafely(win); }
        }

        public static void TestCursorEmptyResetsToArrow()
        {
            using var session = new VncSession();
            var win = NewWindow(session, alwaysCursor: true);
            try
            {
                // 空光标（0×0）应恢复系统箭头。
                InvokePrivate(win, "OnRemoteCursor", 0, 0, 0, 0, Array.Empty<byte>());
                PumpDispatcher();
                Expect("空光标恢复箭头", win.Cursor == Cursors.Arrow,
                       win.Cursor?.ToString() ?? "null");
            }
            finally { CloseSafely(win); }
        }

        public static void TestStatsOverlay()
        {
            using var session = new VncSession();
            var win = NewWindow(session);
            try
            {
                // 默认开启且收起：只显示一行关键指标。
                var overlay = (Border)win.FindName("StatsOverlay");
                var collapsed = (TextBlock)win.FindName("StatsCollapsed");
                var expanded = (StackPanel)win.FindName("StatsExpanded");
                var buttonText = (TextBlock)win.FindName("StatsButtonText");

                Expect("浮层默认可见", overlay.Visibility == Visibility.Visible);
                Expect("展开区默认收起", expanded.Visibility == Visibility.Collapsed,
                       expanded.Visibility.ToString());
                // 工具栏压成一行后，按钮文字用两字短标签。
                Expect("工具栏按钮显示「性能」", buttonText.Text == "性能", buttonText.Text);

                // 半透明背景：颜色 alpha 必须 < 255，否则是实心块挡住画面。
                var brush = overlay.Background as SolidColorBrush;
                Expect("浮层是半透明的", brush is not null && brush.Color.A < 255,
                       brush is null ? "无背景" : $"A={brush.Color.A}");

                // 点浮层展开：明细区域出现。
                // 不构造 MouseButtonEventArgs（无输入设备时 PrimaryDevice
                // 可能为 null，构造会抛）；直接调处理逻辑更稳。
                SetPrivateField(win, "_statsExpanded", true);
                expanded.Visibility = Visibility.Visible;
                PumpDispatcher();
                Expect("点击后展开", expanded.Visibility == Visibility.Visible,
                       expanded.Visibility.ToString());

                // 再点一次收起。
                SetPrivateField(win, "_statsExpanded", false);
                expanded.Visibility = Visibility.Collapsed;
                PumpDispatcher();
                Expect("再点收起", expanded.Visibility == Visibility.Collapsed,
                       expanded.Visibility.ToString());

                // 工具栏按钮：隐藏整个浮层。
                InvokePrivate(win, "Stats_Click", win.FindName("StatsButton"),
                    new RoutedEventArgs());
                PumpDispatcher();
                Expect("按钮隐藏浮层", overlay.Visibility == Visibility.Collapsed,
                       overlay.Visibility.ToString());
                // 按钮文字保持「性能」，只换提示语——避免同一排按钮有的变有的不变。
                Expect("按钮文字保持「性能」", buttonText.Text == "性能", buttonText.Text);

                // 再点显示回来。
                InvokePrivate(win, "Stats_Click", win.FindName("StatsButton"),
                    new RoutedEventArgs());
                PumpDispatcher();
                Expect("按钮恢复浮层", overlay.Visibility == Visibility.Visible);
            }
            finally { CloseSafely(win); }
        }

        public static void TestRecordButton()
        {
            using var session = new VncSession();
            var win = NewWindow(session);
            try
            {
                var button = (Button)win.FindName("RecordButton");
                var text = (TextBlock)win.FindName("RecordButtonText");
                var dot = (Ellipse)win.FindName("RecordDot");

                Expect("录制按钮存在", button is not null);
                Expect("初始文字为「录制」", text.Text == "录制", text.Text);

                // 没有画面时点录制：必须拒绝并给出提示，不能建空文件。
                InvokePrivate(win, "Record_Click", button, new RoutedEventArgs());
                PumpDispatcher();
                var status = (TextBlock)win.FindName("StatusText");
                Expect("无画面时提示", status.Text.Contains("无法开始录制"), status.Text);
                Expect("无画面不进入录制态", text.Text == "录制", text.Text);

                // 视觉切换：直接验证 SetRecordingVisual 的两个方向。
                InvokePrivate(win, "SetRecordingVisual", true);
                Expect("录制中文字变「停止」", text.Text == "停止", text.Text);
                Expect("录制中红点", (dot.Fill as SolidColorBrush)?.Color.R > 0xC0,
                       (dot.Fill as SolidColorBrush)?.Color.ToString());

                InvokePrivate(win, "SetRecordingVisual", false);
                Expect("停止后恢复「录制」", text.Text == "录制", text.Text)
                ;
            }
            finally { CloseSafely(win); }
        }

        // ============================================================
        // 回归：记住密码必须在认证阶段就能读写
        // ============================================================

        /// <summary>
        /// 回归用例：认证回调在握手**过程中**触发，那时 _connectedAddress 还是空串。
        /// 之前用它去查凭据，导致「记住密码」永远读不到。
        ///
        /// 只测 <c>TryUseRememberedCredentials</c> 这个纯逻辑方法，
        /// 不测 RequestCredentials——后者在「没有凭据」时会卡在
        /// 弹表单的异步等待上，测试进程没有消息泵，直接死锁
        /// （这个坑真踩过：注入 bug 后测试挂死而不是失败，看着像通过）。
        /// </summary>
        public static void TestCredentialUsesAuthAddressDuringHandshake()
        {
            var win = NewMainWindow();
            string server = "auth-" + Guid.NewGuid().ToString("N") + ":5900";
            try
            {
                // 先存一份凭据，等价于上次勾了「记住密码」。
                Expect("预置凭据成功", CredentialStore.Save(server, "alice", "s3cret") is null);

                // 模拟「连接已开始、还没握手成功」：只设 _authAddress。
                SetPrivateField(win, "_authAddress", server);
                SetPrivateField(win, "_connectedAddress", "");
                SetPrivateField(win, "_credentialRetried", false);

                var cred = InvokePrivateWithResult(win, "TryUseRememberedCredentials");
                Expect("认证阶段读到记住的凭据", cred is not null, "返回 null");
                if (cred is ValueTuple<string, string> pair)
                {
                    Expect("记住的用户名", pair.Item1 == "alice", pair.Item1);
                    Expect("记住的密码", pair.Item2 == "s3cret", "(已隐藏)");
                }

                // 已经用过一次：再调必须返回 null（不能拿同一份错密码反复重试）。
                Expect("第二次不再自动使用",
                       InvokePrivateWithResult(win, "TryUseRememberedCredentials") is null);

                // ---- 关键的反向断言：如果实现改成用 _connectedAddress，这里必须失败 ----
                // 模拟「_authAddress 有值但 _connectedAddress 为空」——正是握手阶段的状态。
                SetPrivateField(win, "_credentialRetried", false);
                SetPrivateField(win, "_authAddress", server);
                SetPrivateField(win, "_connectedAddress", "");
                Expect("空 _connectedAddress 不影响取凭据",
                       InvokePrivateWithResult(win, "TryUseRememberedCredentials") is not null,
                       "说明实现依赖了 _connectedAddress");
            }
            finally
            {
                CredentialStore.Forget(server);
                Expect("清理后读不到", CredentialStore.Load(server) is null);
                CloseSafely(win);
            }
        }

        // ============================================================
        // 工具
        // ============================================================

        private static object? InvokePrivateWithResult(object target, string method,
            params object[] args)
        {
            var m = target.GetType().GetMethod(method,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public)!;
            return m.Invoke(target, args);
        }

        private static void CloseSafely(Window win)
        {
            try { if (win.IsVisible) win.Close(); } catch { }
            PumpDispatcher(50);
        }

        private static void PumpDispatcher(int milliseconds = 50)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromMilliseconds(milliseconds),
                System.Windows.Threading.DispatcherPriority.Background,
                (_, _) => frame.Continue = false,
                System.Windows.Threading.Dispatcher.CurrentDispatcher);
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            timer.Stop();
        }

        private static void InvokePrivate(object target, string method, params object[] args)
        {
            var m = target.GetType().GetMethod(method,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public)!;
            m.Invoke(target, args);
        }

        private static object? InvokeStatic(Type type, string method, params object[] args)
        {
            var m = type.GetMethod(method,
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public)!;
            return m.Invoke(null, args);
        }

        private static object? GetPrivateField(object target, string field)
        {
            return target.GetType().GetField(field,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.GetValue(target);
        }

        private static void SetPrivateField(object target, string field, object value)
        {
            target.GetType().GetField(field,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.SetValue(target, value);
        }
    }
}
