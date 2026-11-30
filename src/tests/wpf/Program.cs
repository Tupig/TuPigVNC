using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TuPigVNC.Wpf;
using TuPigVNC.Wpf.Services;

namespace WpfFunctionalTests;

/// <summary>
/// WPF 功能行为测试：每个可见功能至少一条断言。
/// 只验证行为（控件状态、配置持久化、历史记录、参数解析），
/// 外观对比度由 tmp/verification/ui-test 单独覆盖。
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
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TuPigVNC;component/Themes/Material3.xaml")
        });

        try
        {
            Run("命令行参数解析", TestCommandLine);
            Run("历史记录增删与去重", TestHistory);
            Run("主窗口导航切页", TestNavigation);
            Run("地址栏占位符联动", TestAddressBar);
            Run("设置页六个分类", TestSettingsTabs);
            Run("关于页版本与更新入口", TestAboutPage);
            Run("更新说明格式化", TestReleaseVersionFormatting);
            Run("记录操作面板", TestRecordPanels);
            Run("认证面板两列布局", TestAuthPanelLayout);
            Run("信任指纹面板", TestTrustPanel);
            Run("窗口自适应高度", TestAdaptiveHeight);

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
            Run("远程部署建议", ServiceTests.TestRemoteDeployAdvise);
            Run("绿色版导出", ServiceTests.TestSharingExportPortable);
            Run("会话录制回放", ServiceTests.TestSessionRecorderRoundTrip);
            Run("录制文件健壮性", ServiceTests.TestSessionPlayerRejectsCorruptFiles);
            Run("远程管理通道", ServiceTests.TestRemoteDeployChannels);
            Run("远程部署步骤", ServiceTests.TestRemoteDeploySteps);

            // ---- 原生互操作层：真实加载 TuPigVNC.Core.dll ----
            Run("VncInterop 导出符号", InteropTests.TestVncInteropExports);
            Run("VncSession 句柄生命周期", InteropTests.TestVncSessionLifecycle);
            Run("VncSession 配置调用", InteropTests.TestVncSessionConfiguration);
            Run("VncSession 释放后空操作", InteropTests.TestVncSessionMethodsAfterDispose);
            Run("脏矩形拷贝边界", InteropTests.TestCopyFrameRectBoundaries);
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
            Run("鼠标按钮掩码", SessionWindowTests.TestMouseButtonMask);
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
            Run("日志目录 bin 下取上一级", AppTests.TestPreferredLogDir);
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

            // 切到设置页应长高（内容比记录页多）
            ((RadioButton)win.FindName("NavSettings")).IsChecked = true;
            win.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
            double settingsHeight = win.Height;

            Expect("设置页窗口变高", settingsHeight >= baseHeight,
                   $"{baseHeight:F0} -> {settingsHeight:F0}");

            // 切回记录页恢复
            ((RadioButton)win.FindName("NavRecent")).IsChecked = true;
            win.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, new Action(() => { }));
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
