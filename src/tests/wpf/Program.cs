using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TuPigVNC.Wpf;
using TuPigVNC.Wpf.Services;

namespace WpfFunctionalTests;

/// <summary>
/// WPF 功能行为测试：每个可见功能至少一条断言。
/// 验证控件状态、实际布局、主题文字颜色和服务行为；
/// 截图与视觉验收仍需另做。
///
/// 用法：dotnet run -c Release --project src/tests/wpf
/// 退出码 0 = 全过，非 0 = 有用例失败。
/// </summary>
internal static partial class Program
{
    private static int _pass, _fail;
    private static readonly List<string> _failures = new();
    private static readonly StringBuilder _log = new();

    [STAThread]
    private static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TuPigVNC;component/Themes/Material3.xaml")
        });

        try
        {
            if (args.Contains("--update-only"))
            {
                Run("更新下载进度显示", TestUpdateDownloadProgress);
                Run("更新下载按钮资格", TestUpdateDownloadEligibility);
            }
            else
            {
                Run("左栏图标与文字对齐", TestNavigationAlignment);
                Run("深色下拉框选中值颜色", TestComboSelectionForeground);
                Run("窗口自适应高度", TestAdaptiveHeight);
                Run("窗口最小宽度装得下全部内容", TestMinimumWindowWidth);
                Run("记录列表按高度分页", TestHistoryPaging);
                Run("更新说明按可用高度分页", TestReleasePaging);
                Run("回归：短更新说明只占一页（不切 2/2 撑空白）", TestShortReleaseFitsOnePage);
                Run("取消更新会真正停止原生下载", TestUpdateCancelInterop);
                if (args.Contains("--shots")) Run("窗口截图（人工核对）", CapturePageShots);
                if (args.Contains("--width-probe")) Run("最小宽度探测", ProbeMinWidth);
                Run("更新下载进度显示", TestUpdateDownloadProgress);
                if (!args.Contains("--theme-only"))
                    RunFunctionalSuite();
            }
        }
        catch (Exception ex)
        {
            Fail("测试进程异常", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            app.Shutdown();
        }

        Console.WriteLine();
        if (_log.Length > 0) Console.WriteLine(_log.ToString());
        Console.WriteLine($"=== {_pass} 通过 / {_fail} 失败 ===");
        foreach (var f in _failures) Console.WriteLine("  ✗ " + f);
        return _fail == 0 ? 0 : 1;
    }

    private static void RunFunctionalSuite()
    {
            Run("命令行参数解析", TestCommandLine);
            Run("历史记录增删与去重", TestHistory);
            Run("主窗口导航切页", TestNavigation);
            Run("地址栏占位符联动", TestAddressBar);
            Run("设置页六个分类", TestSettingsTabs);
            Run("关于页版本与更新入口", TestAboutPage);
            Run("进关于页自动查更新", TestAboutAutoChecksUpdate);
            Run("更新说明格式化", TestReleaseVersionFormatting);
            Run("设置值纯函数（URL/显示器/等级）", TestSettingsPureHelpers);
            Run("更新下载按钮资格", TestUpdateDownloadEligibility);
            Run("记录操作面板", TestRecordPanels);
            Run("认证面板两列布局", TestAuthPanelLayout);
            Run("信任指纹面板", TestTrustPanel);

            // ---- 纯逻辑服务：边界和异常分支 ----
            Run("重连退避策略", ServiceTests.TestReconnectPolicy);
            Run("SHA-256 指纹格式", ServiceTests.TestTrustFingerprint);
            Run("安全类型组合", ServiceTests.TestSecuritySettings);
            Run("编码设置翻译", ServiceTests.TestEncodingSettings);
            Run("指针事件限速", ServiceTests.TestPointerThrottle);
            Run("远程按键映射", ServiceTests.TestRemoteKeyMapper);
            Run("配置读写往返", ServiceTests.TestVncConfiguration);
            Run("配置文件健壮性", ServiceTests.TestVncConfigurationRobustness);
            Run("快捷键解析", ServiceTests.TestShortcutHandler);
            Run("中键模拟", ServiceTests.TestMiddleButtonEmulator);
            Run("历史记录并发与上限", ServiceTests.TestHistoryStoreEdgeCases);
            Run("凭据存储", ServiceTests.TestCredentialStore);
            Run("凭据安全（密文/ACL）", ServiceTests.TestCredentialSecurity);
            Run("本机共享服务", ServiceTests.TestSharingService);
            Run("共享密码混淆", ServiceTests.TestSharingPasswordObfuscation);
            Run("共享本机地址", ServiceTests.TestSharingLocalAddresses);
            Run("远程部署探测", ServiceTests.TestRemoteDeployProbe);
            Run("远程部署主机名校验", ServiceTests.TestRemoteDeployHostValidation);
            Run("远程部署建议", ServiceTests.TestRemoteDeployAdvise);
            Run("绿色版导出", ServiceTests.TestSharingExportPortable);
            Run("会话录制回放", ServiceTests.TestSessionRecorderRoundTrip);
            Run("会话录制拒绝像素不足的帧", ServiceTests.TestSessionRecorderRejectsShortPixels);
            Run("运行日志写入可靠", ServiceTests.TestRunLogWritesAndSurvives);
            Run("发行版信息的 UTF-8 解码", ServiceTests.TestReleaseInfoUtf8Decoding);
            Run("录制文件健壮性", ServiceTests.TestSessionPlayerRejectsCorruptFiles);
            Run("回放拖动不改变播放状态", ServiceTests.TestSessionPlayerSeekPreservesPlayState);
            Run("远程管理通道", ServiceTests.TestRemoteDeployChannels);
            Run("远程部署步骤", ServiceTests.TestRemoteDeploySteps);

            // ---- 原生互操作层：真实加载 TuPigVNC.Core.dll ----
            Run("VncInterop 导出符号", InteropTests.TestVncInteropExports);
            Run("VncSession 句柄生命周期", InteropTests.TestVncSessionLifecycle);
            Run("VncSession 配置调用", InteropTests.TestVncSessionConfiguration);
            Run("VncSession 释放后空操作", InteropTests.TestVncSessionMethodsAfterDispose);
            Run("脏矩形拷贝边界", InteropTests.TestCopyFrameRectBoundaries);
            Run("不支持 SetDesktopSize 时不断连", InteropTests.TestResizeIgnoredWhenUnsupported);
            Run("RTT fence 用请求位", InteropTests.TestRttFenceFlags);
            Run("measureRtt 走事件循环队列", InteropTests.TestMeasureRttQueuesFence);
            Run("远程光标 CUR 格式", InteropTests.TestRemoteCursorImage);
            Run("远程光标边界", InteropTests.TestRemoteCursorImageBoundaries);
            Run("发行版信息与版本比较", InteropTests.TestReleaseInfo);
            Run("语义化版本比较", InteropTests.TestCompareVersions);
            Run("无校验文件拒绝安装", InteropTests.TestDownloadWithoutChecksumRejected);
            Run("认证对话框", InteropTests.TestAuthDialog);

            // ---- 远程会话窗口 ----
            Run("会话窗口标题与状态", SessionWindowTests.TestTitleAndStatus);
            Run("会话窗口仅查看", SessionWindowTests.TestViewOnlyTitle);
            Run("会话窗口改名", SessionWindowTests.TestRemoteNameChange);
            Run("会话窗口错误显示", SessionWindowTests.TestRemoteError);
            Run("会话窗口缩放切换", SessionWindowTests.TestScaleToggle);
            Run("会话窗口全屏切换", SessionWindowTests.TestFullscreenToggle);
            Run("跨屏全屏不被 Maximized 吃掉", SessionWindowTests.TestFullscreenCrossMonitorNotMaximized);
            Run("鼠标按钮掩码", SessionWindowTests.TestMouseButtonMask);
            Run("MonitorInfo 结构体布局", SessionWindowTests.TestMonitorInfoLayout);
            Run("释放所有按键", SessionWindowTests.TestReleaseAllKeys);
            Run("键盘抓取转发", SessionWindowTests.TestKeyboardGrabberForward);
            Run("刷新与断开", SessionWindowTests.TestRefreshAndDisconnect);
            Run("窗口尺寸节流", SessionWindowTests.TestWindowSizeChangedThrottle);
            Run("关闭自定义光标", SessionWindowTests.TestCursorAlwaysCursorOff);
            Run("空光标恢复箭头", SessionWindowTests.TestCursorEmptyResetsToArrow);
            Run("性能浮层展开收起", SessionWindowTests.TestStatsOverlay);
            Run("录制按钮", SessionWindowTests.TestRecordButton);
            Run("记住密码在认证阶段生效", SessionWindowTests.TestCredentialUsesAuthAddressDuringHandshake);

            // ---- 录像回放窗口 ----
            Run("回放窗口播放控制", ReplayWindowTests.TestReplayWindow);
            Run("回放拒绝损坏文件", ReplayWindowTests.TestReplayWindowRejectsBadFile);

            // ---- 补充服务：剪贴板桥、SSH 隧道、历史相对时间 ----
            Run("剪贴板桥仅查看", ServiceExtraTests.TestClipboardBridgeViewOnly);
            Run("剪贴板桥释放幂等", ServiceExtraTests.TestClipboardBridgeDispose);
            Run("剪贴板发送关闭", ServiceExtraTests.TestClipboardBridgeSendDisabled);
            Run("剪贴板防回环哈希闸门", ServiceExtraTests.TestClipboardLoopbackHashGate);
            Run("SSH 隧道本地地址", ServiceExtraTests.TestSshTunnelLocalAddress);
            Run("SSH 隧道启动失败", ServiceExtraTests.TestSshTunnelStartFailure);
            Run("SSH 隧道释放", ServiceExtraTests.TestSshTunnelDispose);
            Run("SSH 客户端查找", ServiceExtraTests.TestFindSshClient);
            Run("历史记录相对时间", ServiceExtraTests.TestHistoryEntryAgoText);

            // ---- 应用启动宿主工具 ----
            Run("崩溃日志写入", AppTests.TestWriteCrashLog);
            Run("程序名解析", AppTests.TestGetProgramName);
            Run("控制台输出兜底", AppTests.TestTryWriteConsole);
            Run("暗色标题栏零句柄", AppTests.TestApplyDarkTitleBarNullHandle);
            Run("应用目录布局解析", AppTests.TestAppPaths);
            Run("旧 bin\\User 历史迁移", AppTests.TestMigrateLegacyBinUser);
    }

    // ============================================================
    // 用例
    // ============================================================

    private static void TestCommandLine()
    {
        Expect("-h 触发帮助", CommandLineOptions.Parse(new[] { "-h" }).ShowHelp);
        Expect("--help 触发帮助", CommandLineOptions.Parse(new[] { "--help" }).ShowHelp);
        Expect("-v 触发版本", CommandLineOptions.Parse(new[] { "-v" }).ShowVersion);

        var unknown = CommandLineOptions.Parse(new[] { "--no-such-flag" });
        Expect("未知参数报错", unknown.Error is not null, unknown.Error);

        var badPort = CommandLineOptions.Parse(new[] { "host:99999" });
        Expect("端口越界被拒", badPort.Error is not null, badPort.Error);

        var ok = CommandLineOptions.Parse(new[] { "192.0.2.10:5901" });
        Expect("合法地址被接受", ok.Error is null, ok.Error);
        Expect("地址原样保留", ok.Server == "192.0.2.10:5901", ok.Server);

        var listen = CommandLineOptions.Parse(new[] { "-listen", "5501" });
        Expect("-listen 进入监听模式", listen.Listen);
        Expect("监听端口解析", listen.ListenPort == 5501, listen.ListenPort.ToString());

        var via = CommandLineOptions.Parse(new[] { "-via", "gateway.example" });
        Expect("-via 解析网关", via.Via == "gateway.example", via.Via);
        Expect("-via 缺参数报错",
               CommandLineOptions.Parse(new[] { "-via" }).Error is not null);

        // 回归：方括号 IPv6 字面量不能被当成「端口越界」。
        // 之前 TrySplitExplicitPort 的 LastIndexOf("::") 命中方括号内的
        // "::"，把 "1]" 当端口，报「端口 1] 越界」——标准 IPv6 写法连不上。
        foreach (string ipv6 in new[] { "[::1]", "[::1]:5900", "[2001:db8::1]:5900", "[fe80::1]" })
        {
            var r = CommandLineOptions.Parse(new[] { ipv6 });
            Expect($"IPv6 地址 {ipv6} 被接受", r.Error is null, r.Error ?? "");
            Expect($"IPv6 地址 {ipv6} 原样保留", r.Server == ipv6, r.Server ?? "null");
        }

        // 方括号 IPv6 带非法端口仍要报错，不能因为放行 IPv6 就放过坏端口。
        var badV6Port = CommandLineOptions.Parse(new[] { "[::1]:99999" });
        Expect("IPv6 非法端口被拒", badV6Port.Error is not null, badV6Port.Error);
    }

    private static void TestHistory()
    {
        using var temp = new TempDir();
        var store = new HistoryStore(temp.FilePath);

        store.Load();
        Expect("空文件载入不抛", true);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        store.AddOrTouch("192.0.2.1:5900");
        store.AddOrTouch("192.0.2.2:5900");
        store.Save();

        var reloaded = new HistoryStore(temp.FilePath);
        reloaded.Load();
        Expect("两条记录落盘", reloaded.Entries.Count == 2, $"{reloaded.Entries.Count}");

        // 同地址再次 touch：不新增条目，次数 +1
        int countBefore = reloaded.Entries.Count;
        int useBefore = reloaded.Entries.First(e => e.Host.Contains("192.0.2.1")).UseCount;
        reloaded.AddOrTouch("192.0.2.1:5900");
        Expect("同地址不重复添加", reloaded.Entries.Count == countBefore,
               $"{countBefore} -> {reloaded.Entries.Count}");
        Expect("连接次数累加",
               reloaded.Entries.First(e => e.Host.Contains("192.0.2.1")).UseCount > useBefore);

        // 删除
        var victim = reloaded.Entries.First();
        bool removed = reloaded.Remove(victim);
        Expect("删除成功", removed);
        Expect("删除后少一条", reloaded.Entries.Count == countBefore - 1);
    }

    private static void TestNavigation()
    {
        var win = NewMainWindow();
        try
        {
            foreach (var name in new[] { "NavRecent", "NavAll", "NavSettings", "NavAbout" })
                Expect($"导航项 {name} 存在", win.FindName(name) is RadioButton);

            var recent = (RadioButton)win.FindName("NavRecent");
            var about = (RadioButton)win.FindName("NavAbout");
            var records = (FrameworkElement)win.FindName("RecordsPage");
            var settings = (FrameworkElement)win.FindName("SettingsPage");
            var aboutPage = (FrameworkElement)win.FindName("AboutPage");

            recent.IsChecked = true;
            win.UpdateLayout();
            Expect("记录页可见", records.Visibility == Visibility.Visible);
            Expect("设置页收起", settings.Visibility == Visibility.Collapsed);

            about.IsChecked = true;
            win.UpdateLayout();
            Expect("关于页可见", aboutPage.Visibility == Visibility.Visible);
            Expect("记录页收起", records.Visibility == Visibility.Collapsed);
        }
        finally { win.Close(); }
    }

    private static void TestNavigationAlignment()
    {
        var win = NewMainWindow();
        try
        {
            var sidebar = (FrameworkElement)win.FindName("NavColumn");
            StackPanel Entry(string name) => (StackPanel)((ContentControl)win.FindName(name)).Content;
            double StartX(UIElement element) => element.TranslatePoint(new Point(), sidebar).X;
            var recent = Entry("NavRecent");
            double iconStart = StartX(recent.Children[0]);
            double textStart = StartX(recent.Children[1]);
            foreach (string name in new[] { "NavRecent", "NavAll", "NavShare", "NavSettings", "NavAbout", "LoadButton", "SaveButton" })
            {
                var entry = Entry(name);
                var icon = (FrameworkElement)entry.Children[0];
                var label = (TextBlock)entry.Children[1];
                double x = StartX(icon);
                double textX = StartX(label);
                Expect($"{name} 图标和文字起点一致",
                    Math.Abs(x - iconStart) < 0.1 && Math.Abs(textX - textStart) < 0.1,
                    $"图标 {x} / {iconStart}，文字 {textX} / {textStart}");
                Expect($"{name} 字号和图标尺寸统一", label.FontSize == 13 && icon.Width == 16 && icon.Height == 16);
            }
        }
        finally { win.Close(); }
    }

    private static void TestComboSelectionForeground()
    {
        var combo = new ComboBox
        {
            Style = (Style)Application.Current.FindResource("DarkComboBox"),
            ItemsSource = new[] { "Tight", "全彩" },
            SelectedIndex = 0,
        };
        var host = new Window { Content = combo, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            host.Show();
            host.UpdateLayout();
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)combo.Template.FindName("ToggleButton", combo);
            var selected = (ContentPresenter)toggle.Template.FindName("SelectedValue", toggle);
            foreach (string value in new[] { "Tight", "全彩" })
            {
                combo.SelectedItem = value;
                foreach ((bool enabled, string brushName) in new[] { (true, "TextBrush"), (false, "Text3Brush") })
                {
                    combo.IsEnabled = enabled;
                    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
                    host.UpdateLayout();
                    var text = VisualTreeHelper.GetChildrenCount(selected) > 0
                        ? VisualTreeHelper.GetChild(selected, 0) as TextBlock : null;
                    Expect($"已选值 {value} 使用 {brushName}",
                        text is not null && text.Text == value &&
                        text.Foreground is SolidColorBrush actual &&
                        combo.FindResource(brushName) is SolidColorBrush expected && actual.Color == expected.Color);
                }
            }
        }
        finally { host.Close(); }
    }

    private static void TestAddressBar()
    {
        var win = NewMainWindow();
        try
        {
            var input = (TextBox)win.FindName("ServerInput");
            var placeholder = (TextBlock)win.FindName("ServerPlaceholder");
            Expect("地址栏存在", input is not null);
            Expect("初始占位符可见", placeholder.Visibility == Visibility.Visible);

            input.Text = "192.0.2.5";
            win.UpdateLayout();
            Expect("有输入后占位符隐藏",
                   placeholder.Visibility == Visibility.Collapsed,
                   placeholder.Visibility.ToString());

            input.Text = "";
            win.UpdateLayout();
            Expect("清空后占位符恢复", placeholder.Visibility == Visibility.Visible);
        }
        finally { win.Close(); }
    }

    private static void TestSettingsTabs()
    {
        var win = NewMainWindow();
        try
        {
            var tabs = (Panel)win.FindName("SettingsTabs");
            var fields = (Panel)win.FindName("SettingFields");
            Expect("分类标签容器存在", tabs is not null);
            Expect("字段容器存在", fields is not null);
            if (tabs is null || fields is null) return;

            Expect("六个分类", tabs.Children.Count == 6, $"{tabs.Children.Count}");

            int empty = 0;
            foreach (RadioButton tab in tabs.Children)
            {
                tab.IsChecked = true;
                win.UpdateLayout();
                if (fields.Children.Count == 0) empty++;
            }
            Expect("每个分类都有字段", empty == 0, $"{empty} 个分类空白");
        }
        finally { win.Close(); }
    }

    private static void TestAboutPage()
    {
        var win = NewMainWindow();
        try
        {
            var version = (TextBlock)win.FindName("AboutVersionText");
            var current = (TextBlock)win.FindName("CurrentVersionText");
            Expect("版本文本非空", version?.Text?.Length > 0, version?.Text);
            Expect("当前版本文本非空", current?.Text?.Length > 0, current?.Text);
            Expect("版本号不是 1.0.0 占位", version is not null && !version.Text.Contains("1.0.0"),
                   version?.Text);
            Expect("检查更新按钮存在", win.FindName("CheckUpdate") is Button);

            // 更新页初始必须是「干净」的：没有假进度条、没有空壳说明、
            // 没有写死的「示例」字样。这些占位以前真的显示过，用户以为功能坏了。
            Expect("更新说明区初始收起",
                   ((FrameworkElement)win.FindName("ReleaseNotesPanel")).Visibility
                       == Visibility.Collapsed);
            Expect("下载区初始收起",
                   ((FrameworkElement)win.FindName("DownloadArea")).Visibility
                       == Visibility.Collapsed);
            Expect("分页器初始收起",
                   ((FrameworkElement)win.FindName("ReleasePager")).Visibility
                       == Visibility.Collapsed);
            var notice = (TextBlock)win.FindName("UpdateNotice");
            Expect("提示语不含「示例」", !notice.Text.Contains("示例"), notice.Text);
            Expect("提示语不含「尚未接入」", !notice.Text.Contains("尚未接入"), notice.Text);
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// 回归：远端 tag 带 "v" 前缀（v0.0.14），界面再拼一个 v 会变成 "vv0.0.14"。
    /// 这个 bug 实际出现过，用真实字符串走一遍格式化逻辑锁住。
    /// </summary>
    private static void TestReleaseVersionFormatting()
    {
        // FormatPublishedAt：ISO 时间转本地可读日期，坏输入不能抛。
        // 断言必须按本地时区算：实现用了 ToLocalTime()，直接比 "2026-11-29"
        // 会在 UTC-7 以西的机器上假失败（那个时刻在当地已是 11-28）。
        var fmt = typeof(MainWindow).GetMethod("FormatPublishedAt",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        string iso = (string)fmt.Invoke(null, new object[] { "2026-11-29T06:36:39Z" })!;
        string expectLocal = DateTime.Parse("2026-11-29T06:36:39Z",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal |
            System.Globalization.DateTimeStyles.AssumeUniversal)
            .ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        Expect("ISO 时间可解析（按本地时区）", iso == expectLocal, $"{iso} vs {expectLocal}");
        Expect("空时间显示「日期未知」",
               (string)fmt.Invoke(null, new object[] { "" })! == "日期未知");
        Expect("垃圾时间原样返回",
               (string)fmt.Invoke(null, new object[] { "not-a-date" })! == "not-a-date");

        // ParseMarkdownBlocks：识别标题/列表/段落，空行丢弃，空说明有兜底。
        // 返回 IReadOnlyList<MarkdownBlock>（私有 record struct），用反射取 Kind/Text。
        var parse = typeof(MainWindow).GetMethod("ParseMarkdownBlocks",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Expect("ParseMarkdownBlocks 方法存在", parse is not null,
               string.Join(",", typeof(MainWindow).GetMethods(
                   System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                   .Select(m => m.Name).Where(n => n.Contains("Markdown") || n.Contains("Release"))));
        var blocksObj = parse.Invoke(null,
            new object[] { "# 版本更新\n\n- 修复剪贴板\n- 修复自适应\n\n**完整日志**: https://x" })!;
        var blockList = (System.Collections.IEnumerable)blocksObj;
        var blockItems = blockList.Cast<object>().ToList();
        // 标题 + 2 个列表项 + 1 个段落 = 4 块（空行被丢弃）。
        Expect("识别出 4 个块", blockItems.Count == 4, blockItems.Count.ToString());

        string KindOf(object b) => b.GetType().GetProperty("Kind")!.GetValue(b)!.ToString()!;
        string TextOf(object b) => (string)b.GetType().GetProperty("Text")!.GetValue(b)!;
        Expect("第一块是标题", KindOf(blockItems[0]) == "Heading", KindOf(blockItems[0]));
        Expect("标题去掉了 #", TextOf(blockItems[0]) == "版本更新", TextOf(blockItems[0]));
        Expect("第二块是列表项", KindOf(blockItems[1]) == "Bullet", KindOf(blockItems[1]));
        Expect("列表项去掉了 -", TextOf(blockItems[1]) == "修复剪贴板", TextOf(blockItems[1]));
        Expect("第三块是列表项", KindOf(blockItems[2]) == "Bullet", KindOf(blockItems[2]));
        Expect("最后一块是段落", KindOf(blockItems[3]) == "Paragraph", KindOf(blockItems[3]));

        var fallbackObj = (System.Collections.IEnumerable)parse.Invoke(null, new object[] { "   " })!;
        var fallback = fallbackObj.Cast<object>().ToList();
        Expect("空说明有兜底", fallback.Count == 1 && TextOf(fallback[0]) == "该版本没有提供更新说明。",
               TextOf(fallback[0]));

        // 版本展示必须走 FormatVersionTag：GitHub tag 本身带 v，
        // 界面再拼一个就是 vv0.0.41（下载提示里真实出现过）。
        // 直接调实现，任何人把调用点改回内联拼 "v" + Version 都会被抓到
        // （这里断言的是函数本身；调用点靠 code review + 这条注释守）。
        var vtag = typeof(MainWindow).GetMethod("FormatVersionTag",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Expect("FormatVersionTag 方法存在", vtag is not null);
        foreach (var raw in new[] { "v0.0.41", "0.0.41", "V0.0.41", "vv0.0.41" })
        {
            string shown = (string)vtag.Invoke(null, new object[] { raw })!;
            Expect($"版本单 v 前缀（{raw}）", shown == "v0.0.41", shown);
        }
        Expect("空版本安全",
            (string)vtag.Invoke(null, new object[] { "" })! == "v", "空串应返回 v");
    }

    /// <summary>
    /// 设置相关的纯函数：ExtractFirstUrl / ParseMonitorIndices / IsLevel。
    /// 这些是 UI 事件处理器内部用到的值解析，纯逻辑无副作用，最容易
    /// 也是最该补测的覆盖率缺口。
    /// </summary>
    private static void TestSettingsPureHelpers()
    {
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;

        // ExtractFirstUrl：从文本里揪第一个 http(s) 链接，遇空白/括号/方括号截断。
        var extract = typeof(MainWindow).GetMethod("ExtractFirstUrl", flags)!;
        Expect("提取 https 链接",
            (string?)extract.Invoke(null, new[] { "详见 https://example.com/x 说明" }) == "https://example.com/x",
            (string?)extract.Invoke(null, new[] { "详见 https://example.com/x 说明" }) ?? "");
        Expect("提取 http 链接（无 https 时）",
            (string?)extract.Invoke(null, new[] { "see http://a.b/c" }) == "http://a.b/c");
        Expect("右括号前截断",
            (string?)extract.Invoke(null, new[] { "(https://a.b/c)" }) == "https://a.b/c");
        Expect("无链接返回 null", extract.Invoke(null, new[] { "没有链接" }) is null);

        // IsLevel：设置等级是单个 0-9 数字。
        var isLevel = typeof(MainWindow).GetMethod("IsLevel", flags)!;
        Expect("IsLevel 接受 \"5\"", (bool)isLevel.Invoke(null, new[] { "5" })!);
        Expect("IsLevel 拒绝 \"10\"", !(bool)isLevel.Invoke(null, new[] { "10" })!);
        Expect("IsLevel 拒绝空", !(bool)isLevel.Invoke(null, new[] { "" })!);
        Expect("IsLevel 拒绝字母", !(bool)isLevel.Invoke(null, new[] { "a" })!);

        // ParseMonitorIndices：逗号分隔的显示器编号（1 起），去重、过滤非法。
        var parseMon = typeof(MainWindow).GetMethod("ParseMonitorIndices", flags)!;
        int[] Parse(string? s) => (int[])parseMon.Invoke(null, new object?[] { s })!;
        Expect("显示器解析 \"1,2,3\"", Parse("1,2,3").SequenceEqual(new[] { 1, 2, 3 }));
        Expect("显示器去重 \"1,1,2\"", Parse("1,1,2").SequenceEqual(new[] { 1, 2 }));
        Expect("显示器过滤非法 \"0,1,99\"", Parse("0,1,99").SequenceEqual(new[] { 1 }));
        Expect("显示器空输入为空数组", Parse("").Length == 0);
        Expect("显示器 null 为空数组", Parse(null).Length == 0);
    }

    private static void TestUpdateDownloadEligibility()
    {
        var win = NewMainWindow();
        try
        {
            // 默认走国内镜像加速，不再让用户二选一。
            // 老板反馈：给个「直连/镜像」下拉框等于把判断推给用户，
            // 而且默认还是直连。正确行为是默认镜像、失败自动回退直连。
            var mirrorProp = typeof(MainWindow).GetProperty("DownloadMirrorPrefix",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Expect("存在下载镜像前缀属性", mirrorProp is not null);
            if (mirrorProp is not null)
            {
                string prefix = (string)mirrorProp.GetValue(win)!;
                Expect("默认走国内镜像加速", prefix.Length > 0 && prefix.StartsWith("https://"),
                       $"prefix='{prefix}'");
            }
            // 下拉框已移除，不再让用户选。
            Expect("下载源下拉框已移除", win.FindName("DownloadSourceCombo") is null);

            ((RadioButton)win.FindName("NavAbout")).IsChecked = true;
            var check = (Button)win.FindName("CheckUpdate");
            var download = (Button)win.FindName("DownloadUpdate");
            var cancelCheck = (Button)win.FindName("CancelCheckUpdate");
            var cancelDownload = (Button)win.FindName("CancelUpdate");
            var area = (FrameworkElement)win.FindName("DownloadArea");
            var notice = (TextBlock)win.FindName("UpdateNotice");
            var version = typeof(MainWindow).Assembly.GetName().Version!;
            var newer = new ReleaseInfo($"v{version.Major + 1}.0.0", "", "", "",
                "https://example.invalid/setup.exe", "https://example.invalid/sha256.txt", 0, "");
            var current = newer with { Version = version.ToString(3) };
            Task FailedCheck(CancellationToken _) => win.CheckUpdateAsync(_ =>
                Task.FromException<ReleaseInfo>(new UpdateException("模拟检查失败")));

            win.CheckUpdateAsync(token =>
            {
                win.UpdateLayout();
                Expect("首次检查时取消检查可见，下载区仍折叠",
                    cancelCheck.IsVisible && cancelCheck.IsEnabled && area.Visibility == Visibility.Collapsed &&
                    !cancelDownload.IsEnabled && !check.IsEnabled && !download.IsEnabled);
                cancelCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Expect("取消检查后等待当前请求返回，防止重复点击",
                    token.IsCancellationRequested && cancelCheck.IsVisible && !cancelCheck.IsEnabled &&
                    notice.Text.Contains("正在取消检查"));
                return Task.FromResult(newer);
            }).GetAwaiter().GetResult();
            Expect("首次检查取消后不开放下载并隐藏取消按钮",
                check.IsEnabled && !download.IsEnabled && area.Visibility == Visibility.Collapsed &&
                cancelCheck.Visibility == Visibility.Collapsed && !cancelCheck.IsEnabled && !cancelDownload.IsEnabled &&
                notice.Text == "已取消检查更新。");

            FailedCheck(default).GetAwaiter().GetResult();
            Expect("首次检查失败不开放下载", !download.IsEnabled && area.Visibility == Visibility.Collapsed);
            win.CheckUpdateAsync(_ => Task.FromResult(current)).GetAwaiter().GetResult();
            Expect("相同版本不开放下载", !download.IsEnabled && area.Visibility == Visibility.Collapsed);
            win.CheckUpdateAsync(_ => Task.FromResult(newer with { ChecksumUrl = " " })).GetAwaiter().GetResult();
            Expect("新版本缺校验文件不开放下载", !download.IsEnabled && area.Visibility == Visibility.Visible);
            win.CheckUpdateAsync(_ => Task.FromResult(newer)).GetAwaiter().GetResult();
            Expect("新版本带校验文件可下载", download.IsEnabled && area.Visibility == Visibility.Visible);

            FailedCheck(default).GetAwaiter().GetResult();
            Expect("复查失败保留上次可下载结果", download.IsEnabled && check.IsEnabled &&
                   cancelCheck.Visibility == Visibility.Collapsed && !cancelCheck.IsEnabled && !cancelDownload.IsEnabled &&
                   notice.Text.Contains("模拟检查失败"));
            win.CheckUpdateAsync(token =>
            {
                Expect("复查中禁用检查和下载，允许取消检查", !check.IsEnabled && !download.IsEnabled &&
                       cancelCheck.IsVisible && cancelCheck.IsEnabled && !cancelDownload.IsEnabled);
                cancelCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Expect("取消按钮发出取消信号", token.IsCancellationRequested);
                return Task.FromResult(current);
            }).GetAwaiter().GetResult();
            Expect("复查取消后丢弃新结果并恢复按钮", download.IsEnabled && check.IsEnabled &&
                   cancelCheck.Visibility == Visibility.Collapsed && !cancelCheck.IsEnabled && !cancelDownload.IsEnabled &&
                   notice.Text == "已取消检查更新。");
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// 回归：切到「更新与关于」页应自动查一次远端版本，而不是停在
    /// 「尚未获取远端发布说明」等用户点按钮。
    ///
    /// 用 AutoCheckUpdateOnAbout 开关控制：生产开、测试关。这里验证
    /// 开关打开时切页确实会触发检查（把开关关掉再切，不应触发）。
    /// </summary>
    private static void TestAboutAutoChecksUpdate()
    {
        var win = NewMainWindow();
        try
        {
            var autoField = typeof(MainWindow).GetField("AutoCheckUpdateOnAbout",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var checkedField = typeof(MainWindow).GetField("_autoCheckedUpdate",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            var navRecent = (RadioButton)win.FindName("NavRecent");
            var navAbout = (RadioButton)win.FindName("NavAbout");

            // 先把页面切回最近连接，并清掉「已查」标记，模拟全新的一次进页。
            navRecent.IsChecked = true;
            win.UpdateLayout();

            // 开关关时切 about：不触发。
            autoField.SetValue(win, false);
            checkedField.SetValue(win, false);
            navAbout.IsChecked = true;
            win.UpdateLayout();
            Expect("自动查更新关闭时切页不触发",
                !(bool)checkedField.GetValue(win)!, "不应标记已查");

            // 开关打开、重置标记，再切一次必须触发。
            navRecent.IsChecked = true;
            win.UpdateLayout();
            autoField.SetValue(win, true);
            checkedField.SetValue(win, false);
            navAbout.IsChecked = true;
            win.UpdateLayout();
            Expect("自动查更新打开时切页触发",
                (bool)checkedField.GetValue(win)!, "应标记已查");
        }
        finally { win.Close(); }
    }

    private static void TestUpdateDownloadProgress()
    {
        var win = new MainWindow();
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(MainWindow);
            var snapshot = type.GetField("_downloadProgress", flags)!;
            var lastTicks = type.GetField("_lastSpeedTicks", flags)!;
            var lastBytes = type.GetField("_lastSpeedBytes", flags)!;
            var refresh = type.GetMethod("RefreshDownloadProgress", flags)!;
            var bar = (ProgressBar)win.FindName("UpdateProgress");
            var amount = (TextBlock)win.FindName("DownloadAmount");
            var speed = (TextBlock)win.FindName("DownloadSpeed");
            var remaining = (TextBlock)win.FindName("DownloadRemaining");
            const ulong MiB = 1024 * 1024;

            void Refresh(ulong total)
            {
                // 模拟过去一秒下载了 2 MiB，不等待定时器，也不发网络请求。
                snapshot.SetValue(win, new UpdateService.DownloadProgress(2 * MiB, total, 0));
                lastBytes.SetValue(win, 0UL);
                lastTicks.SetValue(win, System.Diagnostics.Stopwatch.GetTimestamp() -
                    System.Diagnostics.Stopwatch.Frequency);
                refresh.Invoke(win, null);
            }

            Refresh(16 * MiB);
            Expect("已知总量时显示实际百分比", !bar.IsIndeterminate && bar.Value == 12 &&
                   amount.Text.Contains("12%"), amount.Text);
            Expect("已知总量时显示预计剩余时间", remaining.Text.StartsWith("预计剩余"), remaining.Text);

            speed.Text = "";
            Refresh(0);
            Expect("未知总量时不显示假百分比", bar.IsIndeterminate &&
                   amount.Text.StartsWith("已下载 ") && !amount.Text.Contains('%'), amount.Text);
            Expect("未知总量时仍计算下载速度", speed.Text.EndsWith("B/s"), speed.Text);
            Expect("未知总量时清掉上一笔的剩余时间估计",
                   remaining.Text.Contains("无法估算剩余时间"), remaining.Text);
        }
        finally { win.Close(); }

        // Percent 是纯计算，单独验证边界。
        // 走浮点而不是 ulong 整数除法：后者会把 1/3 截成 33（可以接受），
        // 但大数相乘在极端值下容易出偏差，浮点更直观也更不容易写错。
        Expect("进度 0%", new UpdateService.DownloadProgress(0, 100, 0).Percent == 0);
        Expect("进度 100%", new UpdateService.DownloadProgress(100, 100, 0).Percent == 100);
        Expect("进度三分之一向下取整",
            new UpdateService.DownloadProgress(1, 3, 0).Percent == 33,
            new UpdateService.DownloadProgress(1, 3, 0).Percent.ToString());
        // 已下载超过总量（服务器先给错的总大小、或用镜像时内容长度不一致）
        // 必须夹到 100，不能画出超过满格的进度条。
        Expect("超量下载夹到 100%",
            new UpdateService.DownloadProgress(200, 100, 0).Percent == 100,
            new UpdateService.DownloadProgress(200, 100, 0).Percent.ToString());
        // Total=0（服务器没给 Content-Length）返回 -1，UI 据此显示不确定进度。
        Expect("总量未知返回 -1",
            new UpdateService.DownloadProgress(50, 0, 0).Percent == -1);
    }

    /// <summary>
    /// 回归：窗口最小宽度必须由真实内容量出来，不能写死 560。
    /// 验收标准是「最小宽度装得下、少一个像素装不下」：
    ///   1. 首开就收成实测最小宽度，不留大块空白；
    ///   2. 在最小宽度下，标题栏、状态栏、地址栏、记录标题这些并排行都完整，
    ///      左右两半不相交；
    ///   3. 把窗口再缩 1 像素，WPF 会拒绝（MinWidth 生效），说明这正是下界。
    /// </summary>
    private static void TestMinimumWindowWidth()
    {
        var win = NewMainWindow();
        try
        {
            void SettleLayout()
            {
                win.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                win.UpdateLayout();
            }
            SettleLayout();

            double minWidth = win.MinWidth;
            Expect("最小宽度由内容实测，不是写死的 560", minWidth > 0 && Math.Abs(minWidth - 560) > 0.5,
                   $"{minWidth:F1}");
            Expect("首开就是最小宽度", Math.Abs(win.ActualWidth - minWidth) < 1,
                   $"实际 {win.ActualWidth:F1}，最小 {minWidth:F1}");

            // 并排行：左右两半的边界都不能越界，也不能互相压住。
            void ExpectRowFits(string caption, FrameworkElement row)
            {
                Expect(caption + " 完整在窗口内",
                       row.ActualWidth > 0 && row.ActualWidth <= win.ActualWidth + 0.5,
                       $"{row.ActualWidth:F1} vs {win.ActualWidth:F1}");
            }
            ExpectRowFits("标题栏", (FrameworkElement)win.FindName("TitleBarRow"));
            ExpectRowFits("地址栏", (FrameworkElement)win.FindName("AddressRow"));
            ExpectRowFits("状态栏", (FrameworkElement)win.FindName("StatusBarRow"));
            ExpectRowFits("记录标题", (FrameworkElement)win.FindName("RecordsHeader"));

            // 标题栏：品牌一半和窗口按钮一半不能重叠。
            var title = (Grid)((Border)win.FindName("TitleBarRow")).Child;
            var brand = (FrameworkElement)title.Children[0];
            var buttons = (FrameworkElement)title.Children[1];
            var brandBounds = brand.TransformToAncestor(title).TransformBounds(new Rect(brand.RenderSize));
            var buttonBounds = buttons.TransformToAncestor(title).TransformBounds(new Rect(buttons.RenderSize));
            Expect("标题栏品牌与窗口按钮不重叠",
                   brandBounds.Right <= buttonBounds.Left + 0.5,
                   $"品牌右 {brandBounds.Right:F1}，按钮左 {buttonBounds.Left:F1}");

            // 状态栏：记录数和连接状态不能重叠。
            var status = (Grid)((Border)win.FindName("StatusBarRow")).Child;
            var total = (FrameworkElement)status.Children[0];
            var state = (FrameworkElement)status.Children[1];
            var totalBounds = total.TransformToAncestor(status).TransformBounds(new Rect(total.RenderSize));
            var stateBounds = state.TransformToAncestor(status).TransformBounds(new Rect(state.RenderSize));
            Expect("状态栏记录数与连接状态不重叠",
                   totalBounds.Right <= stateBounds.Left + 0.5,
                   $"记录数右 {totalBounds.Right:F1}，状态左 {stateBounds.Left:F1}");

            // 再缩 1 像素必须被 MinWidth 挡住：这正是「少一个像素就装不下」。
            double before = win.ActualWidth;
            win.Width = minWidth - 1;
            SettleLayout();
            Expect("窗口不能缩到最小宽度以下", win.ActualWidth >= minWidth - 0.5,
                   $"{win.ActualWidth:F1} < {minWidth:F1}");
            Expect("试图缩小时宽度没变", Math.Abs(win.ActualWidth - before) < 1,
                   $"{win.ActualWidth:F1} vs {before:F1}");

            // 每个页面、每个设置分类：所有可见控件的右边界都不能超出窗口。
            // 这是“装得下”的直接证据——宽度裁切会表现为某控件右边界越界。
            var root = (FrameworkElement)win.Content;
            int clipped = 0;
            var clippedNames = new List<string>();
            void CheckNoClip(string where)
            {
                void Walk(DependencyObject node)
                {
                    int count = VisualTreeHelper.GetChildrenCount(node);
                    for (int i = 0; i < count; i++)
                    {
                        var child = VisualTreeHelper.GetChild(node, i);
                        // 排除文本光标层：它按内容按需绘制，ActualWidth 是无穷大。
                        if (child is FrameworkElement element && element.IsVisible &&
                            child.GetType().Name != "CaretElement" &&
                            double.IsFinite(element.ActualWidth) &&
                            element.ActualWidth > 0 && element.ActualHeight > 0)
                        {
                            var bounds = element.TransformToAncestor(root)
                                .TransformBounds(new Rect(element.RenderSize));
                            // 右侧允许 1 DIP 的取整误差；超出就是被裁切。
                            if (bounds.Right > root.ActualWidth + 1)
                            {
                                clipped++;
                                clippedNames.Add($"{where}:{element.GetType().Name}" +
                                                 $"({element.Name}) 右边界 {bounds.Right:F1} > {root.ActualWidth:F1}");
                            }
                        }
                        Walk(child);
                    }
                }
                Walk(root);
            }

            foreach (string page in new[] { "NavRecent", "NavShare", "NavAbout" })
            {
                ((System.Windows.Controls.Primitives.ToggleButton)win.FindName(page)).IsChecked = true;
                SettleLayout();
                CheckNoClip(page);
            }

            ((System.Windows.Controls.Primitives.ToggleButton)win.FindName("NavSettings")).IsChecked = true;
            SettleLayout();
            var tabs = (Panel)win.FindName("SettingsTabs");
            foreach (RadioButton tab in tabs.Children)
            {
                tab.IsChecked = true;
                SettleLayout();
                CheckNoClip("设置-" + tab.Tag);
            }
            Expect("最小宽度下没有任何控件被裁切", clipped == 0,
                   clipped == 0 ? null : string.Join("；", clippedNames.Take(8)));

            var fields = (FrameworkElement)win.FindName("SettingFields");
            Expect("设置页两列表单宽度非零", fields.ActualWidth > 0, $"{fields.ActualWidth:F1}");
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// 把四个页面各渲染一张 PNG 到测试目录，供人工核对排版。
    /// 用 RenderTargetBitmap 直接渲染视觉树，不依赖屏幕合成——
    /// 窗口在副屏、负坐标或被遮挡时截图工具会拿到陈旧画面。
    /// </summary>
    private static void CapturePageShots()
    {
        var dir = Environment.GetEnvironmentVariable("TUPIGVNC_SHOT_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        System.IO.Directory.CreateDirectory(dir);

        var win = NewMainWindow();
        try
        {
            void SettleLayout()
            {
                win.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                win.UpdateLayout();
            }

            var root = (FrameworkElement)win.Content;
            foreach (string page in new[] { "NavRecent", "NavSettings", "NavAbout", "NavShare" })
            {
                ((System.Windows.Controls.Primitives.ToggleButton)win.FindName(page)).IsChecked = true;
                SettleLayout();
                // 再等一轮：高度适配在 Loaded 优先级排队，两轮后才稳定。
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
                SettleLayout();

                int width = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
                int height = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(root);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var stream = System.IO.File.Create(
                    System.IO.Path.Combine(dir, page + ".png"));
                encoder.Save(stream);
                Console.WriteLine($"  [SHOT] {page} {width}x{height}");
            }
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// 打印最小宽度各段的实测值，方便人工核对 510 这个数是怎么来的。
    /// 不是断言，只输出；给调试和审查用。
    /// </summary>
    private static void ProbeMinWidth()
    {
        var win = NewMainWindow();
        try
        {
            win.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
            win.UpdateLayout();

            double Natural(FrameworkElement element)
            {
                if (element is null || element.Visibility != Visibility.Visible) return -1;
                element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double width = element.DesiredSize.Width;
                element.InvalidateMeasure();
                return width;
            }

            var main = (Grid)win.FindName("MainArea");
            double structural = 0;
            var parts = new List<string>();
            foreach (ColumnDefinition column in main.ColumnDefinitions)
            {
                double width = column.Width.IsAbsolute ? column.Width.Value : column.MinWidth;
                structural += width;
                parts.Add(width.ToString("F0"));
            }
            Console.WriteLine($"  [PROBE] 三栏 = {string.Join(" + ", parts)} = {structural:F0}");
            foreach (string name in new[] { "TitleBarRow", "AddressRow", "StatusBarRow", "RecordsHeader" })
                Console.WriteLine($"  [PROBE] {name} 自然宽 = {Natural((FrameworkElement)win.FindName(name)):F1}");
            Console.WriteLine($"  [PROBE] Window.MinWidth = {win.MinWidth:F1}，ActualWidth = {win.ActualWidth:F1}");
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// 回归：记录列表必须按可用高度分页，不能靠滚动条（老板明确不要）。
    ///   1. 条目数超过一页时出现分页器；
    ///   2. 每页只渲染放得下的条数，不是全部塞进列表；
    ///   3. 翻页能拿到不同的记录，不丢数据。
    /// </summary>
    private static void TestHistoryPaging()
    {
        var win = NewMainWindow();
        try
        {
            void SettleLayout()
            {
                win.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
                win.UpdateLayout();
            }
            SettleLayout();

            var store = (HistoryStore)typeof(MainWindow)
                .GetField("_history", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(win)!;
            // 塞够多的记录，保证超过一页。
            for (int i = 0; i < 40; i++)
                store.AddOrTouch($"192.0.2.{i}");

            var refresh = typeof(MainWindow).GetMethod("RefreshHistory",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            refresh.Invoke(win, null);
            SettleLayout();

            var list = (ListBox)win.FindName("HistoryList");
            var pager = (FrameworkElement)win.FindName("HistoryPager");
            var pageInfo = (TextBlock)win.FindName("HistoryPageInfo");

            Expect("记录超过一页时分页器可见", pager.Visibility == Visibility.Visible);
            Expect("每页条数受高度限制", list.Items.Count > 0 && list.Items.Count < store.Entries.Count,
                   $"每页 {list.Items.Count} 条，共 {store.Entries.Count} 条");
            Expect("分页信息显示总页数", pageInfo.Text.Contains('/'), pageInfo.Text);

            // 翻到第二页必须拿到不同的记录。
            var firstPage = list.Items.Cast<HistoryEntry>().Select(e => e.Host).ToList();
            ((Button)win.FindName("HistoryNext")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SettleLayout();
            var secondPage = list.Items.Cast<HistoryEntry>().Select(e => e.Host).ToList();
            Expect("第二页与第一页不同", !firstPage.SequenceEqual(secondPage),
                   $"第一页首条 {firstPage.FirstOrDefault()}，第二页首条 {secondPage.FirstOrDefault()}");
            Expect("两页不重复", !firstPage.Intersect(secondPage).Any());

            // 上一页能回来。
            ((Button)win.FindName("HistoryPrev")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SettleLayout();
            Expect("上一页回到第一页",
                   list.Items.Cast<HistoryEntry>().Select(e => e.Host).SequenceEqual(firstPage));
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// 回归：更新说明必须按真实可用高度排页，不能固定 6 块——
    /// 长说明会把下载按钮挤出窗口，短说明又留一大片空白。
    ///   1. 同样的块，页高越小、页数越多；
    ///   2. 每页内容加起来等于全部块（不丢文字）；
    ///   3. 单块再高也独占一页，不会被拆开。
    /// </summary>
    private static void TestReleasePaging()
    {
        var win = NewMainWindow();
        try
        {
            // 先切到关于页，让更新说明面板拿到真实宽度。
            ((RadioButton)win.FindName("NavAbout")).IsChecked = true;
            win.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
            win.UpdateLayout();

            var parse = typeof(MainWindow).GetMethod("ParseMarkdownBlocks",
                BindingFlags.NonPublic | BindingFlags.Static)!;

            // 造一段足够长的说明：60 个块，保证在 800 高下也装不下。
            var sb = new StringBuilder();
            for (int i = 0; i < 60; i++)
            {
                if (i % 5 == 0) sb.AppendLine($"## 第 {i} 节");
                else if (i % 3 == 0) sb.AppendLine($"- 列表项 {i}");
                else sb.AppendLine($"这是第 {i} 段说明文字。{new string('长', i % 4 * 20)}");
            }
            var blocks = (System.Collections.IList)parse.Invoke(null, new object[] { sb.ToString() })!;
            Expect("解析出多个块", blocks.Count > 6, $"{blocks.Count} 块");

            var paginate = typeof(MainWindow).GetMethod("PaginateReleaseBlocks",
                BindingFlags.NonPublic | BindingFlags.Instance)!;

            List<List<object>> Paginate(double pageHeight) =>
                ((System.Collections.IEnumerable)paginate.Invoke(win, new object[] { blocks, pageHeight })!)
                    .Cast<System.Collections.IEnumerable>()
                    .Select(page => page.Cast<object>().ToList())
                    .ToList();

            var tall = Paginate(800);
            var shortPages = Paginate(260);

            Expect("页高越小页数越多", shortPages.Count > tall.Count,
                   $"800 高 {tall.Count} 页，260 高 {shortPages.Count} 页");
            Expect("页数至少 2", tall.Count >= 2, $"{tall.Count} 页");

            int tallTotal = tall.Sum(p => p.Count);
            int shortTotal = shortPages.Sum(p => p.Count);
            Expect("按高度分页不丢块", tallTotal == blocks.Count && shortTotal == blocks.Count,
                   $"800 高共 {tallTotal}，260 高共 {shortTotal}，原始 {blocks.Count}");

            // 每页都要有内容（不产生空页）。
            Expect("没有空页", tall.All(p => p.Count > 0) && shortPages.All(p => p.Count > 0));

            // 页高极小（比单块还小）时，仍然每块独占一页，不丢块。
            var tiny = Paginate(10);
            Expect("页高小于单块时仍不丢块", tiny.Sum(p => p.Count) == blocks.Count,
                   $"{tiny.Sum(p => p.Count)} vs {blocks.Count}");
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// 回归：短说明必须一页放得下，不能切成「2 / 2」再撑出一片空白。
    ///
    /// 老板截图里更新说明只有两行，分页器却显示「2 / 2」，窗口底下
    /// 空出一大块。根因是 <c>ReleasePageHeight</c> 拿
    /// <c>AboutPage.ActualHeight</c> 倒算页高——而 AboutPage 是
    /// Grid 第 2 行的 StackPanel，它的 ActualHeight 就是「窗口给多高
    /// 就有多高」，与分页结果互为因果：算小了就多切一页，多切一页
    /// 窗口又撑高，永远差最后一行。
    ///
    /// 这条用一个短说明（三五行）走真实布局，断言分页结果只有 1 页。
    ///
    /// 变异验证：把 ReleasePageHeight 改回 `AboutPage.ActualHeight -
    /// outside - ...` 的写法，这条必须失败。
    /// </summary>
    private static void TestShortReleaseFitsOnePage()
    {
        var win = NewMainWindow();
        try
        {
            ((RadioButton)win.FindName("NavAbout")).IsChecked = true;
            win.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
            win.UpdateLayout();

            var releaseNotes = (RichTextBox)win.FindName("ReleaseNotes");
            var releasePager = (FrameworkElement)win.FindName("ReleasePager");
            Expect("关于页可见", ((FrameworkElement)win.FindName("AboutPage")).Visibility == Visibility.Visible);

            // 真实布局已经就绪，页高必须是正数（否则等于「还没量到」，
            // 分页逻辑会退回一页——那就测不出问题了）。
            var pageHeight = (double)typeof(MainWindow)
                .GetProperty("ReleasePageHeight", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(win)!;
            Expect("可用页高为正", pageHeight > 120, $"{pageHeight:F0}");

            // 造一段短说明：三行，任何合理页高都放得下。
            // ParseMarkdownBlocks 返回 IReadOnlyList<MarkdownBlock>，
            // 必须原样取回（不能转 List<object>，反射赋值要精确类型）。
            var parse = typeof(MainWindow).GetMethod("ParseMarkdownBlocks",
                BindingFlags.NonPublic | BindingFlags.Static)!;
            const string shortNotes = "## v0.0.43\n\n- 修复设置页布局错位\n- 修复关于页空白一页";
            object blocks = parse.Invoke(null, new object[] { shortNotes })!;
            int blockCount = ((System.Collections.ICollection)blocks).Count;
            Expect("短说明解析出多个块", blockCount >= 2, $"{blockCount} 块");

            // 走真实分页入口：先写进 _releaseBlocks，再调 RenderReleasePage。
            typeof(MainWindow).GetField("_releaseBlocks", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(win, blocks);
            typeof(MainWindow).GetMethod("RenderReleasePage", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(win, null);
            win.UpdateLayout();

            var pages = (System.Collections.IList)typeof(MainWindow)
                .GetField("_releasePages", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(win)!;
            Expect("短说明只占一页", pages.Count == 1, $"{pages.Count} 页");
            Expect("分页器不显示", releasePager.Visibility != Visibility.Visible,
                   releasePager.Visibility.ToString());
            Expect("说明内容确实渲染了", releaseNotes.Document is not null
                   && releaseNotes.Document.Blocks.Count > 0);
        }
        finally { win.Close(); }
    }

    /// <summary>
    /// 回归：取消更新必须真的停住原生下载，不能只是改个 UI 状态。
    /// 不联网验证原生取消标志的完整语义：
    ///   1. 置位后，下载前的安全检查仍然先拒绝不可信域名（安全不降级）；
    ///   2. 复位后同一地址仍被安全检查拒绝，不会因为残留标志误判；
    ///   3. 取消与失败的文案不同——取消不能显示成「下载失败」。
    /// 真正的下载中取消需要联网环境，这里只锁住标志和文案两段可离线验证的部分。
    /// </summary>
    private static void TestUpdateCancelInterop()
    {
        var untrusted = new ReleaseInfo("v99.0.0", "", "", "",
            "https://example.invalid/setup.exe", "https://example.invalid/sha256.txt", 0, "");

        string DownloadError(ReleaseInfo release)
        {
            try
            {
                UpdateService.DownloadAndInstall(release, null, "");
                return "";
            }
            catch (UpdateException ex)
            {
                return ex.Message;
            }
        }

        // 取消标志置位时，不可信域名依然先被安全检查拒绝。
        VncInterop.vnc_cancel_update();
        Expect("取消标志不影响安全检查", DownloadError(untrusted).Contains("可信"),
               DownloadError(untrusted));

        // 复位后同样被拒绝，说明取消标志没有残留成误判。
        VncInterop.vnc_reset_update_cancel();
        Expect("复位后不可信域名仍被拒绝", DownloadError(untrusted).Contains("可信"),
               DownloadError(untrusted));

        // 取消的语义必须是独立标记，不能混进普通失败文案。
        // 这里直接验证 UI 对 CANCELLED 的区分（见 DownloadUpdate_Click 的 catch 分支）。
        var win = NewMainWindow();
        try
        {
            var notice = (TextBlock)win.FindName("UpdateNotice");
            var amount = (TextBlock)win.FindName("DownloadAmount");
            var remaining = (TextBlock)win.FindName("DownloadRemaining");
            // 模拟原生返回 CANCELLED。
            var method = typeof(MainWindow).GetMethod("ShowUpdateCancelled",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Expect("存在取消专用的 UI 展示方法", method is not null);
            if (method is not null)
            {
                method.Invoke(win, null);
                Expect("取消显示「已取消」而不是「下载失败」",
                       amount.Text == "已取消" && notice.Text.Contains("取消") && !notice.Text.Contains("失败"),
                       $"amount={amount.Text}, notice={notice.Text}");
            }
        }
        finally { win.Close(); }
    }

    private static void TestAuthPanelLayout()
    {
        var win = NewMainWindow();
        try
        {
            // 用户名/密码应该左右两列排列（同一 Grid 行、不同列），
            // 不是竖排拉满整个宽度。之前竖排输入框拉得老长，用户反馈要左右。
            var user = (FrameworkElement)win.FindName("AuthUserField");
            var pass = (FrameworkElement)win.FindName("AuthPasswordField");
            Expect("用户名字段存在", user is not null);
            Expect("密码字段存在", pass is not null);
            Expect("用户名在 Grid 第 0 列", System.Windows.Controls.Grid.GetColumn(user!) == 0,
                   System.Windows.Controls.Grid.GetColumn(user!).ToString());
            Expect("密码在 Grid 第 2 列", System.Windows.Controls.Grid.GetColumn(pass!) == 2,
                   System.Windows.Controls.Grid.GetColumn(pass!).ToString());
        }
        finally { win.Close(); }
    }

    private static void TestRecordPanels()
    {
        var win = NewMainWindow();
        try
        {
            var rename = (FrameworkElement)win.FindName("RenamePanel");
            var delete = (FrameworkElement)win.FindName("DeletePanel");
            Expect("重命名面板存在", rename is not null);
            Expect("删除面板存在", delete is not null);
            Expect("初始都收起",
                   rename.Visibility == Visibility.Collapsed &&
                   delete.Visibility == Visibility.Collapsed);
        }
        finally { win.Close(); }
    }

    private static void TestTrustPanel()
    {
        var win = NewMainWindow();
        try
        {
            var panel = (FrameworkElement)win.FindName("TrustPanel");
            var check = (CheckBox)win.FindName("TrustCheck");
            var accept = (Button)win.FindName("TrustAccept");
            Expect("信任面板存在", panel is not null);
            Expect("初始隐藏", panel.Visibility == Visibility.Collapsed);
            Expect("默认不可接受（必须先核对指纹）", !accept.IsEnabled);

            check.IsChecked = true;
            win.UpdateLayout();
            Expect("勾选后可接受", accept.IsEnabled);
        }
        finally { win.Close(); }
    }

    private static void TestAdaptiveHeight()
    {
        var win = NewMainWindow();
        try
        {
            double baseHeight = win.Height;

            void SettleLayout()
            {
                win.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                win.UpdateLayout();
            }

            void ExpectInsideMainArea(string caption, FrameworkElement element)
            {
                var main = (FrameworkElement)win.FindName("MainArea");
                var bounds = element.TransformToAncestor(main)
                    .TransformBounds(new Rect(element.RenderSize));
                Expect(caption, element.IsVisible && element.ActualHeight > 0 &&
                                bounds.Top >= -1 && bounds.Bottom <= main.ActualHeight + 1,
                       $"底边 {bounds.Bottom:F1}，主区高 {main.ActualHeight:F1}");
            }

            ((RadioButton)win.FindName("NavSettings")).IsChecked = true;
            SettleLayout();
            var tabs = (Panel)win.FindName("SettingsTabs");
            var apply = (FrameworkElement)win.FindName("ApplySettings");
            var navAbout = (FrameworkElement)win.FindName("NavAbout");
            var notice = (TextBlock)win.FindName("SettingsNotice");
            foreach (RadioButton tab in tabs.Children)
            {
                tab.IsChecked = true;
                SettleLayout();
                ExpectInsideMainArea($"{tab.Tag}分类的应用按钮可见", apply);
                ExpectInsideMainArea($"{tab.Tag}分类的左栏末项可见", navAbout);
            }

            notice.Text = "设置已保存。";
            SettleLayout();
            double settingsHeight = win.Height;
            notice.Text = "设置已保存。\n第一行补充说明。\n第二行补充说明。\n第三行补充说明。";
            SettleLayout();
            Expect("设置提示多行时窗口跟着增高", win.Height > settingsHeight + 10);
            ExpectInsideMainArea("设置提示完整可见", notice);

            ((RadioButton)win.FindName("NavRecent")).IsChecked = true;
            SettleLayout();
            Expect("切回记录页恢复高度", Math.Abs(win.Height - baseHeight) < 1,
                   $"{win.Height:F0} vs {baseHeight:F0}");
        }
        finally { win.Close(); }
    }

    // ============================================================
    // 工具
    // ============================================================

    private static MainWindow NewMainWindow()
    {
        var win = (MainWindow)Activator.CreateInstance(
            typeof(MainWindow), new object[] { null });
        // 关掉「进关于页自动查更新」：测试里要打真实网络，还会和用例
        // 自己调的 CheckUpdateAsync 抢 _updateCancellation。
        win.AutoCheckUpdateOnAbout = false;
        win.Show();
        win.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
        return win;
    }

    private static void Run(string name, Action test)
    {
        int before = _fail;
        try { test(); }
        catch (Exception ex) { Fail(name + " 抛异常", $"{ex.GetType().Name}: {ex.Message}"); }
        Console.WriteLine($"[{(_fail == before ? "PASS" : "FAIL")}] {name}");
    }

    private static void Expect(string what, bool ok, string detail = null)
    {
        if (ok) { _pass++; return; }
        _fail++;
        string msg = what + (detail is null ? "" : $" -> {detail}");
        _failures.Add(msg);
        _log.AppendLine("  FAIL " + msg);
    }

    private static void Fail(string what, string detail)
    {
        _fail++;
        _failures.Add($"{what} -> {detail}");
        _log.AppendLine($"  FAIL {what} -> {detail}");
    }

    /// <summary>临时目录里的 history.json，用完即删。</summary>
    private sealed class TempDir : IDisposable
    {
        private readonly string _dir = Path.Combine(
            Path.GetTempPath(), "TuPigVNC-tests", Guid.NewGuid().ToString("N"));

        public string FilePath => Path.Combine(_dir, "history.json");

        /// <summary>.tigervnc 配置文件路径（同一临时目录）。</summary>
        public string ConfigPath => Path.Combine(_dir, "test.tigervnc");

        public TempDir() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }
    }
}
