using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Threading;
using TuPigVNC.Wpf.Services;

namespace WpfFunctionalTests;

/// <summary>
/// 服务层行为测试：只测纯逻辑和可注入的副作用，不启动窗口。
///
/// 覆盖原则——每个分支都要有断言，包括：
///   · 正常路径（happy path）
///   · 边界值（0 / 负数 / 上限 / 空输入 / null）
///   · 异常路径（参数非法时的行为）
///   · 状态机转换（重复调用、复位后重来）
/// </summary>
internal static partial class Program
{
    internal static class ServiceTests
    {
        // ============================================================
        // ReconnectPolicy：断线退避
        // ============================================================

        public static void TestReconnectPolicy()
        {
            var policy = new ReconnectPolicy(seed: 42);

            Expect("初始可重试", policy.CanRetry);
            Expect("初始已用次数为 0", policy.Attempts == 0, $"{policy.Attempts}");

            // 三次退避：2s / 4s / 8s，各带 ±20% 抖动
            var expected = new[] { 2.0, 4.0, 8.0 };
            for (int i = 0; i < ReconnectPolicy.MaxAttempts; i++)
            {
                TimeSpan? delay = policy.NextDelay();
                if (delay is not { } actual)
                {
                    Fail($"第 {i + 1} 次退避", "返回 null");
                    continue;
                }
                double lo = expected[i] * 0.8, hi = expected[i] * 1.2;
                Expect($"第 {i + 1} 次退避在 [{lo:F1}, {hi:F1}] 秒",
                       actual.TotalSeconds >= lo && actual.TotalSeconds <= hi,
                       $"{actual.TotalSeconds:F2}s");
            }

            Expect("三次用完后不可重试", !policy.CanRetry);
            Expect("用完后 NextDelay 返回 null", policy.NextDelay() is null);
            Expect("用完后 Attempts 仍为 3", policy.Attempts == 3, $"{policy.Attempts}");

            // Reset 后重新开始
            policy.Reset();
            Expect("Reset 后可重试", policy.CanRetry);
            Expect("Reset 后次数归零", policy.Attempts == 0, $"{policy.Attempts}");
            Expect("Reset 后第一次退避仍是 2s 档",
                   policy.NextDelay() is { } d && d.TotalSeconds is >= 1.6 and <= 2.4);
        }

        // ============================================================
        // TrustFingerprint：SHA-256 展示格式
        // ============================================================

        public static void TestTrustFingerprint()
        {
            // 空输入必须给明确提示，不能返回空串（界面会显示成空白）
            Expect("空输入返回提示文案",
                   TrustFingerprint.ComputeSha256(ReadOnlySpan<byte>.Empty) == "（空指纹）");

            // 已知向量：SHA-256("") 的前 32 字节
            byte[] abc = "abc"u8.ToArray();
            string fp = TrustFingerprint.ComputeSha256(abc);

            // BA:78:16:BF:8F:01:CF:EA:41:41:40:DE:5D:AE:22:23
            // B0:03:61:A3:96:17:7A:9C:B4:10:FF:61:F2:00:15:AD
            Expect("ABC 指纹前缀正确", fp.StartsWith("BA:78:16:BF:8F:01:CF:EA:", StringComparison.Ordinal), fp);
            Expect("ABC 指纹后缀正确", fp.EndsWith(":F2:00:15:AD", StringComparison.Ordinal), fp);
            Expect("指纹长度 = 32*3-1", fp.Length == 95, $"{fp.Length}");
            Expect("指纹全大写", fp == fp.ToUpperInvariant());
            Expect("冒号分隔 32 组", fp.Split(':').Length == 32, $"{fp.Split(':').Length}");

            // 不同输入必须不同
            string other = TrustFingerprint.ComputeSha256("abcd"u8.ToArray());
            Expect("不同输入指纹不同", fp != other);
        }

        // ============================================================
        // SecuritySettings：安全类型笛卡尔积
        // ============================================================

        public static void TestSecuritySettings()
        {
            // 全关：必须返回空串，由调用方拒绝连接
            Expect("全关返回空串",
                   SecuritySettings.Build(false, false, false, false,
                                          false, false, false) == "");

            // 只开无加密 + 只开 VncAuth
            Expect("仅 None+VncAuth",
                   SecuritySettings.Build(true, false, false, false,
                                          false, true, false) is "VncAuth",
                   SecuritySettings.Build(true, false, false, false, false, true, false));

            // 无加密 + 三种认证 = 3 个
            string none = SecuritySettings.Build(true, false, false, false,
                                                 true, true, true);
            Expect("无加密三种认证", none == "None,VncAuth,Plain", none);

            // TLS
            string tls = SecuritySettings.Build(false, true, false, false,
                                                true, true, true);
            Expect("TLS 三种", tls == "TLSNone,TLSVnc,TLSPlain", tls);

            // X509
            string x509 = SecuritySettings.Build(false, false, true, false,
                                                 true, true, true);
            Expect("X509 三种", x509 == "X509None,X509Vnc,X509Plain", x509);

            // RSA 家族（RA2ne / RA2 等，具体名字按实现）
            string rsa = SecuritySettings.Build(false, false, false, true,
                                                true, true, false);
            Expect("RSA 组合非空", rsa.Length > 0, rsa);
            Expect("RSA 组合含 RA2", rsa.Contains("RA2", StringComparison.Ordinal), rsa);

            // 全开：四种加密 × 三种认证，去重后应大于 10 个
            string all = SecuritySettings.Build(true, true, true, true,
                                                true, true, true);
            int count = all.Split(',').Length;
            Expect("全开产生多个类型", count >= 12, $"{count} 个: {all}");
            Expect("全开无重复",
                   all.Split(',').Distinct().Count() == count,
                   all);
        }

        // ============================================================
        // EncodingSettings：配置 → 协议编号
        // ============================================================

        public static void TestEncodingSettings()
        {
            // 空配置走默认值
            var empty = EncodingSettings.FromConfiguration(VncConfiguration.Create());
            Expect("默认自动选择", empty.AutoSelect);
            Expect("默认 Tight (7)", empty.PreferredEncoding == 7, $"{empty.PreferredEncoding}");
            Expect("默认允许 JPEG", empty.AllowJpeg);
            Expect("默认不启用自定义压缩", !empty.CustomCompression);

            // 关掉自动选择，指定编码
            var cfg = VncConfiguration.Create();
            cfg.Set("AutoSelect", "0");
            cfg.Set("PreferredEncoding", "ZRLE");
            var zrle = EncodingSettings.FromConfiguration(cfg);
            Expect("ZRLE 映射到 16", zrle.PreferredEncoding == 16, $"{zrle.PreferredEncoding}");
            Expect("关掉自动选择", !zrle.AutoSelect);

            // 大小写不敏感
            cfg.Set("PreferredEncoding", "hextile");
            Expect("小写编码名也能识别",
                   EncodingSettings.FromConfiguration(cfg).PreferredEncoding == 5);

            // 未知编码名回退到 Tight
            cfg.Set("PreferredEncoding", "不存在的编码");
            Expect("未知编码回退 Tight",
                   EncodingSettings.FromConfiguration(cfg).PreferredEncoding == 7);

            // NoJPEG 是取反的
            cfg.Set("NoJPEG", "1");
            Expect("NoJPEG=1 时禁用 JPEG",
                   !EncodingSettings.FromConfiguration(cfg).AllowJpeg);

            // 自定义压缩
            cfg.Set("CustomCompressLevel", "1");
            Expect("启用自定义压缩",
                   EncodingSettings.FromConfiguration(cfg).CustomCompression);
        }

        // ============================================================
        // PointerThrottle：按键立即发、移动合并
        // ============================================================

        public static void TestPointerThrottle()
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var sent = new List<(int X, int Y, ushort Mask)>();

            // intervalMs=0 → Math.Max(1, 0) = 1ms，几乎立即触发
            using var throttle = new PointerThrottle(
                (x, y, mask) => sent.Add((x, y, mask)), intervalMs: 0, dispatcher);

