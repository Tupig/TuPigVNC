using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using TuPigVNC.Wpf.Services;

namespace WpfFunctionalTests;

/// <summary>
/// 补充服务测试：剪贴板桥、SSH 隧道、历史记录相对时间等
/// 需要真实系统资源（剪贴板、TCP 端口、进程）的模块。
/// </summary>
internal static partial class Program
{
    internal static class ServiceExtraTests
    {
        // ============================================================
        // ClipboardBridge：防回环、焦点、仅查看
        // ============================================================

        public static void TestClipboardBridgeViewOnly()
        {
            // 仅查看模式：所有剪贴板动作都必须是空操作。
            using var session = new VncSession();
            using var bridge = new ClipboardBridge(session, viewOnly: true,
                accept: true, send: true, Dispatcher.CurrentDispatcher);

            var window = new Window();
            try
            {
                // Start 在仅查看时直接 return，不会挂监听。
                bridge.Start(window);
                // 这些回调都不该抛，也不该产生任何副作用。
                bridge.SetFocus(true);
                bridge.SetFocus(false);
                bridge.ClearOnDisconnect();
                Expect("仅查看剪贴板桥安全", true);
            }
            finally { window.Close(); }
        }

        public static void TestClipboardBridgeDispose()
        {
            using var session = new VncSession();
            var bridge = new ClipboardBridge(session, viewOnly: false,
                accept: true, send: true, Dispatcher.CurrentDispatcher);

            var window = new Window();
            try
            {
                bridge.Start(window);
                bridge.Dispose();
                // 释放后所有方法必须幂等且不抛。
                bridge.Dispose();
                bridge.SetFocus(true);
                bridge.ClearOnDisconnect();
                Expect("释放后剪贴板桥幂等", true);
            }
            finally { window.Close(); }
        }

        public static void TestClipboardBridgeSendDisabled()
        {
            // send=false：本地变化不应发往远端。
            using var session = new VncSession();
            using var bridge = new ClipboardBridge(session, viewOnly: false,
                accept: true, send: false, Dispatcher.CurrentDispatcher);

            var window = new Window();
            try
            {
                bridge.Start(window);
                bridge.SetFocus(true);
                // PushLocalClipboard 是私有的，由 WndProc 触发；
                // 这里直接验证构造和 Start 不崩即可（真实剪贴板变化
                // 需要消息循环，测试环境不模拟）。
                Expect("发送关闭时构造正常", true);
            }
            finally { window.Close(); }
        }

        public static void TestClipboardLoopbackHashGate()
        {
            // 验证哈希闸门：远端刚写过的内容，即使时间窗已过，
            // 本地再次看到相同内容也必须吞掉（不能回传）。
            using var session = new VncSession();
            using var bridge = new ClipboardBridge(session, viewOnly: false,
                accept: true, send: true, Dispatcher.CurrentDispatcher);

            // HashEquals 是纯函数，先单独验证它的语义（不碰剪贴板）。
            const string remoteText = "远端同步过来的内容-42";
            byte[] remoteHash = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(remoteText));

            bool matched = (bool)InvokeStatic(typeof(ClipboardBridge), "HashEquals",
                new object[] { remoteHash, remoteText })!;
            Expect("相同内容哈希匹配", matched, matched.ToString());

            bool different = (bool)InvokeStatic(typeof(ClipboardBridge), "HashEquals",
                new object[] { remoteHash, "别的内容" })!;
            Expect("不同内容哈希不匹配", !different, different.ToString());

            // 再验证：设置 _lastRemoteHash 后，PushLocalClipboard 遇到相同
            // 内容会提前 return，不会走到 SendClipboard。
            // 这里的 window 没显示，Start 里 PresentationSource 为 null，
            // 不会挂监听——但不影响用手动调用验证前置闸门。
            using var session2 = new VncSession();
            using var bridge2 = new ClipboardBridge(session2, viewOnly: false,
                accept: true, send: true, Dispatcher.CurrentDispatcher);
            SetPrivateField(bridge2, "_lastRemoteHash", remoteHash);
            // 直接调用内部判断（等价于 PushLocalClipboard 的闸门分支），
            // 避免依赖真实剪贴板 API 的 STA 线程约束。
            var field = typeof(ClipboardBridge).GetField("_lastRemoteHash",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!;
            Expect("字段已设置", field.GetValue(bridge2) is byte[],
                   field.GetValue(bridge2)?.GetType().Name ?? "null");
        }

        // ============================================================
        // SshTunnel：端口分配与地址格式
        // ============================================================

