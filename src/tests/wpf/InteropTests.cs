using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TuPigVNC.Wpf.Dialogs;
using TuPigVNC.Wpf.Services;

namespace WpfFunctionalTests;

/// <summary>
/// 原生互操作层与会话包装测试。
///
/// 这些用例真正加载 <c>TuPigVNC.Core.dll</c> 并调用 C ABI，
/// 验证 P/Invoke 封送、句柄生命周期、回调分发和异常边界。
/// 不连接真实 VNC 服务器——连接协议由 tmp/verification/e2e 单独覆盖。
/// </summary>
internal static partial class Program
{
    internal static class InteropTests
    {
        // ============================================================
        // VncInterop：导出的 C ABI 真的能调通
        // ============================================================

        public static void TestVncInteropExports()
        {
            // 版本串：证明 DLL 加载成功且导出符号可用。
            string version = VncInterop.Version();
            Expect("版本串非空", version.Length > 0, version);
            Expect("版本串含 TuPigVNC.Core", version.Contains("TuPigVNC.Core"), version);
            Expect("版本串不含异常标记", !version.StartsWith("核心 DLL 不可用"), version);

            // 最简导出：验证调用约定（Cdecl）正确，否则栈会歪。
            Expect("TestAdd 3+4=7", VncInterop.TestAdd(3, 4) == 7, VncInterop.TestAdd(3, 4).ToString());
            Expect("TestAdd 负数", VncInterop.TestAdd(-5, 2) == -3);
            Expect("TestAdd 零", VncInterop.TestAdd(0, 0) == 0);
        }