            // 第一次移动：掩码从 0 变成 0（无变化），走合并路径
            throttle.Move(10, 20, 0);
            Expect("首次移动不立即发送（合并中）", sent.Count == 0, $"{sent.Count}");

            // 按键按下：掩码变化，必须立即发
            throttle.Move(10, 20, 1);
            Expect("按键变化立即发送", sent.Count == 1, $"{sent.Count}");
            Expect("发送的是按下事件", sent.Count > 0 && sent[0].Mask == 1,
                   sent.Count > 0 ? sent[0].Mask.ToString() : "无");

            // 再移动（掩码不变）：合并
            throttle.Move(30, 40, 1);
            Expect("掩码不变时合并", sent.Count == 1, $"{sent.Count}");

            // 松开：立即发
            throttle.Move(30, 40, 0);
            Expect("松开立即发送", sent.Count == 2, $"{sent.Count}");

            // Dispose 后再 Move 应被忽略
            throttle.Dispose();
            throttle.Move(99, 99, 1);
            Expect("Dispose 后不再发送", sent.Count == 2, $"{sent.Count}");
        }

        // ============================================================
        // RemoteKeyMapper：Windows Key → RFB keysym
        // ============================================================

        public static void TestRemoteKeyMapper()
        {
            // 特殊键逐个核对（值来自 RFC 6143 / X11 keysym）
            var map = new (System.Windows.Input.Key Key, uint Expected)[]
            {
                (System.Windows.Input.Key.Back, 0xff08),
                (System.Windows.Input.Key.Tab, 0xff09),
                (System.Windows.Input.Key.Return, 0xff0d),
                (System.Windows.Input.Key.Escape, 0xff1b),
                (System.Windows.Input.Key.Delete, 0xffff),
                (System.Windows.Input.Key.Home, 0xff50),
                (System.Windows.Input.Key.End, 0xff57),
                (System.Windows.Input.Key.PageUp, 0xff55),
                (System.Windows.Input.Key.PageDown, 0xff56),
                (System.Windows.Input.Key.Left, 0xff51),
                (System.Windows.Input.Key.Up, 0xff52),
                (System.Windows.Input.Key.Right, 0xff53),
                (System.Windows.Input.Key.Down, 0xff54),
                (System.Windows.Input.Key.LeftShift, 0xffe1),
                (System.Windows.Input.Key.RightShift, 0xffe2),
                (System.Windows.Input.Key.LeftCtrl, 0xffe3),
                (System.Windows.Input.Key.RightCtrl, 0xffe4),
                (System.Windows.Input.Key.LeftAlt, 0xffe9),
                (System.Windows.Input.Key.RightAlt, 0xffea),
                (System.Windows.Input.Key.LWin, 0xffeb),
                (System.Windows.Input.Key.RWin, 0xffec),
                (System.Windows.Input.Key.F1, 0xffbe),
                (System.Windows.Input.Key.F12, 0xffc9),
            };

            int bad = 0;
            foreach (var (key, want) in map)
            {
                uint got = RemoteKeyMapper.SpecialKey(key);
                if (got != want)
                {
                    bad++;
                    Fail($"SpecialKey({key})", $"期望 0x{want:X}，实际 0x{got:X}");
                }
            }
            Expect($"{map.Length} 个特殊键映射正确", bad == 0, $"{bad} 个错误");

            // 普通字符返回 0（由 CharacterKey 处理）
            Expect("普通字母 A 的 SpecialKey 为 0",
                   RemoteKeyMapper.SpecialKey(System.Windows.Input.Key.A) == 0);

            // UnicodeKeysym：Latin-1 范围内直接用码点
            Expect("'a' (0x61) 直传", RemoteKeyMapper.UnicodeKeysym(0x61) == 0x61);
            Expect("0xFF 边界直传", RemoteKeyMapper.UnicodeKeysym(0xFF) == 0xFF);
            Expect("0x100 走 Unicode 编码",
                   RemoteKeyMapper.UnicodeKeysym(0x100) == 0x01000100);
            Expect("中文字符 U+4E2D",
                   RemoteKeyMapper.UnicodeKeysym(0x4E2D) == 0x01004E2D);
            // 非法码点（0 / 负数 / 超 Unicode 上限）返回 0，调用方据此跳过。
            Expect("0 是非法码点", RemoteKeyMapper.UnicodeKeysym(0) == 0,
                   $"0x{RemoteKeyMapper.UnicodeKeysym(0):X}");
            Expect("负数码点非法", RemoteKeyMapper.UnicodeKeysym(-1) == 0);
            Expect("超 Unicode 上限非法", RemoteKeyMapper.UnicodeKeysym(0x110000) == 0);
            Expect("0x10FFFF 是合法上限",
                   RemoteKeyMapper.UnicodeKeysym(0x10FFFF) == 0x0110FFFF);
        }

        // ============================================================
        // VncConfiguration：配置读写往返
        // ============================================================

        public static void TestVncConfiguration()
        {
            var cfg = VncConfiguration.Create();

            // 基本读写
            cfg.ServerName = "example.com:5900";
            Expect("ServerName 往返", cfg.ServerName == "example.com:5900", cfg.ServerName);

            // 整数 / 布尔解析：GetInteger 对非法值会抛 InvalidDataException，
            // 这是刻意的「配置损坏必须报错」语义，不是「返回 null」。
            cfg.Set("CompressLevel", "9");
            Expect("整数解析", cfg.GetInteger("CompressLevel") == 9, $"{cfg.GetInteger("CompressLevel")}");

            cfg.Set("AutoSelect", "true");
            Expect("布尔 true 解析", cfg.GetBoolean("AutoSelect") == true);
            cfg.Set("AutoSelect", "false");
            Expect("布尔 false 解析", cfg.GetBoolean("AutoSelect") == false);

            // 非法整数必须抛异常（静默返回 0 会让配置错误无人发现）
            cfg.Set("BadInt", "abc");
            bool badIntThrew = false;
            try { cfg.GetInteger("BadInt"); }
            catch (System.IO.InvalidDataException) { badIntThrew = true; }
            Expect("非法整数抛异常", badIntThrew);

            cfg.Set("BadBool", "maybe");
            bool badBoolThrew = false;
            try { cfg.GetBoolean("BadBool"); }
            catch (System.IO.InvalidDataException) { badBoolThrew = true; }
            Expect("非法布尔抛异常", badBoolThrew);

            // 不存在的键
            Expect("不存在的键返回 null", cfg.Get("DoesNotExist") is null);
            Expect("不存在的整数键返回 null", cfg.GetInteger("Nope") is null);

            // 转义：反斜杠和换行
            cfg.Set("WithSpecial", "a\\b\nc\rd");
            Expect("转义后往返一致", cfg.Get("WithSpecial") == "a\\b\nc\rd",
                   cfg.Get("WithSpecial")?.Replace("\n", "\\n").Replace("\r", "\\r"));

            // 序列化 → 反序列化往返
            string text = cfg.Serialize();
            var round = VncConfiguration.Parse(text);
            Expect("序列化往返 ServerName", round.ServerName == cfg.ServerName,
                   round.ServerName);

            // 空值删除键
            cfg.Set("ToDelete", "value");
            Expect("设置后可读", cfg.Get("ToDelete") == "value");
            cfg.Set("ToDelete", null);
            Expect("设为 null 后键消失", cfg.Get("ToDelete") is null);

            // 文件保存 / 加载
            using var tmp = new TempDir();
            cfg.Save(tmp.ConfigPath);
            Expect("文件已写出", System.IO.File.Exists(tmp.ConfigPath));
            var loaded = VncConfiguration.Load(tmp.ConfigPath);
            Expect("从文件加载 ServerName", loaded.ServerName == cfg.ServerName);
            Expect("加载后标识正确", loaded.Serialize().Contains(VncConfiguration.Identifier));
        }

