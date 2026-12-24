using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using TuPigVNC.Wpf.Services;

namespace TuPigVNC.Wpf;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // 界面固定简体中文；不修改地区格式或键盘设置。
        var uiCulture = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
        System.Globalization.CultureInfo.CurrentUICulture = uiCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = uiCulture;

        // 渲染后端选择：优先 GPU 硬件加速，只有在硬件加速不可用时
        // 才回退软件渲染。
        //
        // 历史：之前一律写死 SoftwareOnly，是因为 WinUI 3 在本机渲染
        // 管线坏死（只有根 Grid 背景能画）。但那是 WinUI 3 的问题，
        // WPF 的 D3D 硬件加速本身正常——实测 GPU/软件两种模式输出
        // 完全一致。写死 SoftwareOnly 等于让所有像素走 CPU 光栅化，
        // 白白吃 CPU、吃内存。
        //
        // WPF 的 RenderMode.Default 自带「硬件不可用就回退」逻辑
        // （Tier 0 环境自动软件渲染），所以这里设 Default 即可安全
        // 兼顾「任何环境都能显示」和「能用 GPU 就用 GPU」。
        RenderOptions.ProcessRenderMode = SelectRenderMode();

        // UI 线程上的未处理异常不能静默吞掉——那会让「点了按钮没反应」
        // 变成无从排查的幽灵问题。写到用户临时目录下的日志里，
        // 同时在界面上给出可见提示后退出。
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        // 被控端的旧日志目录（{app}\User\logs、{app}\bin\User\logs）
        // 统一并入 {app}\logs，然后清掉旧目录（2026-12-24 用户拍板：
        // 「日志都应该在 {app}\logs 目录下」）。
        //
        // 放在这里而不是日志目录解析里：解析那段在锁里，搬文件耗时，
        // 在锁里做会阻塞其它写日志的线程。
        //
        // 被控端（core 层）启动时也做同一件事——服务可能先于客户端启动，
        // 两边都做是幂等的。
        TuPigVNC.Wpf.Services.RunLog.MigrateLegacyServerLogs();

        // 启动时记一条，方便用户「给日志」时至少有启动记录和版本信息。
        TuPigVNC.Wpf.Services.RunLog.Info(
            $"==== TuPigVNC {typeof(App).Assembly.GetName().Version} 启动 " +
            $"({Environment.OSVersion}) 日志目录: {TuPigVNC.Wpf.Services.RunLog.Directory} ====");

        // 把原生核心的日志（握手、RTT、协议错误、断开原因）转发到
        // 同一份运行日志。核心的 vlog 是全局单例，不挂这个回调时全部
        // 静默丢弃——用户「想看详细信息都看不到」的根源就在这。
        // 级别用 DEBUG（100）：排查「连上就断」需要看到协议细节；
        // 日志按天切、有大小上限，不会无限涨。
        VncLogSink.Install();

        base.OnStartup(e);

        // 命令行：-h / -v 直接输出到控制台并退出，不建窗口。
        var options = CommandLineOptions.Parse(e.Args);
        if (options.ShowHelp || options.ShowVersion)
        {
            ShowConsoleText(options.ShowHelp
                ? CommandLineOptions.HelpText(GetProgramName())
                : $"TuPigVNC {typeof(App).Assembly.GetName().Version}");
            Shutdown(options.ShowHelp ? 1 : 0);
            return;
        }

        if (options.Error is { } error)
        {
            ShowConsoleText($"参数错误：{error}\n\n{CommandLineOptions.HelpText(GetProgramName())}");
            Shutdown(2);
            return;
        }

        // 必须包 try/catch。
        //
        // App.xaml 里 ShutdownMode="OnMainWindowClose"——进程只在主窗口
        // 关闭时才退出。如果构造抛异常（主题资源缺失、XAML 解析失败、
        // 命令行应用失败），异常会被 DispatcherUnhandledException 接住
        // 并 e.Handled=true，但 MainWindow 仍是 null，ShutdownMode 等
        // 不到主窗口关闭 → **进程挂在后台没有窗口**，用户在任务管理器
        // 里只能看到一个不响应的 TuPigVNC，再启动也只会多一个。
        try
        {
            MainWindow = new MainWindow(options);
            MainWindow.Show();
        }
        catch (Exception ex)
        {
            string log = WriteCrashLog("Startup", ex);
            MessageBox.Show(
                $"程序启动失败：\n\n{ex.Message}\n\n详细信息已写入：\n{log}",
                "TuPigVNC · 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            // 用非 0 退出码，便于脚本/快捷方式判断失败。
            Shutdown(3);
        }
    }

    /// <summary>
    /// 选择渲染后端：硬件加速可用就用 GPU，否则回退软件渲染。
    ///
    /// WPF 的 Tier 等级：
    ///   Tier 2 = 完整硬件加速（大多数独显/核显）
    ///   Tier 1 = 部分硬件加速（老显卡）
    ///   Tier 0 = 无硬件加速（远程桌面、无显卡的虚拟机）
    /// Tier 0 时 RenderMode.Default 仍会回退软件渲染，但显式设
    /// SoftwareOnly 更明确，也避免部分驱动在 Tier 0 下报假加速。
    /// </summary>
    private static System.Windows.Interop.RenderMode SelectRenderMode()
    {
        int tier = System.Windows.Media.RenderCapability.Tier >> 16;
        // Tier 1/2 有真实硬件加速；Tier 0（含远程桌面会话）走软件。
        return tier >= 1
            ? System.Windows.Interop.RenderMode.Default    // GPU
            : System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    /// <summary>
    /// UI 线程未处理异常：记日志 + 提示用户，然后继续运行而不是静默崩溃。
    /// 崩溃现场比「窗口突然没了」有用得多。
    /// </summary>
    private void OnDispatcherUnhandledException(
        object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        string log = WriteCrashLog("UI", e.Exception);
        MessageBox.Show(
            $"发生未处理的界面错误：\n\n{e.Exception.Message}\n\n详细信息已写入：\n{log}",
            "TuPigVNC · 错误", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            WriteCrashLog("Domain", ex);
    }

    /// <summary>把异常写到 logs\crash-*.log（和运行日志同目录），返回路径。</summary>
    private static string WriteCrashLog(string source, Exception ex)
    {
        try
        {
            string dir = TuPigVNC.Wpf.Services.RunLog.Directory;
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{source}.log");
            File.WriteAllText(file,
                $"[{DateTime.Now:O}] 来源={source}\n{ex}\n");
            return file;
        }
        catch (Exception)
        {
            // 连日志都写不了（磁盘满/权限）时不能再抛——否则递归崩溃。
            return "(无法写入日志)";
        }
    }

    private static string GetProgramName() =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "TuPigVNC";

    /// <summary>
    /// 帮助和版本号走控制台。WPF 是 GUI 子系统，没有控制台时
    /// 写到 stderr 会丢；用 MessageBox 保证用户看得见。
    /// </summary>
    private static void ShowConsoleText(string text)
    {
        if (TryWriteConsole(text)) return;
        MessageBox.Show(text, "TuPigVNC", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static bool TryWriteConsole(string text)
    {
        try
        {
            if (GetConsoleWindow() == IntPtr.Zero) return false;
            Console.Out.Write(text + "\n");
            return true;
        }
        catch (Exception) { return false; }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    /// <summary>
    /// 把窗口标题栏切成暗色，并套用 Windows 11 的 20px 圆角，
    /// 与旧版 ServerDialog::show() 的 DWM 处理保持一致。
    /// </summary>
    public static void ApplyDarkTitleBar(Window window) => ApplyDarkTitleBar(window, true);

    /// <param name="systemRoundCorners">
    /// 自绘边框和圆角的无边框窗口传 false：DWM 再切一次会把 1px 边框切成缺口。
    /// </param>
    public static void ApplyDarkTitleBar(Window window, bool systemRoundCorners)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        int dark = 1;
        // DWMWA_USE_IMMERSIVE_DARK_MODE = 20（Win10 1809+ 用 19）
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));

        // DWMWA_WINDOW_CORNER_PREFERENCE：1 = DONOTROUND，2 = ROUND。
        int round = systemRoundCorners ? 2 : 1; // DWMWCP_ROUND / DWMWCP_DONOTROUND
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute,
        ref int value, int size);
}
