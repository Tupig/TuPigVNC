using System.IO;
using System.Windows;
using TuPigVNC.Wpf;

namespace WpfFunctionalTests;

/// <summary>
/// 应用启动宿主测试：崩溃日志、程序名、控制台输出、暗色标题栏。
///
/// <c>OnStartup</c> 本身会接管整个 Application 生命周期，测试进程
/// 已经在跑，不能再调一次——它由 <c>tmp/verification</c> 的启动验证覆盖。
/// 这里测的是它依赖的纯工具方法。
/// </summary>
internal static partial class Program
{
    internal static class AppTests
    {
        public static void TestWriteCrashLog()
        {
            var ex = new InvalidOperationException("测试崩溃");

            // WriteCrashLog 是 private static；用反射调，验证它真的落盘。
            string path = (string)InvokePrivateStatic(
                typeof(App), "WriteCrashLog", "Test", ex)!;

            Expect("崩溃日志返回路径", !string.IsNullOrEmpty(path), path);
            if (path != "(无法写入日志)")
            {
                Expect("崩溃日志文件存在", File.Exists(path), path);
                try
                {
                    string content = File.ReadAllText(path);
                    Expect("日志含来源", content.Contains("来源=Test"), content[..Math.Min(80, content.Length)]);
                    Expect("日志含异常类型", content.Contains("InvalidOperationException"),
                           "缺异常类型");
                    Expect("日志含异常消息", content.Contains("测试崩溃"), "缺消息");
                }
                finally
                {
                    try { File.Delete(path); } catch { }
                }
            }
        }

        public static void TestGetProgramName()
        {
            // 应返回当前进程名（测试宿主是 testhost 或 WpfFunctionalTests）。
            string name = (string)InvokePrivateStatic(typeof(App), "GetProgramName")!;
            Expect("程序名非空", !string.IsNullOrEmpty(name), name);
            Expect("程序名不含扩展名", !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase),
                   name);
        }

        public static void TestTryWriteConsole()
        {
            // 测试进程通常没有控制台；无论有没有，都不该抛异常。
            // 返回 true 表示写了控制台，false 表示走 MessageBox 兜底。
            var result = InvokePrivateStatic(typeof(App), "TryWriteConsole", "测试输出");
            Expect("控制台写入返回 bool", result is bool, result?.GetType().Name ?? "null");
            // 不验证具体 true/false——取决于测试是否挂在控制台里运行。
        }

        public static void TestApplyDarkTitleBarNullHandle()
        {
            // 未显示过的窗口 Handle == 0，ApplyDarkTitleBar 必须安静返回。
            var window = new Window();
            try
            {
                App.ApplyDarkTitleBar(window);
                App.ApplyDarkTitleBar(window, true);
                App.ApplyDarkTitleBar(window, false);
                Expect("零句柄标题栏安全", true);
            }
            finally { window.Close(); }
        }

        public static void TestPreferredLogDir()
        {
            // 安装布局：{app}\bin\TuPigVNC.exe → 日志放 {app}\logs
            // （安装脚本创建的正是 {app}\logs，而不是 {app}\bin\logs）。
            string app = Path.Combine(Path.GetTempPath(), "TuPigVNC-App");
            string installed = TuPigVNC.Wpf.Services.RunLog.PreferredLogDir(
                Path.Combine(app, "bin"));
            Expect("bin 下日志去上一级",
                   installed == Path.Combine(app, "logs"), installed);

            // 绿色版：exe 直接解压在某个目录 → 同级 logs。
            string portable = TuPigVNC.Wpf.Services.RunLog.PreferredLogDir(app);
            Expect("绿色版日志同级",
                   portable == Path.Combine(app, "logs"), portable);

            // 大小写不敏感（Windows 路径不分大小写）。
            string upper = TuPigVNC.Wpf.Services.RunLog.PreferredLogDir(
                Path.Combine(app, "BIN"));
            Expect("BIN 大写也去上一级",
                   upper == Path.Combine(app, "logs"), upper);

            // 末尾带分隔符也要正确（有的地方传进来带斜杠）。
            string trailing = TuPigVNC.Wpf.Services.RunLog.PreferredLogDir(
                Path.Combine(app, "bin") + Path.DirectorySeparatorChar);
            Expect("带尾分隔符也去上一级",
                   trailing == Path.Combine(app, "logs"), trailing);
        }

        private static object? InvokePrivateStatic(Type type, string method, params object[] args)
        {
            var m = type.GetMethod(method,
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public)!;
            return m.Invoke(null, args);
        }
    }
}