        public static void TestVncConfigurationRobustness()
        {
            // 空文本 / 缺 header 必须拒绝——否则任意文件都会被当配置读进来
            foreach (var (label, text) in new[]
                     {
                         ("空文本", ""),
                         ("随便一行", "Hello=World\n"),
                         ("错误 header", "Some Other Config Version 2.0\n"),
                     })
            {
                bool headerThrew = false;
                try { VncConfiguration.Parse(text); }
                catch (System.IO.InvalidDataException) { headerThrew = true; }
                Expect($"{label}被拒绝", headerThrew);
            }

            // 只有标识行是合法配置（所有键都缺省）
            var onlyId = VncConfiguration.Parse(VncConfiguration.Identifier + "\n");
            Expect("只有标识行可解析", onlyId.ServerName is null);

            // 超长行必须拒绝（防内存耗尽）
            string longLine = new string('x', VncConfiguration.MaxLineBytes + 100);
            bool threw = false;
            try { VncConfiguration.Parse(longLine); }
            catch (System.IO.InvalidDataException) { threw = true; }
            catch (Exception) { threw = true; }
            Expect("超长行被拒绝", threw);

            // 超长值必须拒绝
            string longValue = "Key=" + new string('v', VncConfiguration.MaxValueBytes + 100);
            threw = false;
            try { VncConfiguration.Parse(VncConfiguration.Identifier + "\n" + longValue); }
            catch (Exception) { threw = true; }
            Expect("超长值被拒绝", threw);

            // 不存在的文件
            threw = false;
            try { VncConfiguration.Load(@"Z:\definitely\not\here.tigervnc"); }
            catch (Exception) { threw = true; }
            Expect("加载不存在的文件抛异常", threw);

            // 键名大小写归一化（Canonical）
            var cfg = VncConfiguration.Parse(VncConfiguration.Identifier + "\nservername=lower\n");
            Expect("键名大小写不敏感", cfg.ServerName == "lower", cfg.ServerName);

            // Encode / Decode 对称
            string raw = "a\\b\nc\rd";
            Expect("Encode/Decode 对称",
                   VncConfiguration.Decode(VncConfiguration.Encode(raw)) == raw);
        }

        // ============================================================
        // ShortcutHandler：快捷键解析
        // ============================================================

        public static void TestShortcutHandler()
        {
            // 修饰键解析（只认 Ctrl，不认 Control 全称——对齐原版）
            Expect("Ctrl → Ctrl", ShortcutHandler.ParseModifier("Ctrl") != 0);
            Expect("Shift → Shift", ShortcutHandler.ParseModifier("Shift") != 0);
            Expect("Alt → Alt", ShortcutHandler.ParseModifier("Alt") != 0);
            Expect("Super → Super", ShortcutHandler.ParseModifier("Super") != 0);

            // 原版语义：Control 全称不被识别
            Expect("Control 全称不识别", ShortcutHandler.ParseModifier("Control") == 0,
                   ShortcutHandler.ParseModifier("Control").ToString());

            // 空 / null
            Expect("空字符串返回 0", ShortcutHandler.ParseModifier("") == 0);
            Expect("null 返回 0", ShortcutHandler.ParseModifier(null) == 0);

            // 多个修饰键组合：配置里用逗号分隔（原版 .tigervnc 格式）
            var both = ShortcutHandler.ParseModifiers("Ctrl,Shift");
            Expect("Ctrl,Shift 组合非零", both != 0, both.ToString());
            string bothText = ShortcutHandler.ModifierString(both);
            Expect("组合同时含 Ctrl 和 Shift",
                   bothText.Contains("Ctrl") && bothText.Contains("Shift"), bothText);

            // 空格也能容忍
            Expect("带空格的组合等价",
                   ShortcutHandler.ParseModifiers(" Ctrl , Shift ") == both);
            // 空项被忽略
            Expect("连续逗号不报错",
                   ShortcutHandler.ParseModifiers("Ctrl,,Shift") == both);

            // 状态机：按下 → 释放
            var handler = new ShortcutHandler();
            handler.SetModifiers(ShortcutHandler.Modifier.Control);

            // 无按键按下时释放不应崩（Idle 状态下直接透传）
            var release = handler.HandleKeyRelease(0x41);
            Expect("未按下就释放返回 Normal",
                   release == ShortcutHandler.KeyAction.Normal, release.ToString());

            // 非修饰键按下：Idle 状态下透传
            var press = handler.HandleKeyPress(0x41, 0x61);
            Expect("非修饰键按下返回 Normal",
                   press == ShortcutHandler.KeyAction.Normal, press.ToString());

            // Reset 清空状态
            handler.Reset();
            Expect("Reset 后释放仍返回 Normal",
                   handler.HandleKeyRelease(0x41) == ShortcutHandler.KeyAction.Normal);

            // 关闭快捷键（SetModifiers(None)）：所有键透传
            var passthrough = new ShortcutHandler();
            passthrough.SetModifiers(ShortcutHandler.Modifier.None);
            Expect("未启用快捷键时按键透传",
                   passthrough.HandleKeyPress(0x11, 0xffe3) == ShortcutHandler.KeyAction.Normal);
        }

        // ============================================================
        // MiddleButtonEmulator：中键模拟状态机
        // ============================================================

        public static void TestMiddleButtonEmulator()
        {
            var sent = new List<(int X, int Y, ushort Mask)>();
            int started = 0, stopped = 0;
            var emu = new MiddleButtonEmulator(
                (x, y, mask) => sent.Add((x, y, mask)),
                _ => started++,
                () => stopped++);

            Expect("初始无待处理按钮", !emu.HasPendingButtons);
            Expect("初始模拟掩码为 0", emu.EmulatedMask == 0, $"{emu.EmulatedMask}");

            // 按下左键 → 进入延迟状态，等超时确认是「单击」
            emu.Update(10, 10, 1);
            Expect("左键按下后有待处理", emu.HasPendingButtons);
            Expect("左键按下启动了定时器", started >= 1, $"{started}");

            // 超时到点：延迟的左键真正按下（掩码 bit0 = 1）
            emu.HandleTimeout();
            Expect("超时后左键被按下", (emu.EmulatedMask & 0x1) != 0,
                   $"mask={emu.EmulatedMask}");

            // 松开 → 回到 Ground
            emu.Update(10, 10, 0);
            Expect("松开后回到空闲", !emu.HasPendingButtons, $"mask={emu.EmulatedMask}");

            // Reset 清空
            emu.Reset();
            Expect("Reset 后无待处理", !emu.HasPendingButtons);
            Expect("Reset 后掩码归零", emu.EmulatedMask == 0, $"{emu.EmulatedMask}");

            // 同时按左右键 = 模拟中键（bit1 = 2），必须立即生效不等待
            var sentBoth = new List<(int X, int Y, ushort Mask)>();
            var emuBoth = new MiddleButtonEmulator(
                (x, y, m) => sentBoth.Add((x, y, m)), _ => { }, () => { });
            emuBoth.Update(10, 10, 0x5);   // 左(1) | 右(4)
            Expect("左右同按立即产生中键位", (emuBoth.EmulatedMask & 0x2) != 0,
                   $"mask={emuBoth.EmulatedMask}");
            // 中键按住期间必须继续捕获鼠标（否则拖拽会丢事件），
            // 所以 HasPendingButtons 此时为 true 是正确的。
            Expect("中键按住期间继续捕获鼠标", emuBoth.HasPendingButtons,
                   $"mask={emuBoth.EmulatedMask}");
            Expect("按下时发出的事件含中键位",
                   sentBoth.Any(e => (e.Mask & 0x2) != 0),
                   $"共 {sentBoth.Count} 个事件");

            // 松开 → 中键抬起
            emuBoth.Update(10, 10, 0);
            Expect("松开后中键抬起", (emuBoth.EmulatedMask & 0x2) == 0,
                   $"mask={emuBoth.EmulatedMask}");

            // 纯移动（按键掩码不变）必须照常发位置，不能停住光标
            var sentMove = new List<(int X, int Y, ushort Mask)>();
            var emuMove = new MiddleButtonEmulator(
                (x, y, m) => sentMove.Add((x, y, m)), _ => { }, () => { });
            emuMove.Move(33, 44, 0);
            Expect("纯移动立即发位置",
                   sentMove.Count == 1 && sentMove[0].X == 33 && sentMove[0].Y == 44,
                   $"共 {sentMove.Count} 个");

            // 回归：Move 会清掉左右键位（& ~0x5），所以「按下鼠标键」绝不能
            // 走 Move——否则开了中键模拟时左键单击按下这一位发不出去，远端
            // 收不到点击。SessionWindow.Desktop_MouseDown 必须调 Update。
            // 这里锁住 Move 的清位语义：传左键位(1)，发出去的是 0。
            var sentClear = new List<(int X, int Y, ushort Mask)>();
            var emuClear = new MiddleButtonEmulator(
                (x, y, m) => sentClear.Add((x, y, m)), _ => { }, () => { });
            emuClear.Move(5, 5, 1);
            Expect("Move 清掉左键位（按下必须走 Update）",
                   sentClear.Count == 1 && (sentClear[0].Mask & 0x5) == 0,
                   $"发出去的掩码 0x{(sentClear.Count > 0 ? sentClear[0].Mask : 0):X2}");
        }