        public static void TestVncSessionLifecycle()
        {
            var session = new VncSession();
            try
            {
                Expect("创建后句柄有效", session.IsValid);
                Expect("创建未泄漏错误", session.FatalError is null, session.FatalError);

                // 未连接时的只读查询应有确定默认值，不能崩。
                // 注意 BitsPerSecond 初始是带宽估算的默认值 20 Mbps，
                // 不是 0——只有累计计数没跑过才是 0。
                var stats = session.GetStats();
                Expect("未连接累计计数全零",
                       stats.Updates == 0 && stats.Pixels == 0 && stats.Bytes == 0,
                       $"{stats}");
                Expect("未连接带宽为默认估算值", stats.BitsPerSecond > 0,
                       stats.BitsPerSecond.ToString());
                Expect("未连接音频不可用", !session.IsAudioAvailable);

                // 扩展统计：未连接时全零（RTT 没测、帧间隔没算、没丢帧、不是「不支持」）。
                var ext = session.GetExtendedStats();
                Expect("未连接扩展统计全零",
                       ext == (0u, 0u, 0u, false), ext.ToString());

                // 回归：0ms 是合法 RTT（本地/局域网连接）。判断「测到没」
                // 必须走独立标志，不能看 RttMs > 0——否则本地连接永远
                // 显示「测量中…」。未连接时必须是「没测到」。
                Expect("未连接时 RTT 未测到", !session.IsRttMeasured());

                // 关键回归：注入「0ms 但已测到」——这正是本地连接的真实状态。
                // 用 RttMs > 0 判断的实现会在这里失败（返回 false）。
                var handle = (IntPtr)typeof(VncSession)
                    .GetField("_handle", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .GetValue(session)!;
                VncInterop.vnc_test_set_rtt_stats(handle, 0, 1);
                Expect("0ms 也算已测到（本地连接不能卡在测量中）",
                       session.IsRttMeasured(), "RttMs=0 但 rttMeasured=1");
                Expect("0ms 时 RTT 值就是 0", session.GetExtendedStats().RttMs == 0);

                // 没测到必须是 false（对照，防止实现恒返回 true）。
                VncInterop.vnc_test_set_rtt_stats(handle, 0, 0);
                Expect("没测到时返回 false", !session.IsRttMeasured());

                // 未连接时调 MeasureRtt 必须安全空操作（句柄有效但没 socket）。
                session.MeasureRtt();
                Expect("未连接测 RTT 不抛", true);

                // ---- 富格式剪贴板：未连接时的确定行为 ----
                Expect("未连接无剪贴板格式", session.GetClipboardFormats() == 0,
                       session.GetClipboardFormats().ToString());
                Expect("未连接取数据返回 null",
                       session.GetClipboardData(VncSession.ClipboardHtml) is null);
                Expect("未连接发数据返回 false",
                       !session.SendClipboardData(VncSession.ClipboardHtml,
                                                  new byte[] { 1, 2, 3 }));
                // 空数据必须拒绝，不能拿去发给服务器。
                Expect("空数据发送被拒",
                       !session.SendClipboardData(VncSession.ClipboardUtf8, Array.Empty<byte>()));
                // 非法格式号必须安全返回，不能越界。
                Expect("非法格式号返回 null", session.GetClipboardData(99) is null);
                Expect("负数格式号返回 null", session.GetClipboardData(-1) is null);

                // 格式常量必须是「单个 2 的幂且 ≤16」的位标志。
                // 这是 ABI 契约：原生按位标志（1<<0..4）解释，和 rfb 一致。
                // 曾出现原生当「数组下标」处理的 bug——传 HTML(4) 被错成
                // Files 位、RTF(2) 被错成 HTML 位。这里直接锁常量本身。
                foreach (var (name, value) in new[]
                {
                    ("Utf8", VncSession.ClipboardUtf8),
                    ("Rtf", VncSession.ClipboardRtf),
                    ("Html", VncSession.ClipboardHtml),
                    ("Dib", VncSession.ClipboardDib),
                    ("Files", VncSession.ClipboardFiles),
                })
                {
                    Expect($"{name} 是单个 2 的幂", value > 0 && (value & (value - 1)) == 0,
                           value.ToString());
                    Expect($"{name} 不超过 16（5 种格式）", value <= (1 << 4), value.ToString());
                }
                // 5 个格式位必须两两不同（不能有重复常量）。
                var flags = new[]
                {
                    VncSession.ClipboardUtf8, VncSession.ClipboardRtf,
                    VncSession.ClipboardHtml, VncSession.ClipboardDib,
                    VncSession.ClipboardFiles,
                };
                Expect("5 个格式位互不相同", flags.Distinct().Count() == 5);

                // CopyFrame 未连接应返回 null 而不是抛。
                var frame = session.CopyFrame(out int w, out int h);
                Expect("未连接无帧可拷", frame is null, frame is null ? "null" : $"{frame.Length} 字节");
                Expect("未连接帧尺寸为 0", w <= 0 || h <= 0, $"{w}x{h}");
            }
            finally { session.Dispose(); }

            // Dispose 后句柄应失效，重复释放必须安全（幂等）。
            Expect("释放后句柄失效", !session.IsValid);
            session.Dispose();
            Expect("重复释放不抛", true);
        }

        public static void TestVncSessionConfiguration()
        {
            using var session = new VncSession();

            // 这些 setter 在未连接时必须安静成功（句柄有效即转发到原生）。
            session.SetShared(true);
            session.SetShared(false);
            session.SetAudioEnabled(true);
            session.SetAudioEnabled(false);
            session.SetAutoSelectQuality(true);
            session.SetAutoSelectQuality(false);
            session.SetEncoding(7);
            session.SetCompressLevel(4);
            session.SetQualityLevel(8);
            session.SendPointer(100, 200, 1);
            session.Refresh();
            session.RequestRemoteSize(1920, 1080);
            session.RequestScreenLayout(1920, 1080, new[] { 0, 0, 1920, 1080 }, 1);
            Expect("配置调用不抛异常", true);

            // 安全类型：本核心应至少支持 None。
            string available = VncSession.AvailableSecurityTypes();
            Expect("可用安全类型非空", available.Length > 0, available);

            // 设置合法安全类型组合应被接受。
            bool acceptsNone = session.SetSecurityTypes("None");
            Expect("接受 None 安全类型", acceptsNone, acceptsNone ? "ok" : "被拒");

            // 空组合：没有任何可用安全类型，必须拒绝（返回 false）。
            // 接受空组合会让连接阶段因为「没有任何安全类型」失败，
            // 而且错误信息离真实原因很远。
            bool acceptsEmpty = session.SetSecurityTypes("");
            Expect("空安全类型被拒", !acceptsEmpty, acceptsEmpty ? "被接受（错误）" : "ok");

            // 未知名字必须整份拒绝，绝不静默丢弃——否则会出现
            // 「以为启用了 VncAuth，实际只剩 None」这种静默降级。
            bool acceptsUnknown = session.SetSecurityTypes("None,不存在的类型");
            Expect("未知安全类型整份被拒", !acceptsUnknown,
                   acceptsUnknown ? "被接受（降级风险）" : "ok");

            // 大小写：secTypeNum 用 strncasecmp，全小写必须能识别。
            bool acceptsLower = session.SetSecurityTypes("none");
            Expect("安全类型大小写不敏感", acceptsLower, acceptsLower ? "ok" : "被拒");

            // 只有逗号没有内容：等价于空组合，拒绝。
            bool acceptsComma = session.SetSecurityTypes(",");
            Expect("只有逗号被拒", !acceptsComma, acceptsComma ? "被接受（错误）" : "ok");

            // 前后空白必须被裁掉（和 ListParameter 解析一致）。
            bool acceptsSpaces = session.SetSecurityTypes("  None  ");
            Expect("安全类型两端空白被裁", acceptsSpaces, acceptsSpaces ? "ok" : "被拒");

            // X509 路径（未编译 GnuTLS 时应安静跳过）。
            session.SetX509CA(@"C:\nonexistent\ca.pem");
            session.SetX509CRL(@"C:\nonexistent\crl.pem");
            Expect("X509 设置不抛异常", true);
        }

        /// <summary>
        /// 回归：服务器没通告 SetDesktopSize 能力时，resize 请求必须
        /// 静默忽略，绝不能抛致命异常把连接掐断。
        ///
        /// 老板实机现象：拖窗口 → 自动重连 → 窗口弹回拉伸前的尺寸。
        /// 根因是 CMsgWriter::writeSetDesktopSize 在服务器不支持时抛
        /// logic_error，被事件循环当致命错误关连接，MainWindow 再自动
        /// 重连。macOS 屏幕共享服务正是这种「不通告」的服务器。
        /// </summary>
        public static void TestResizeIgnoredWhenUnsupported()
        {
            using var session = new VncSession();

            // 服务器是否支持 SetDesktopSize，两种情况下请求都必须入队。
            // 上一版为了「不重连」提前 return 把请求整个丢掉了，结果
            // 「拖窗口不重连，但也永远不自适应」——矫枉过正。
            // 正确行为：照常入队，执行时只吞掉「服务器不支持」的异常。
            foreach (bool supported in new[] { false, true })
            {
                session.TestClearQueue();
                session.TestSetSupportsDesktopSize(supported);
                session.RequestRemoteSize(1600, 900);
                Expect($"服务器{(supported ? "支持" : "不支持")}时 resize 都入队",
                       session.TestQueuedEventCount() == 1,
                       $"supported={supported} 队列长度={session.TestQueuedEventCount()}");

                // 多屏布局走同一条路径。
                session.TestClearQueue();
                session.RequestScreenLayout(1600, 900, new[] { 0, 0, 1600, 900 }, 1);
                Expect($"服务器{(supported ? "支持" : "不支持")}时多屏布局也入队",
                       session.TestQueuedEventCount() == 1,
                       $"supported={supported} 队列长度={session.TestQueuedEventCount()}");
            }

            // 清掉排队的操作：未连接时 writer_ 为空，跑起来会空指针。
            session.TestClearQueue();
        }

        /// <summary>
        /// 回归：RTT 测量必须发 fenceFlagRequest（0x80000000），不能发 1。
        ///
        /// 老板实机现象：性能浮层一直显示「不支持」，RTT 永远测不到。
        /// 根因：measureRtt 传的是 1u（BlockBefore 位），而
        /// CConnection::fence 靠 (flags & fenceFlagRequest) 判断「要不要
        /// 回写」——传 1 时判断为假，消息根本没发出去，服务器永远收不到，
        /// 2 秒后客户端误判「服务器不支持 fence」。
        /// </summary>
        public static void TestRttFenceFlags()
        {
            // rfb 的 fenceFlagRequest 是 1<<31，不是 1。
            uint flags = VncInterop.vnc_test_rtt_fence_flags();
            Expect("RTT fence 用 fenceFlagRequest 位",
                   flags == (1u << 31),
                   $"flags=0x{flags:X8}（期望 0x80000000）");
            Expect("RTT fence 不能是 BlockBefore(1)",
                   flags != 1u,
                   $"flags=0x{flags:X8}");

            // 用真实 Session 包装层再确认一次，防止 ABI 转发出错。
            using var session = new VncSession();
            // 这一句只为覆盖「未连接时不抛」，真正断言在上面。
            session.MeasureRtt();
            Expect("未连接测 RTT 不抛", true);
        }

        /// <summary>
        /// 回归：measureRtt 必须把 fence 排进事件循环队列，不能直接写网络流。
        ///
        /// 老板实机现象：连上 10.15.129.44 后每 2-3 秒「连接成功→断开→重连」
        /// 死循环。
        /// 根因：measureRtt 由 UI 线程的统计定时器每秒调用，而 writer()/
        /// outStream() 是事件循环线程专用的。上一版把 fence 从「永不发」
        /// 改成「真发」后，UI 线程直接往同一个输出流写，两个线程交错出
        /// 垃圾字节，服务器收到后断开 → 自动重连 → 又发 fence → 又断。
        /// 修法：像 sendKey/sendPointer 一样走 enqueue。
        /// </summary>
        public static void TestMeasureRttQueuesFence()
        {
            using var session = new VncSession();
            session.TestClearQueue();
            int before = session.TestQueuedEventCount();

            // 未连接时 measureRtt 会在 sock_ 判空处直接返回，走不到 enqueue。
            // 所以这里只验证「不崩」；真正的线程隔离靠代码审查 + 上面
            // TestRttFenceFlags 锁常量。已连接时的入队行为需要真实服务器，
            // 标记为实机验证项（见提交说明）。
            session.MeasureRtt();
            Expect("measureRtt 不崩", true);

            // 至少确认未连接时没有往队列里塞无效操作（sock_ 为空提前返回）。
            Expect("未连接时 measureRtt 不产生队列项",
                   session.TestQueuedEventCount() == before,
                   $"队列从 {before} 变成 {session.TestQueuedEventCount()}");
        }

        public static void TestCopyFrameRectBoundaries()
        {
            // 未连接时没有帧快照，CopyFrameRect 必须返回 false 而不是崩。
            using var session = new VncSession();
            var target = new byte[64 * 48 * 4];

            // 无帧：任何矩形都返回 false。
            Expect("无帧时拷贝矩形返回 false",
                   !session.CopyFrameRect(target, 64, 48, 0, 0, 8, 8));

            // 尺寸非法：返回 false。
            Expect("零宽矩形返回 false",
                   !session.CopyFrameRect(target, 64, 48, 0, 0, 0, 8));
            Expect("零高矩形返回 false",
                   !session.CopyFrameRect(target, 64, 48, 0, 0, 8, 0));
            Expect("负尺寸返回 false",
                   !session.CopyFrameRect(target, 64, 48, 0, 0, -8, 8));

            // 目标缓冲不够：返回 false 而不是越界写。
            var tooSmall = new byte[100];
            Expect("缓冲不足返回 false",
                   !session.CopyFrameRect(tooSmall, 64, 48, 0, 0, 8, 8));

            // 目标尺寸为 0：返回 false。
            Expect("目标宽 0 返回 false",
                   !session.CopyFrameRect(target, 0, 48, 0, 0, 8, 8));
        }

        public static void TestVncSessionMethodsAfterDispose()
        {
            // 释放之后所有方法都必须变成空操作——界面可能在关窗后
            // 还有排队的事件回调进来，不能因此崩溃。
            var session = new VncSession();
            session.Dispose();

            session.RequestStop();
            session.Stop();
            session.StartLoop();
            session.SetShared(true);
            session.SetAudioEnabled(true);
            session.SetEncoding(0);
            session.SendKey(0, 0, 0);
            session.SendKeyRelease(0);
            session.SendPointer(0, 0, 0);
            session.Refresh();
            session.SetFramebuffer(IntPtr.Zero, 0, 0, 0);
            session.SendClipboard("x");
            session.RequestClipboard();
            session.AnnounceClipboard(false);
            session.RequestRemoteSize(1, 1);
            session.RequestScreenLayout(1, 1, Array.Empty<int>(), 0);
            Expect("释放后全部方法为空操作", !session.IsValid);
            // 句柄为 0 时 GetStats 直接返回全零元组（不转发原生）。
            Expect("释放后统计全零", session.GetStats() == (0u, 0u, 0u, 0ul),
                   session.GetStats().ToString());
            Expect("释放后音频不可用", !session.IsAudioAvailable);
        }

        // ============================================================
        // RemoteCursorImage：CUR 格式拼装
        // ============================================================

        public static void TestRemoteCursorImage()
        {
            const int w = 8, h = 8;
            var rgba = new byte[w * h * 4];
            for (int i = 0; i < rgba.Length; i++) rgba[i] = (byte)(i % 256);

            var stream = RemoteCursorImage.BuildCursorStream(w, h, 2, 3, rgba);
            try
            {
                Expect("光标流可读", stream.CanRead);

                var header = new byte[6];
                stream.ReadExactly(header, 0, 6);
                // ICONDIR：reserved=0, type=2(cursor), count=1
                Expect("ICONDIR reserved=0", header[0] == 0 && header[1] == 0,
                       $"{header[0]},{header[1]}");
                Expect("ICONDIR type=2", header[2] == 2 && header[3] == 0,
                       $"{header[2]},{header[3]}");
                Expect("ICONDIR count=1", header[4] == 1 && header[5] == 0,
                       $"{header[4]},{header[5]}");

                var entry = new byte[16];
                stream.ReadExactly(entry, 0, 16);
                Expect("目录项宽度", entry[0] == w, entry[0].ToString());
                Expect("目录项高度", entry[1] == h, entry[1].ToString());
                // 热点 X 在偏移 4-5（小端），Y 在 6-7
                Expect("热点 X", entry[4] == 2 && entry[5] == 0, $"{entry[4]},{entry[5]}");
                Expect("热点 Y", entry[6] == 3 && entry[7] == 0, $"{entry[6]},{entry[7]}");

                // 剩余部分必须与预期长度一致（BMP 头 + XOR + AND 掩码）。
                long remaining = stream.Length - stream.Position;
                int andStride = ((w + 31) / 32) * 4;
                int expected = 40 + w * 4 * h + andStride * h;
                Expect("图像数据长度正确", remaining == expected, $"{remaining} vs {expected}");
            }
            finally { stream.Dispose(); }
        }

        public static void TestRemoteCursorImageBoundaries()
        {
            // 尺寸 0 → 抛 ArgumentOutOfRangeException
            bool threw = false;
            try { RemoteCursorImage.BuildCursorStream(0, 8, 0, 0, new byte[32]); }
            catch (ArgumentOutOfRangeException) { threw = true; }
            Expect("宽度 0 被拒", threw);

            // 超过 256 → 抛异常（CUR 格式上限）
            threw = false;
            try { RemoteCursorImage.BuildCursorStream(257, 8, 0, 0, new byte[257 * 8 * 4]); }
            catch (ArgumentOutOfRangeException) { threw = true; }
            Expect("超尺寸被拒", threw);

            // 数据不足 → ArgumentException
            threw = false;
            try { RemoteCursorImage.BuildCursorStream(8, 8, 0, 0, new byte[10]); }
            catch (ArgumentException) { threw = true; }
            Expect("数据不足被拒", threw);

            // 边界值 256 应通过（对应目录项 0 的约定）
            var stream = RemoteCursorImage.BuildCursorStream(256, 1, 0, 0, new byte[256 * 4]);
            try
            {
                stream.Position = 6;
                var entry = new byte[2];
                stream.ReadExactly(entry, 0, 2);
                Expect("256 宽写成 0", entry[0] == 0, entry[0].ToString());
            }
            finally { stream.Dispose(); }

            // 热点越界应被 clamp 而不是抛
            var clamp = RemoteCursorImage.BuildCursorStream(8, 8, 999, -5, new byte[8 * 8 * 4]);
            try { Expect("越界热点被 clamp", clamp.Length > 0); }
            finally { clamp.Dispose(); }
        }

        // ============================================================
        // ReleaseInfo / UpdateService：版本比较与安全边界
        // ============================================================

        public static void TestReleaseInfo()
        {
            var release = new ReleaseInfo(
                "1.2.3", "TuPigVNC", "2026-01-01", "https://example.com",
                "https://example.com/dl", "https://example.com/dl.sha256",
                48L * 1024 * 1024, "notes");

            Expect("版本号", release.Version == "1.2.3", release.Version);
            Expect("名称", release.Name == "TuPigVNC", release.Name);
            Expect("文件大小 MB", Math.Abs(release.SizeMegabytes - 48.0) < 0.01,
                   release.SizeMegabytes.ToString("F2"));

            // 未知大小时 SizeMegabytes 必须是 0，不能除出 NaN/Inf。
            var unknown = release with { Size = 0 };
            Expect("未知大小 = 0", unknown.SizeMegabytes == 0, unknown.SizeMegabytes.ToString());

            // HasUpdate 用语义化版本比较。
            Expect("1.2.3 高于 1.2.2", release.HasUpdate("1.2.2"));
            Expect("1.2.3 不高于 1.2.3", !release.HasUpdate("1.2.3"));
            Expect("1.2.3 不高于 1.3.0", !release.HasUpdate("1.3.0"));

            // record 相等性
            var same = release with { };
            Expect("record 相等", release == same);
            Expect("record 哈希一致", release.GetHashCode() == same.GetHashCode());
            Expect("record 不等", release != (same with { Version = "9.9.9" }));

            var (v, n, _, _, _, _, _, _) = release;
            Expect("Deconstruct 版本", v == "1.2.3", v);
            Expect("Deconstruct 名称", n == "TuPigVNC", n);
        }

        public static void TestCompareVersions()
        {
            Expect("1.0 < 2.0", UpdateService.CompareVersions("1.0", "2.0") < 0);
            Expect("2.0 > 1.0", UpdateService.CompareVersions("2.0", "1.0") > 0);
            Expect("1.0 == 1.0", UpdateService.CompareVersions("1.0", "1.0") == 0);
            Expect("1.0.1 > 1.0", UpdateService.CompareVersions("1.0.1", "1.0") > 0);
            Expect("1.0.10 > 1.0.9（数字比较）",
                   UpdateService.CompareVersions("1.0.10", "1.0.9") > 0);
            Expect("0.0.7 < 0.0.8", UpdateService.CompareVersions("0.0.7", "0.0.8") < 0);
        }

        public static void TestDownloadWithoutChecksumRejected()
        {
            // 安全红线：没有 SHA-256 校验文件时绝不能自动安装。
            var noChecksum = new ReleaseInfo(
                "9.9.9", "x", "", "", "https://example.com/dl.exe", "",
                1, "");

            bool threw = false;
            try { UpdateService.DownloadAndInstall(noChecksum); }
            catch (UpdateException ex)
            {
                threw = true;
                Expect("拒绝原因提到 SHA-256", ex.Message.Contains("SHA-256"), ex.Message);
            }
            Expect("无校验文件被拒绝", threw);

            // null 参数必须抛 ArgumentNullException（契约清晰）。
            threw = false;
            try { UpdateService.DownloadAndInstall(null!); }
            catch (ArgumentNullException) { threw = true; }
            Expect("null 发行版被拒", threw);
        }

        // ============================================================
        // AuthDialog：认证对话框行为
        // ============================================================

        public static void TestAuthDialog()
        {
            // 安全 + 需要用户名密码
            var secure = NewAuthDialog(secure: true, needsUser: true,
                needsPassword: true, showKeepPassword: true);
            try
            {
                // DialogResult 只能在 ShowDialog 建立的模态循环里赋值。
                // 用 Loaded 回调在对话框显示后自动填值并点确定，
                // 保证走的是真实按钮逻辑（Ok_Click）而不是复制一份。
                secure.Loaded += (_, _) =>
                {
                    secure.UsernameBox.Text = "alice";
                    secure.PasswordBox.Password = "p@ss";
                    secure.KeepPasswordCheck.IsChecked = true;
                    typeof(AuthDialog)
                        .GetMethod("Ok_Click", System.Reflection.BindingFlags.Instance |
                                               System.Reflection.BindingFlags.NonPublic)!
                        .Invoke(secure, new object[] { secure, new RoutedEventArgs() });
                };
                bool? result = secure.ShowDialog();

                Expect("安全横幅文字", secure.SecureText.Text == "此连接是安全的",
                       secure.SecureText.Text);
                Expect("用户名面板可见", secure.UsernamePanel.Visibility == Visibility.Visible);
                Expect("密码面板可见", secure.PasswordPanel.Visibility == Visibility.Visible);
                Expect("记住密码可见", secure.KeepPasswordCheck.Visibility == Visibility.Visible);
                Expect("用户名已提交", secure.Username == "alice", secure.Username);
                Expect("密码已提交", secure.Password == "p@ss", "(已隐藏)");
                Expect("记住密码已提交", secure.KeepPassword);
                Expect("对话框结果为 true", result == true, result?.ToString());
            }
            finally { secure.Close(); }

            // 不安全 + 只需密码：用户名面板收起
            var insecure = NewAuthDialog(secure: false, needsUser: false,
                needsPassword: true, showKeepPassword: false);
            try
            {
                Expect("不安全横幅文字", insecure.SecureText.Text == "此连接不安全",
                       insecure.SecureText.Text);
                Expect("用户名面板收起", insecure.UsernamePanel.Visibility == Visibility.Collapsed);
                Expect("密码面板可见", insecure.PasswordPanel.Visibility == Visibility.Visible);
                Expect("记住密码收起", insecure.KeepPasswordCheck.Visibility == Visibility.Collapsed);
            }
            finally { insecure.Close(); }

            // 完全不需要密码：两个面板都收起
            var none = NewAuthDialog(secure: true, needsUser: false,
                needsPassword: false, showKeepPassword: true);
            try
            {
                Expect("无需用户名", none.UsernamePanel.Visibility == Visibility.Collapsed);
                Expect("无需密码", none.PasswordPanel.Visibility == Visibility.Collapsed);
                // showKeepPassword 为 true 但不需要密码时也必须收起
                Expect("无密码时隐藏记住密码",
                       none.KeepPasswordCheck.Visibility == Visibility.Collapsed);
            }
            finally { none.Close(); }
        }

        private static AuthDialog NewAuthDialog(bool secure, bool needsUser,
            bool needsPassword, bool showKeepPassword)
        {
            var dialog = new AuthDialog(secure, needsUser, needsPassword, showKeepPassword);
            // 不 Show：对话框内容已在构造时初始化，属性可直接断言。
            // 需要渲染的控件（Loaded 里才读的）用 UpdateLayout 触发。
            dialog.UpdateLayout();
            return dialog;
        }
    }
}