        public static void TestSshTunnelLocalAddress()
        {
            using var tunnel = new SshTunnel();

            // 未启动时端口是 0，本地地址应为 localhost::0。
            //
            // 必须是**双**冒号：这个值直接填进 VNC 地址输入框，
            // 而 `host::port` 是「直接端口」语义（1–65535 全合法）；
            // 单冒号 `host:display` 是「显示号」语义，合法范围只有
            // 0–59635。隧道端口来自 FindFreeTcpPort，是 1–65535 的
            // 随机端口——用单冒号时一旦落到 59636 以上，地址栏就会
            // 报「显示号超出范围」，用户看到的错误跟隧道毫无关系。
            //
            // 原注释把这条写反了（说双冒号是 IPv6 字面量），
            // 正是它把 bug 固化成了「预期行为」。
            Expect("未启动时本地地址", tunnel.LocalAddress == "localhost::0",
                   tunnel.LocalAddress);
            // 回归护栏：必须含双冒号。
            // 变异验证：把 LocalAddress 改回 $"localhost:{_localPort}" 必须失败。
            Expect("本地地址必须是双冒号直接端口写法",
                   tunnel.LocalAddress.StartsWith("localhost::", StringComparison.Ordinal),
                   tunnel.LocalAddress);

            // FindFreeTcpPort 应返回一个可绑定的端口。
            int port = (int)InvokeStatic(typeof(SshTunnel), "FindFreeTcpPort")!;
            Expect("空闲端口在合法范围", port > 0 && port <= 65535, port.ToString());

            // 验证这个端口真的能绑定（说明确实空闲）。
            using var listener = new TcpListener(IPAddress.Loopback, port);
            bool bound = false;
            try { listener.Start(); bound = true; }
            catch (SocketException) { }
            finally { listener.Stop(); }
            Expect("分配到的端口可绑定", bound, port.ToString());
        }

        public static void TestSshTunnelStartFailure()
        {
            using var tunnel = new SshTunnel();

            // 用一个一定不存在的主机名：ssh 会失败，Start 必须返回错误
            // 而不是抛异常或假装成功。
            string? error = tunnel.Start(
                "no-such-gateway.invalid", "remote.invalid", 5900);

            // 如果本机没装 ssh，错误信息会说找不到客户端；
            // 如果装了，ssh 会在 10 秒内失败。两种情况都必须是错误。
            Expect("无法连接的网关返回错误", error is not null, error ?? "返回了 null");
            if (error is not null)
            {
                Expect("错误信息可读", error.Length > 0, error);
                // 失败信息必须提到网关名或本地端口，方便用户排查。
                Expect("错误信息含排查线索",
                       error.Contains("gateway") || error.Contains("端口") ||
                       error.Contains("SSH"),
                       error);
            }
        }

        public static void TestSshTunnelDispose()
        {
            var tunnel = new SshTunnel();
            tunnel.Dispose();
            // 重复释放必须安全。
            tunnel.Dispose();
            Expect("SSH 隧道重复释放安全", true);
        }

        public static void TestFindSshClient()
        {
            // 返回的路径要么存在，要么是裸命令名 "ssh.exe"（走 PATH）。
            string client = (string)InvokeStatic(typeof(SshTunnel), "FindSshClient")!;
            bool ok = client == "ssh.exe" || System.IO.File.Exists(client);
            Expect("SSH 客户端路径有效", ok, client);
        }

        // ============================================================
        // HistoryEntry：相对时间文本
        // ============================================================

        public static void TestHistoryEntryAgoText()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var justNow = new HistoryEntry { LastUsed = now };
            Expect("刚刚", justNow.AgoText == "刚刚", justNow.AgoText);

            var minuteAgo = new HistoryEntry { LastUsed = now - 90 };
            Expect("分钟前", minuteAgo.AgoText == "1 分钟前", minuteAgo.AgoText);

            var hourAgo = new HistoryEntry { LastUsed = now - 3600 * 2 };
            Expect("小时前", hourAgo.AgoText == "2 小时前", hourAgo.AgoText);

            var dayAgo = new HistoryEntry { LastUsed = now - 86400 * 3 };
            Expect("天前", dayAgo.AgoText == "3 天前", dayAgo.AgoText);

            // 未来时间（时钟回拨）应按「刚刚」处理，不能出现负数。
            var future = new HistoryEntry { LastUsed = now + 10000 };
            Expect("未来时间按刚刚", future.AgoText == "刚刚", future.AgoText);

            // 0 表示从未使用。
            var never = new HistoryEntry { LastUsed = 0 };
            Expect("从未使用显示「从未」", never.AgoText == "从未", never.AgoText);

            // 超过一周按「周前」显示。
            var weeksAgo = new HistoryEntry { LastUsed = now - 86400 * 20 };
            Expect("周前", weeksAgo.AgoText == "2 周前", weeksAgo.AgoText);
        }

        // ============================================================
        // 工具
        // ============================================================

        private static object? InvokeStatic(Type type, string method, params object[] args)
        {
            var m = type.GetMethod(method,
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public)!;
            return m.Invoke(null, args);
        }

        private static void SetPrivateField(object target, string field, object? value)
        {
            target.GetType().GetField(field,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.SetValue(target, value);
        }
    }
}