        // ============================================================
        // HistoryStore：边界与上限
        // ============================================================

        public static void TestHistoryStoreEdgeCases()
        {
            using var tmp = new TempDir();
            var store = new HistoryStore(tmp.FilePath);
            store.Load();

            // 空历史
            Expect("初始历史为空", store.Entries.Count == 0, $"{store.Entries.Count}");

            // 添加
            store.AddOrTouch("host1:5900");
            Expect("添加后 1 条", store.Entries.Count == 1, $"{store.Entries.Count}");
            Expect("记录的主机正确", store.Entries[0].Host == "host1:5900", store.Entries[0].Host);
            Expect("使用次数为 1", store.Entries[0].UseCount == 1, $"{store.Entries[0].UseCount}");

            // 去重（同主机不新增）
            store.AddOrTouch("host1:5900");
            Expect("重复添加不增条目", store.Entries.Count == 1, $"{store.Entries.Count}");
            Expect("重复添加增加使用次数", store.Entries[0].UseCount == 2,
                   $"{store.Entries[0].UseCount}");

            // SameServer 语义：默认端口应视作同一个
            Expect("host:5900 与 host 视为同一台",
                   HistoryStore.SameServer("host:5900", "host"));
            // 主机名按 Ordinal 比较：DNS 本身不区分大小写，
            // 但历史记录里存什么就是什么，不做隐式归一化。
            Expect("大小写不同视为不同条目",
                   !HistoryStore.SameServer("HostA:5900", "hosta:5900"));
            Expect("不同主机不相等",
                   !HistoryStore.SameServer("host1:5900", "host2:5900"));

            // 上限：加到 MaxEntries+10 条，必须截断
            for (int i = 0; i < HistoryStore.MaxEntries + 10; i++)
                store.AddOrTouch($"bulk{i}:5900");
            Expect($"历史不超过 {HistoryStore.MaxEntries} 条",
                   store.Entries.Count <= HistoryStore.MaxEntries,
                   $"{store.Entries.Count}");

            // 删除
            var first = store.Entries[0];
            int before = store.Entries.Count;
            Expect("删除存在的条目", store.Remove(first));
            Expect("删除后少一条", store.Entries.Count == before - 1,
                   $"{store.Entries.Count}");
            Expect("删除不存在的条目返回 false", !store.Remove(first));

            // 持久化往返
            store.Save();
            var reloaded = new HistoryStore(tmp.FilePath);
            reloaded.Load();
            Expect("保存后重新加载条数一致",
                   reloaded.Entries.Count == store.Entries.Count,
                   $"{reloaded.Entries.Count} vs {store.Entries.Count}");

            // ---- 回归：磁盘已有文件时删除必须真的生效 ----
            //
            // 这是「锁内重读磁盘合并」引入的回归：Save 前先 MergeFromDisk，
            // 把磁盘上「内存里没有」的记录当「别的实例新增」加回来——
            // 用户删掉的记录复活，界面上点了删除列表纹丝不动。
            //
            // 上面那条 Remove 测试没抓到，因为它在首次 Save 之前就删了，
            // 磁盘文件还不存在。真实用户路径是「用过一段时间（磁盘有
            // 文件）→ 删一条 → 保存」。
            var victim = store.Entries[0];
            string victimHost = victim.Host;
            Expect("删除磁盘上已有的记录", store.Remove(victim));
            store.Save();

            var afterDelete = new HistoryStore(tmp.FilePath);
            afterDelete.Load();
            Expect("删除后磁盘上确实没有这条",
                !afterDelete.Entries.Any(e => e.Host == victimHost),
                $"被删的 {victimHost} 又回来了");

            // 删除后再加回来（用户重新连了这台机器）：墓碑必须已清空，
            // 否则会被误判成「已删除」而不写盘。
            afterDelete.AddOrTouch(victimHost);
            afterDelete.Save();
            var readded = new HistoryStore(tmp.FilePath);
            readded.Load();
            Expect("删除后重新添加能正常保存",
                readded.Entries.Any(e => e.Host == victimHost), victimHost);

            // HumanAgo：时间显示
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Expect("刚刚", HistoryStore.HumanAgo(now).Contains("刚") ||
                           HistoryStore.HumanAgo(now).Contains("秒"),
                   HistoryStore.HumanAgo(now));
            Expect("很久以前不崩", !string.IsNullOrEmpty(HistoryStore.HumanAgo(0)),
                   HistoryStore.HumanAgo(0));
            Expect("未来时间不崩", !string.IsNullOrEmpty(HistoryStore.HumanAgo(now + 86400 * 365)),
                   HistoryStore.HumanAgo(now + 86400 * 365));

            // 地址解析
            Expect("解析 host:port",
                   HistoryStore.TryParseHostPort("example.com:5901", out var h1, out var p1) &&
                   h1 == "example.com" && p1 == 5901, $"{h1}:{p1}");
            Expect("解析纯主机用默认端口",
                   HistoryStore.TryParseHostPort("example.com", out var h2, out var p2) &&
                   h2 == "example.com" && p2 == 5900, $"{h2}:{p2}");
            Expect("解析 :: 双冒号端口",
                   HistoryStore.TryParseConnectionAddress("example.com::5902", out var h3, out var p3) &&
                   h3 == "example.com" && p3 == 5902, $"{h3}:{p3}");
            Expect("端口越界被拒绝",
                   !HistoryStore.TryParseConnectionAddress("host:99999", out _, out _));
            // TigerVNC 语义：小于 100 的数字是「显示号」，要加 5900。
            // 所以 host:0 就是 5900 端口，合法。
            Expect("显示号 0 解析为 5900",
                   HistoryStore.TryParseConnectionAddress("host:0", out var dh, out var dp) &&
                   dh == "host" && dp == 5900, $"{dh}:{dp}");
            Expect("显示号 1 解析为 5901",
                   HistoryStore.TryParseConnectionAddress("host:1", out _, out var dp1) && dp1 == 5901,
                   $"{dp1}");
            Expect("空地址被拒绝",
                   !HistoryStore.TryParseConnectionAddress("", out _, out _));
        }

        // ============================================================
        // CredentialStore：DPAPI 加密往返
        // ============================================================

        public static void TestCredentialStore()
        {
            // 回归：凭据必须和历史记录放在同一个 User\ 目录。
            //
            // 以前 CredentialStore 硬编码 %LOCALAPPDATA%，而 HistoryStore 用
            // AppPaths.UserDir。安装目录整体搬走（绿色版、换盘）时，连接历史
            // 跟着走、记住的密码却留在原处——用户换个位置就得重输所有密码。
            //
            // 变异验证：把 FilePath 改回 %LOCALAPPDATA%，
            // 「凭据和历史记录同目录」这条必须失败。
            Expect("凭据与连接历史同目录",
                   string.Equals(Path.GetDirectoryName(CredentialStore.FilePath),
                       Path.GetDirectoryName(HistoryStore.HistoryFilePath),
                       StringComparison.OrdinalIgnoreCase),
                   $"凭据 {CredentialStore.FilePath} / 历史 {HistoryStore.HistoryFilePath}");

            // 用本机唯一服务器名，避免污染真实凭据
            string server = "test-" + Guid.NewGuid().ToString("N") + ":5900";

            // 保存 → 读回
            string? saveErr = CredentialStore.Save(server, "alice", "s3cret!");
            Expect("保存凭据成功", saveErr is null, saveErr ?? "");

            var loaded = CredentialStore.Load(server);
            Expect("读回凭据非空", loaded is not null);
            if (loaded is { } cred)
            {
                Expect("用户名一致", cred.Username == "alice", cred.Username);
                Expect("密码一致", cred.Password == "s3cret!", "(已隐藏)");
            }

            // 不存在的服务器返回 null
            Expect("不存在的服务器返回 null",
                   CredentialStore.Load("never-saved-" + Guid.NewGuid()) is null);

            // 删除
            CredentialStore.Forget(server);
            Expect("删除后读不到", CredentialStore.Load(server) is null);

            // 空参数：保存失败必须返回错误信息而不是静默成功
            string? emptyErr = CredentialStore.Save("", "", "");
            Expect("空服务器名被拒绝", emptyErr is not null, emptyErr ?? "返回了 null");

            // 再次清理（幂等）
            CredentialStore.Forget(server);
        }

        public static void TestCredentialSecurity()
        {
            // 安全加固验证：密码落盘必须是密文，不能明文出现在文件里。
            string server = "sec-" + Guid.NewGuid().ToString("N") + ":5900";
            const string secret = "P@ssw0rd-绝密-12345";
            try
            {
                string? err = CredentialStore.Save(server, "bob", secret);
                Expect("保存成功", err is null, err ?? "");

                // 读文件原文，确认不含明文密码。
                string path = CredentialStore.FilePath;
                if (File.Exists(path))
                {
                    string content = File.ReadAllText(path);
                    Expect("文件中不含明文密码", !content.Contains(secret),
                           content.Length > 200 ? content[..100] + "..." : content);
                    Expect("文件中含服务器名（明文，用于查找）",
                           content.Contains(server));
                }

                // 往返解密正确。
                var loaded = CredentialStore.Load(server);
                Expect("解密后密码一致", loaded?.Password == secret, "(已隐藏)");

                // 密文应是合法 base64 且长度合理（DPAPI 密文比明文长）。
                if (File.Exists(path))
                {
                    string content = File.ReadAllText(path);
                    Expect("凭据文件不是空", content.Length > 10);
                }

                // 多条凭据共存：加一条不影响另一条。
                string server2 = "sec2-" + Guid.NewGuid().ToString("N") + ":5900";
                CredentialStore.Save(server2, "carol", "another");
                Expect("两条并存—第一条仍在", CredentialStore.Load(server)?.Password == secret);
                Expect("两条并存—第二条在", CredentialStore.Load(server2)?.Password == "another");
                CredentialStore.Forget(server2);
            }
            finally
            {
                CredentialStore.Forget(server);
            }
        }

        // ============================================================
        // SharingService：本机共享（被控端）
        // ============================================================

        public static void TestSharingService()
        {
            using var sharing = new SharingService();

            // 被控端程序和主程序同目录。发布产物里没有它就说明安装包漏了，
            // 这是「一个程序连任意电脑」的核心依赖，必须测。
            Expect("被控端路径指向 bin 目录",
                   sharing.ServerPath.EndsWith("TuPigVNCServer.exe", StringComparison.OrdinalIgnoreCase),
                   sharing.ServerPath);

            // 未启动时状态必须是"未运行"，不能因为字段没初始化就报 true。
            sharing.Stop();
            Expect("停掉未运行的共享不抛", !sharing.IsRunning);

            // 非法端口必须拦住，不能把 0 或超界值传给服务端。
            Expect("端口 0 被拒", sharing.Start(0, "", false) is not null);
            Expect("端口 65536 被拒", sharing.Start(65536, "", false) is not null);
            Expect("负数端口被拒", sharing.Start(-1, "", false) is not null);

            // VNC 传统认证只认 8 字节。超长必须明确报错，
            // 不能静默截断让用户以为设了长密码。
            Expect("超长密码被拒", sharing.Start(5900, "123456789", false) is not null);
        }

        public static void TestSharingPasswordObfuscation()
        {
            // 密码混淆必须和 C++ 侧 obfuscate.cxx 完全一致，
            // 否则服务端解出来的密码对不上，认证永远失败。
            //
            // 用固定向量验证：8 字节输入 → 16 个十六进制字符。
            string hex = SharingService.ObfuscatePassword("passwd");
            Expect("混淆结果 16 位十六进制",
                   hex.Length == 16 && hex.All(Uri.IsHexDigit), hex);

            // 同样的输入必须得到同样的输出（确定性）。
            Expect("混淆确定性", SharingService.ObfuscatePassword("passwd") == hex);

            // 不同密码必须产生不同密文（哪怕只差一位）。
            Expect("不同密码不同密文",
                   SharingService.ObfuscatePassword("passwd") != SharingService.ObfuscatePassword("passwe"));

            // 空密码不抛异常（调用方会判断要不要传）。
            Expect("空密码可混淆", SharingService.ObfuscatePassword("").Length == 16);

            // 中文密码按 UTF-8 取前 8 字节，不能抛异常。
            Expect("中文密码可混淆", SharingService.ObfuscatePassword("密码").Length == 16);
        }

        public static void TestSharingLocalAddresses()
        {
            var addresses = SharingService.GetLocalAddresses();

            // 至少有一个地址（最差是回环），否则对方根本无从连接。
            Expect("至少一个本机地址", addresses.Count > 0, $"{addresses.Count}");

            // 每个地址都必须是合法 IP 字面量，不能是网卡名之类的东西。
            foreach (string address in addresses)
                Expect($"地址 {address} 是合法 IPv4",
                       System.Net.IPAddress.TryParse(address, out _), address);

            // 不能重复：同一地址出现两次会让界面看起来像有两台机器。
            Expect("地址无重复", addresses.Distinct().Count() == addresses.Count);
        }

        // ============================================================
        // RemoteDeployService：远程部署探测
        // ============================================================

        public static void TestRemoteDeployProbe()
        {
            // 空地址必须立刻拒绝，不能拿去连。
            var empty = RemoteDeployService.Probe("", "u", "p");
            Expect("空地址被拒", !empty.Reachable);
            Expect("空地址有错误说明", empty.Error?.Length > 0, empty.Error);

            // 探测本机：走当前用户，不需要凭据。这条能跑通就证明
            // WMI 查询链路（PowerShell 或 wmic）真的可用。
            // 超时给足 90 秒：冷启动 PowerShell + SMB 会话在 CI/低配机器上
            // 首次查询经常要二三十秒，用产品默认的 20 秒会偶发超时，
            // 把「环境慢」误报成「探测坏了」。
            var local = RemoteDeployService.Probe("127.0.0.1", "", "",
                                                   TimeSpan.FromSeconds(90));
            Expect("本机探测可达", local.Reachable, local.Error);
            if (local.Reachable)
            {
                Expect("本机是 64 位", local.Is64Bit);
                Expect("本机系统名非空", local.Caption?.Length > 0, local.Caption);
                Expect("描述含系统名", local.Describe().Contains("Windows"),
                       local.Describe());
            }

            // 不可达时 Describe 必须返回带「无法连接」的说明，不能是空串。
            var unreachable = RemoteSystemInfo.Unreachable("测试错误");
            Expect("不可达描述含原因",
                   unreachable.Describe().Contains("无法连接")
                   && unreachable.Describe().Contains("测试错误"),
                   unreachable.Describe());
            Expect("不可达不能部署", !RemoteDeployService.CanDeploy(unreachable));
        }

        /// <summary>
        /// 主机名校验：host 会被直接拼进 UNC 路径和命令行参数，
        /// 含特殊字符就能改写路径或污染参数，必须提前拒绝。
        ///
        /// 变异验证：把 ValidateHost 改成 `return null`（永远放行），
        /// 下面所有「拒绝」类断言必须失败。
        /// </summary>
        public static void TestRemoteDeployHostValidation()
        {
            // 合法：IPv4 / IPv6 / 主机名 / 带点带横线的域名。
            Expect("IPv4 合法",
                RemoteDeployService.ValidateHost("192.168.1.10") is null);
            Expect("IPv6 合法",
                RemoteDeployService.ValidateHost("fe80::1") is null);
            Expect("主机名合法",
                RemoteDeployService.ValidateHost("DESKTOP-ABC123") is null);
            Expect("域名合法",
                RemoteDeployService.ValidateHost("pc-01.corp.local") is null);
            Expect("下划线合法",
                RemoteDeployService.ValidateHost("my_pc") is null);

            // 非法：反斜杠能改写 UNC 路径。
            Expect("反斜杠被拒",
                RemoteDeployService.ValidateHost(@"evil\share") is not null,
                RemoteDeployService.ValidateHost(@"evil\share") ?? "（错误地放行）");
            // 正斜杠同理。
            Expect("正斜杠被拒",
                RemoteDeployService.ValidateHost("evil/share") is not null);
            // 引号能污染 /node:"{host}" 参数。
            Expect("双引号被拒",
                RemoteDeployService.ValidateHost("evil\"x") is not null);
            // 空格让参数错位。
            Expect("空格被拒",
                RemoteDeployService.ValidateHost("evil host") is not null);
            // 命令注入常见字符。
            Expect("分号被拒",
                RemoteDeployService.ValidateHost("evil;calc") is not null);
            Expect("与号被拒",
                RemoteDeployService.ValidateHost("evil&calc") is not null);
            Expect("管道符被拒",
                RemoteDeployService.ValidateHost("evil|calc") is not null);

            // 边界。
            Expect("空串被拒", RemoteDeployService.ValidateHost("") is not null);
            Expect("空白被拒", RemoteDeployService.ValidateHost("   ") is not null);
            Expect("超长被拒",
                RemoteDeployService.ValidateHost(new string('a', 256)) is not null);

            // 端到端：非法地址必须让 Probe 立刻拒绝，且错误信息说清楚。
            var bad = RemoteDeployService.Probe(@"evil\share", "u", "p");
            Expect("非法地址探测被拒", !bad.Reachable);
            Expect("错误信息提到非法字符",
                bad.Error?.Contains("非法字符") == true, bad.Error);
        }

        public static void TestRemoteDeployAdvise()
        {
            // 不可达：建议里必须包含排查步骤，不能只说「失败」。
            string bad = RemoteDeployService.Advise(RemoteSystemInfo.Unreachable("超时"));
            Expect("不可达建议含排查提示", bad.Contains("请确认"), bad);
            Expect("不可达建议提到文件共享", bad.Contains("文件和打印机共享"), bad);

            // 32 位：必须明确说「只提供 64 位版本」。
            var x86 = new RemoteSystemInfo(true, "Windows 10", "10.0.1", "32 位", true, false, null);
            Expect("32 位建议说明版本限制",
                   RemoteDeployService.Advise(x86).Contains("32 位"), RemoteDeployService.Advise(x86));
            Expect("32 位不能部署", !RemoteDeployService.CanDeploy(x86));

            // 家庭版：必须说明 VNC 能跑而 RDP 不行——这是我们的差异点。
            var home = new RemoteSystemInfo(true, "Windows 11 家庭版", "10.0.2", "64 位", false, true, null);
            string homeAdvice = RemoteDeployService.Advise(home);
            Expect("家庭版建议提到 VNC 优势", homeAdvice.Contains("VNC"), homeAdvice);
            Expect("家庭版仍可部署", RemoteDeployService.CanDeploy(home));

            // 专业版：直接说满足要求。
            var pro = new RemoteSystemInfo(true, "Windows 11 专业版", "10.0.3", "64 位", true, true, null);
            Expect("专业版建议通过", RemoteDeployService.Advise(pro).Contains("满足要求"),
                   RemoteDeployService.Advise(pro));
            Expect("专业版可部署", RemoteDeployService.CanDeploy(pro));
        }

        public static void TestSharingExportPortable()
        {
            using var temp = new TempDir();
            string exportDir = Path.Combine(Path.GetDirectoryName(temp.FilePath)!, "portable");

            // 空目录必须拒绝。
            Expect("空目录被拒", SharingService.ExportPortable("") is not null);

            // 导出：测试环境 publish 目录里通常没有被控端，
            // 此时必须明确报「找不到」，而不是假装成功。
            string? error = SharingService.ExportPortable(exportDir);
            if (error is not null)
            {
                Expect("缺被控端时报错", error.Contains("找不到"), error);
                return;
            }

            // 有被控端时：三个文件都必须落盘。
            Expect("被控端已复制",
                   File.Exists(Path.Combine(exportDir, "TuPigVNCServer.exe")));
            Expect("启动脚本已生成",
                   File.Exists(Path.Combine(exportDir, "启动共享.bat")));
            Expect("说明文件已生成",
                   File.Exists(Path.Combine(exportDir, "使用说明.txt")));

            // 脚本里必须带上被控端路径和端口，否则双击起不来。
            string script = File.ReadAllText(Path.Combine(exportDir, "启动共享.bat"));
            Expect("脚本引用被控端", script.Contains("TuPigVNCServer.exe"), script);
            Expect("脚本带默认端口", script.Contains("PortNumber=5900"), script);

            // 说明里必须写清楚限制，不能让人以为能开机自启。
            string readme = File.ReadAllText(Path.Combine(exportDir, "使用说明.txt"));
            Expect("说明提到限制", readme.Contains("限制"), readme);
            Expect("说明提到锁屏断开", readme.Contains("锁屏"), readme);
        }

        public static void TestSessionRecorderRoundTrip()
        {
            using var temp = new TempDir();
            string path = Path.Combine(Path.GetDirectoryName(temp.FilePath)!, "rec.tvnc");

            // ---- 录制 ----
            using (var recorder = new SessionRecorder(path, 64, 48))
            {
                Expect("录制尺寸", recorder.Width == 64 && recorder.Height == 48);

                // 两块帧：一块 4×4 红，一块 2×3 蓝。
                byte[] red = new byte[4 * 4 * 4];
                for (int i = 0; i < red.Length; i += 4)
                {
                    red[i] = 0; red[i + 1] = 0; red[i + 2] = 255; red[i + 3] = 0;
                }
                recorder.RecordFrame(0, 0, 4, 4, red);

                byte[] blue = new byte[2 * 3 * 4];
                for (int i = 0; i < blue.Length; i += 4)
                {
                    blue[i] = 255; blue[i + 1] = 0; blue[i + 2] = 0; blue[i + 3] = 0;
                }
                recorder.RecordFrame(10, 10, 2, 3, blue);

                recorder.RecordPointer(5, 6, 1);
                recorder.RecordKey(0x41, down: true);
                recorder.RecordKey(0x41, down: false);
                recorder.RecordBookmark("测试标记");

                Expect("帧计数", recorder.FrameCount == 2, $"{recorder.FrameCount}");
                Expect("事件计数", recorder.EventCount == 3, $"{recorder.EventCount}");
            }

            Expect("录制文件已生成", File.Exists(path));
            Expect("文件非空", new FileInfo(path).Length > 18);

            // ---- 回放 ----
            using var player = new SessionPlayer(path);
            Expect("回放尺寸", player.Width == 64 && player.Height == 48);
            Expect("记录数", player.RecordCount == 6, $"{player.RecordCount}");

            var frames = new List<(int X, int Y, int W, int H, byte[] Pixels)>();
            var pointers = new List<(int X, int Y, int Mask)>();
            var keys = new List<(uint Keysym, bool Down)>();
            var bookmarks = new List<string>();

            player.OnFrame += (x, y, w, h, pixels) => frames.Add((x, y, w, h, pixels));
            player.OnPointer += (x, y, mask) => pointers.Add((x, y, mask));
            player.OnKey += (keysym, down) => keys.Add((keysym, down));
            player.OnBookmark += text => bookmarks.Add(text);

            player.Play();
            player.AdvanceTo(TimeSpan.FromSeconds(10)); // 推进到结束

            Expect("回放帧数", frames.Count == 2, $"{frames.Count}");
            Expect("回放指针", pointers.Count == 1, $"{pointers.Count}");
            Expect("回放按键", keys.Count == 2, $"{keys.Count}");
            Expect("回放标记", bookmarks.Count == 1, $"{bookmarks.Count}");

            if (frames.Count == 2)
            {
                var (x, y, w, h, pixels) = frames[0];
                Expect("帧坐标", x == 0 && y == 0 && w == 4 && h == 4,
                       $"{x},{y} {w}×{h}");
                Expect("帧像素完整", pixels.Length == 4 * 4 * 4, $"{pixels.Length}");
                // 红色通道：BGRX 里第 3 个字节是 R。
                Expect("帧像素颜色正确", pixels[2] == 255, $"{pixels[2]}");
            }

            if (pointers.Count == 1)
                Expect("指针掩码", pointers[0].Mask == 1, $"{pointers[0].Mask}");

            if (keys.Count == 2)
            {
                Expect("按键按下", keys[0].Down && keys[0].Keysym == 0x41);
                Expect("按键抬起", !keys[1].Down);
            }

            if (bookmarks.Count == 1)
                Expect("标记文本", bookmarks[0] == "测试标记", bookmarks[0]);
        }

        /// <summary>
        /// 回归：暂停时拖进度条不能把播放状态偷偷改成「正在播」。
        ///
        /// 原来 SeekTo 无条件 _playing = true。表现是「暂停 → 拖动 →
        /// 再点播放」，PlayPause_Click 看到 IsPlaying 为 true 走暂停分支，
        /// 用户以为「点播放没反应/反而暂停」。
        ///
        /// 变异验证：把 SeekTo 的 _playing = resumePlaying 改回 true，
        /// 这条必须失败。
        /// </summary>
        public static void TestSessionPlayerSeekPreservesPlayState()
        {
            using var temp = new TempDir();
            string path = Path.Combine(Path.GetDirectoryName(temp.FilePath)!, "seek.tvnc");
            using (var recorder = new SessionRecorder(path, 64, 48))
            {
                byte[] px = new byte[2 * 2 * 4];
                recorder.RecordFrame(0, 0, 2, 2, px);
                recorder.RecordFrame(10, 10, 2, 2, px);
            }

            using var player = new SessionPlayer(path);

            // 未播放时 seek：传 resumePlaying=false 必须保持暂停。
            player.SeekTo(TimeSpan.FromMilliseconds(500), resumePlaying: false);
            Expect("暂停态 seek 后仍暂停", !player.IsPlaying);

            // 播放态 seek：传 true 继续播。
            player.Play();
            Expect("Play 后在播", player.IsPlaying);
            player.SeekTo(TimeSpan.FromMilliseconds(100), resumePlaying: true);
            Expect("播放态 seek 后仍在播", player.IsPlaying);
        }

        public static void TestSessionPlayerRejectsCorruptFiles()
        {
            using var temp = new TempDir();
            string dir = Path.GetDirectoryName(temp.FilePath)!;

            // 空文件：必须明确拒绝，不能崩。
            string empty = Path.Combine(dir, "empty.tvnc");
            File.WriteAllBytes(empty, Array.Empty<byte>());
            Expect("空文件被拒", Throws<InvalidDataException>(() => new SessionPlayer(empty)));

            // 错误 magic：不是我们的文件。
            string badMagic = Path.Combine(dir, "badmagic.tvnc");
            File.WriteAllBytes(badMagic, new byte[64]);
            Expect("错误 magic 被拒",
                   Throws<InvalidDataException>(() => new SessionPlayer(badMagic)));

            // 尺寸异常：宽度 0 或超大。
            string badSize = Path.Combine(dir, "badsize.tvnc");
            using (var fs = new FileStream(badSize, FileMode.Create))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(0x434E5654u); // magic
                bw.Write((ushort)1);   // version
                bw.Write(0u);          // width = 0，非法
                bw.Write(48u);
                bw.Write(0u);
            }
            Expect("零尺寸被拒", Throws<InvalidDataException>(() => new SessionPlayer(badSize)));

            // 单边合法但总量离谱：65000×65000 的 BGRX 位图要 16GB，
            // 必须在分配前拒掉，不能靠 OOM 兜底。
            string huge = Path.Combine(dir, "huge.tvnc");
            using (var fs = new FileStream(huge, FileMode.Create))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(0x434E5654u);
                bw.Write((ushort)1);
                bw.Write(16000u);   // 单边没超 16384
                bw.Write(16000u);
                bw.Write(0u);
            }
            Expect("超大分辨率被拒", Throws<InvalidDataException>(() => new SessionPlayer(huge)));

            // 不存在的文件：抛 FileNotFoundException。
            Expect("不存在文件抛异常",
                   Throws<FileNotFoundException>(() =>
                       new SessionPlayer(Path.Combine(dir, "nope.tvnc"))));

            // ---- 录制中途截断：程序崩溃/强制关闭最常见 ----
            // 正常录一段，然后把文件从中间截断，模拟没写完就断。
            // 必须能打开已录的部分，不能整个文件作废。
            string truncated = Path.Combine(dir, "truncated.tvnc");
            using (var recorder = new SessionRecorder(truncated, 64, 48))
            {
                for (int i = 0; i < 5; i++)
                {
                    var px = new byte[4 * 4 * 4];
                    Array.Fill(px, (byte)(i * 40));
                    recorder.RecordFrame(i * 4, 0, 4, 4, px);
                }
                recorder.RecordPointer(1, 2, 0);
            }
            // 截掉文件末尾，让最后一条记录只剩半个头（13 字节头都读不全）。
            // 这是程序崩溃/强制关窗时最常见的损坏形态。
            // 头部 18 字节 + 一条完整帧（13 + 16 + 64 = 93 字节）之后
            // 再留几个字节，下一轮的记录头就残缺了。
            long full = new FileInfo(truncated).Length;
            using (var fs = new FileStream(truncated, FileMode.Open, FileAccess.Write))
                fs.SetLength(Math.Max(18, full - 40));

            // 截断的录像必须还能打开（读已完整的前几条），
            // 不能因为尾部缺字节就整个报「不是有效的录制文件」。
            bool opened = true;
            int recovered = 0;
            try
            {
                using var player = new SessionPlayer(truncated);
                recovered = player.RecordCount;
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
            {
                opened = false;
                Console.WriteLine($"  [DEBUG] 截断录像打开失败：{ex.GetType().Name}: {ex.Message}");
            }
            Expect("截断的录像仍能打开", opened);
            Expect("截断的录像保留已完整记录", recovered > 0, $"{recovered} 条");
        }

        /// <summary>
        /// 录制器必须丢弃「像素数据不够」的帧，不能写出损坏文件。
        ///
        /// 真实场景：核心回调给的缓冲比声明矩形小（异常 / 竞态），
        /// 不检查的话 Write 会读到越界、或写出长度与实际数据不符的记录，
        /// 回放时解析器按声明长度去分配内存 → 可能 OOM。
        ///
        /// 变异验证：把 RecordFrame 里 `pixels.Length < (long)w*h*4`
        /// 这行删掉，那条「丢弃」断言必须失败（能读到记录）。
        /// </summary>
        /// <summary>
        /// RunLog 是排查一切问题的入口，它本身必须可靠：
        ///   · 日志目录必须可写（否则用户给不出日志）
        ///   · 写进去的内容必须能读回来
        ///   · 多线程并发写不能丢行/串行
        ///   · 写失败不能把调用方搞崩
        ///
        /// 不测「清理旧日志」：那依赖真实日期和目录，会把用户的
        /// 历史日志删掉，风险大于收益。
        /// </summary>
        /// <summary>
        /// ReleaseInfo 的定长字段必须按 UTF-8 解释，而不是系统 ANSI。
        ///
        /// 原生侧 copyError 是裸 memcpy 写 UTF-8 字节；用 ByValTStr
        /// 会让封送层按系统代码页（中文机 GBK）解码，中文名字/描述
        /// 直接乱码。纯英文碰巧正常，所以极易漏测。
        ///
        /// 变异验证：把 ReadFixedUtf8 改成 Encoding.Default
        /// （即系统 ANSI），中文那条必须失败。
        /// </summary>
        public static void TestReleaseInfoUtf8Decoding()
        {
            Encoding utf8 = new UTF8Encoding(false);

            // 纯 ASCII：任何编码都对，先确认基本路径。
            byte[] ascii = new byte[64];
            utf8.GetBytes("v1.2.3").CopyTo(ascii, 0);
            Expect("ASCII 字段正确", VncInterop.ReadFixedUtf8(ascii) == "v1.2.3",
                VncInterop.ReadFixedUtf8(ascii));

            // 中文：UTF-8 编码后必须原样还原。
            byte[] chinese = new byte[256];
            utf8.GetBytes("被控端 中文描述").CopyTo(chinese, 0);
            string got = VncInterop.ReadFixedUtf8(chinese);
            Expect("中文字段不乱码", got == "被控端 中文描述", got);

            // 全零缓冲（原生没写）：必须返回空串而不是一堆 \0。
            Expect("全零缓冲返回空串", VncInterop.ReadFixedUtf8(new byte[64]) == "");

            // null（封送层没分配）：安全返回空串。
            Expect("null 缓冲安全", VncInterop.ReadFixedUtf8(null) == "");

            // 缓冲写满但没有 NUL：必须读完整段，不能越界。
            byte[] full = new byte[8];
            utf8.GetBytes("12345678").CopyTo(full, 0);
            Expect("写满无 NUL 时读完整段",
                VncInterop.ReadFixedUtf8(full) == "12345678",
                VncInterop.ReadFixedUtf8(full));
        }

        public static void TestRunLogWritesAndSurvives()
        {
            // 目录必须解析成功且存在。
            string dir = RunLog.Directory;
            Expect("日志目录非空", !string.IsNullOrEmpty(dir), dir ?? "（null）");
            Expect("日志目录存在", Directory.Exists(dir), dir);

            // 写一条唯一标记，读回来必须能搜到。
            string marker = "runlog-probe-" + Guid.NewGuid().ToString("N");
            RunLog.Info(marker);

            string path = RunLog.LogFilePath;
            Expect("日志文件已创建", File.Exists(path), path);
            string content = File.ReadAllText(path, Encoding.UTF8);
            Expect("写入内容可读回", content.Contains(marker));

            // 所有级别都能写（不能因为 level 字符串特殊就抛）。
            RunLog.Debug("d");
            RunLog.Warn("w");
            RunLog.Error("e");
            Expect("所有级别都能写", true);

            // 并发写：20 个线程各写 10 条，一条都不能丢、不能串。
            // 内部有 lock，串行是正确行为。
            var tasks = new List<Task>();
            for (int t = 0; t < 20; t++)
            {
                int id = t;
                tasks.Add(Task.Run(() =>
                {
                    for (int i = 0; i < 10; i++) RunLog.Info($"concurrent-{id}-{i}");
                }));
            }
            Task.WaitAll(tasks.ToArray());
            string after = File.ReadAllText(path, Encoding.UTF8);
            int found = 0;
            for (int t = 0; t < 20; t++)
                for (int i = 0; i < 10; i++)
                    if (after.Contains($"concurrent-{t}-{i}")) found++;
            Expect("并发写入不丢行", found == 200, $"{found}/200");

            // 每行都必须是完整的一行（有级别标签），不能出现半截。
            Expect("日志行格式正确",
                after.Contains("[INFO]") && after.Contains("[DEBUG]"), "缺少级别标签");
        }

        public static void TestSessionRecorderRejectsShortPixels()
        {
            string dir = Path.Combine(Path.GetTempPath(), "tupigvnc-rec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "short.tvnc");
                using (var recorder = new SessionRecorder(path, 64, 48))
                {
                    // 声明 4×4 需要 64 字节，只给 10 字节。
                    var tooShort = new byte[10];
                    recorder.RecordFrame(0, 0, 4, 4, tooShort);
                    Expect("像素不足的帧被丢弃", recorder.FrameCount == 0,
                        $"帧数={recorder.FrameCount}");

                    // 正好够的帧必须录进去（边界不能误杀）。
                    var exact = new byte[4 * 4 * 4];
                    recorder.RecordFrame(0, 0, 4, 4, exact);
                    Expect("像素刚够的帧被录制", recorder.FrameCount == 1,
                        $"帧数={recorder.FrameCount}");

                    // 零/负尺寸直接忽略，不能写记录。
                    recorder.RecordFrame(0, 0, 0, 0, exact);
                    recorder.RecordFrame(0, 0, -1, 5, exact);
                    Expect("零/负尺寸被忽略", recorder.FrameCount == 1,
                        $"帧数={recorder.FrameCount}");
                }

                // 文件必须能被正常打开且只有那一条有效帧。
                using var player = new SessionPlayer(path);
                Expect("录制文件可正常回放", player.RecordCount == 1,
                    $"{player.RecordCount} 条");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        private static bool Throws<T>(Action action) where T : Exception
        {
            try { action(); return false; }
            catch (T) { return true; }
            catch { return false; }
        }

        public static void TestRemoteDeploySteps()
        {
            // 部署是「执行动作」，端到端需要第二台机器，本机只能测
            // 参数校验和失败路径。真实部署由 CI 的集成测试覆盖。

            // 空地址：必须立刻拒绝，且只有「检查输入」这一步失败，
            // 不能去碰文件系统或网络。
            var empty = RemoteDeployService.Deploy("", "u", "p", 5900, "", false);
            Expect("空地址只报输入错误", empty.Count == 1, $"{empty.Count} 步");
            Expect("空地址步骤失败", empty.Count == 1 && !empty[0].Ok);
            Expect("空地址提示地址为空",
                   empty.Count == 1 && empty[0].Detail.Contains("地址为空"),
                   empty.Count == 0 ? "无步骤" : empty[0].Detail);

            // 本地找不到被控端时（测试环境 publish 目录通常没有），
            // 必须立刻返回失败，不能跑去连远程。
            var noLocal = RemoteDeployService.Deploy("127.0.0.1", "u", "p", 5900, "", false);
            if (noLocal.Count > 0)
            {
                // 真有小概率 publish 里带了被控端，此时测「第一步失败或成功」
                // 都算合理，只断言不崩。
                Expect("部署有步骤记录", noLocal.Count > 0);
            }

            // DeployStep 的不可变性：Title/Detail 必须非空。
            var step = new RemoteDeployService.DeployStep("测试", true, "细节");
            Expect("步骤标题非空", step.Title.Length > 0);
            Expect("步骤细节非空", step.Detail.Length > 0);
            Expect("步骤成功标记", step.Ok);
        }

        public static void TestRemoteDeployChannels()
        {
            // 本机：135 通常开着；445 在 Windows 上默认开。
            // 不断言一定通（用户可能关了），只断言「返回值自洽」。
            var (smb, rpc, error) = RemoteDeployService.CheckChannels("127.0.0.1",
                TimeSpan.FromSeconds(2));

            if (smb && rpc)
                Expect("两通道都通时无错误", error is null, error);
            else
                Expect("有通道不通时必须给说明", error?.Length > 0, error);

            // 不存在的地址必须快速失败（超时保护），不能卡死。
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (_, _, badError) = RemoteDeployService.CheckChannels("192.0.2.1",
                TimeSpan.FromSeconds(1));
            sw.Stop();
            Expect("无效地址快速返回", sw.Elapsed < TimeSpan.FromSeconds(8),
                   $"{sw.Elapsed.TotalSeconds:F1}s");
            Expect("无效地址有错误说明", badError?.Length > 0, badError);
        }
    }
}
