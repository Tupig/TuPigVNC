using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 本机共享（被控端）服务封装。
///
/// 为什么需要它：VNC 协议要求**被控端**必须有个程序在跑。macOS 系统自带
/// 「屏幕共享」（就是苹果写的 VNC 服务端），所以 TigerVNC 客户端能直接连 Mac；
/// Windows 没有内置 VNC 服务端，要被控就必须自己跑一个。
///
/// 本类负责启动/停止随安装包一起分发的 <c>TuPigVNCServer.exe</c>，并管理它的密码。
///
/// 两种运行模式：
/// <list type="bullet">
/// <item><b>用户模式</b>（默认）：当前登录用户跑一个进程，只在你登录时可用，
///       不需要管理员权限，最省事。</item>
/// <item><b>服务模式</b>：注册成 Windows 服务，开机自启、锁屏也能连，
///       需要管理员权限。</item>
/// </list>
///
/// 安全性：VNC 的密码用 DES 混淆后通过命令行传给服务端（TigerVNC 标准做法）。
/// 密码本身在传输层还有 RSA-AES/TLS 保护；这里只管服务端认证口令。
/// </summary>
internal sealed class SharingService : IDisposable
{
    /// <summary>被控端可执行文件名。和主程序一起装在 bin\ 下。</summary>
    private const string ServerExecutable = "TuPigVNCServer.exe";

    /// <summary>Windows 服务名。和可执行文件名保持一致。</summary>
    public const string ServiceName = "TuPigVNCServer";

    /// <summary>默认 RFB 端口。5900 是 VNC 的「显示号 0」。</summary>
    public const int DefaultPort = 5900;

    private readonly string _serverPath;
    private Process? _process;

    public SharingService()
    {
        _serverPath = Path.Combine(AppContext.BaseDirectory, ServerExecutable);
    }

    /// <summary>被控端程序是否随安装包一起存在。不存在时整个共享功能不可用。</summary>
    public bool IsAvailable => File.Exists(_serverPath);

    /// <summary>被控端可执行文件路径（给 UI 显示排查用）。</summary>
    public string ServerPath => _serverPath;

    /// <summary>用户模式下的被控端进程是否在运行。</summary>
    public bool IsRunning => _process is { HasExited: false };

    /// <summary>
    /// 以用户模式启动被控端。
    /// </summary>
    /// <param name="port">监听端口，1-65535。</param>
    /// <param name="password">访问密码（最长 8 字节，VNC 老式认证的硬限制）。传空串表示不设密码。</param>
    /// <param name="viewOnly">是否只读共享（对方只能看不能操作）。</param>
    /// <returns>null 表示成功，否则是中文错误说明。</returns>
    public string? Start(int port, string password, bool viewOnly)
    {
        if (!IsAvailable)
            return $"找不到被控端程序：{ServerExecutable}。请重新安装 TuPigVNC。";

        if (port is < 1 or > 65535)
            return "端口必须在 1-65535 之间。";

        if (IsRunning)
            return "共享已经在运行了。";

        // 启动前先探端口：已经被别的程序占用就明确报错，别等启动后
        // 靠进程是否退出来猜（端口被占时服务端会继续跑但不监听）。
        if (IsPortListening(port))
            return $"端口 {port} 已被其他程序占用，换一个端口再试。";

        // VNC 传统认证只认 8 字节密码，超长部分会被静默截断——
        // 与其让用户以为设了长密码，不如在 UI 层就明确拦住。
        if (Encoding.UTF8.GetByteCount(password) > 8)
            return "VNC 访问密码最多 8 个字节（英文 8 位 / 中文 2-3 位）。";

        var args = new List<string>
        {
            "-noconsole",
            $"PortNumber={port}",
            // 显式关掉托盘图标：无交互桌面（服务/远程会话）下创建托盘
            // 线程可能失败，且托盘对共享毫无用处。也避免它去抢一个
            // 根本不存在的系统托盘。
            "ShowTrayIcon=0",
            // 不要设 LocalHost=1！
            //
            // 它只绑 127.0.0.1 / ::1（见 ManagedListener.cxx 的
            // createLocalTcpListeners），别的机器连内网 IP 会被拒——
            // 而「本机共享」这个功能的意义就是让局域网内的另一台机器
            // 连进来。UI 那边（GetLocalAddresses）也把内网 IP 显示成
            // 「对方可以连接」，两处矛盾时以功能目标为准。
            //
            // 访问控制靠密码（见下面的 Password 分支）+ 防火墙，
            // 不是靠只绑回环——那只让功能彻底不可用。
            // 想限制来源就配防火墙规则，别在这里绑死。
        };

        // 没设密码时必须显式关掉认证——否则服务端默认要求 VncAuth，
        // 客户端连上来会因为「要密码但没密码」握手失败。
        if (string.IsNullOrEmpty(password))
            args.Add("SecurityTypes=None");
        else
            // 有密码就传 DES 混淆后的十六进制。TigerVNC 用这种方式把口令
            // 交给服务端，比明文参数好，但也不是强加密——真正的机密性靠
            // 连接层的 RSA-AES/TLS。
            args.Add($"Password={ObfuscatePassword(password)}");

        // 只读共享：服务端用 -ViewOnly 跳过键鼠事件。
        if (viewOnly)
            args.Add("ViewOnly=1");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _serverPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            _process = Process.Start(psi);
            if (_process is null)
                return "启动被控端失败：系统未能创建进程。";

            // 不能只靠 WaitForExit 猜：端口被占用时 ManagedListener 只记
            // 日志、进程继续跑但永远不接受连接——WaitForExit 会一直为
            // false，用户以为共享开好了，实际连不上。必须主动探测端口
            // 是否真的在监听；退出和「在跑但不监听」都要明确报错。
            var deadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < deadline)
            {
                if (_process.HasExited)
                {
                    // 进程已退出，先收尸再报错，否则 _process 留着，
                    // IsRunning 为真，用户下次点「开启共享」被拦。
                    int exitCode = _process.ExitCode;
                    KillProcess();
                    return $"被控端启动后立即退出（退出码 {exitCode}），端口可能已被占用。";
                }
                if (IsPortListening(port))
                    return null;
                Thread.Sleep(100);
            }

            // 超时：进程还活着但没监听。必须杀掉——留着的孤儿进程
            // 会占着端口和 _process 字段，用户既连不上也重试不了
            // （IsRunning 为真，报「共享已经在运行了」）。
            KillProcess();
            return $"被控端已启动但没有监听端口 {port}，端口可能已被其他程序占用。";
        }
        catch (Exception ex)
        {
            // 异常路径同样要收尸：Process.Start 成功但后续探测抛异常
            // （比如 TcpClient 抛非预期错误）时不能留下孤儿进程。
            KillProcess();
            return $"启动被控端失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 结束并释放被控端进程。所有失败路径都必须调——否则进程留在后台，
    /// 占着端口，且 <see cref="IsRunning"/> 为真让用户无法重试。
    /// </summary>
    private void KillProcess()
    {
        Process? process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                // Kill 是异步的：给一点时间真正退出，否则端口还占着，
                // 用户立刻重试仍然失败。
                if (!process.WaitForExit(2000)) process.WaitForExit(1000);
            }
        }
        catch (Exception) { /* 已经退出或没权限，不影响清理 */ }
        finally { process.Dispose(); }
    }

    /// <summary>
    /// 探测本机端口是否已经有程序在监听。
    /// 用 TCP 连接试探：连得上说明有监听者，连不上说明没起来。
    /// </summary>
    private static bool IsPortListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(IPAddress.Loopback, port);
            if (!task.Wait(500)) return false;
            return client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>停止用户模式的被控端。幂等，没在跑也不报错。</summary>
    public void Stop() => KillProcess();

    /// <summary>
    /// 列出本机可用于被连接的内网地址（IPv4）。
    /// 对方拿到这个地址 + 端口就能连进来。
    /// </summary>
    public static IReadOnlyList<string> GetLocalAddresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                // 跳过回环、隧道、已断开的网卡。
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback
                    or NetworkInterfaceType.Tunnel)
                    continue;
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        result.Add(addr.Address.ToString());
                }
            }
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[sharing] 枚举本机地址失败：{ex.GetType().Name}");
        }

        // 全无网卡时至少给回环，方便本机自测。
        if (result.Count == 0)
            result.Add(IPAddress.Loopback.ToString());

        return result;
    }

    /// <summary>
    /// 把明文密码按 TigerVNC 的老规矩做 DES 混淆，返回十六进制串。
    ///
    /// 算法和 <c>src/common/rfb/obfuscate.cxx</c> 一致：取前 8 字节补零，
    /// 用固定 key {23,82,107,6,35,78,88,7} 做一次 DES 加密。
    /// 注意这不是"加密安全"，只是避免密码以明文出现在进程命令行里
    /// （任务管理器一眼可见）。真安全靠连接层。
    /// </summary>
    internal static string ObfuscatePassword(string password)
    {
        byte[] key = { 23, 82, 107, 6, 35, 78, 88, 7 };
        var input = new byte[8];
        byte[] raw = Encoding.UTF8.GetBytes(password);
        Array.Copy(raw, input, Math.Min(raw.Length, 8));

        using var des = DES.Create();
        des.Key = key;
        des.Mode = CipherMode.ECB;
        des.Padding = PaddingMode.None;
        using var encryptor = des.CreateEncryptor();
        byte[] output = encryptor.TransformFinalBlock(input, 0, 8);

        return Convert.ToHexString(output).ToLowerInvariant();
    }

    /// <summary>
    /// 导出一份「绿色版」：把被控端 exe + 一键安装脚本 + 说明打包到指定目录。
    ///
    /// 为什么需要绿色版：
    ///   · 有些机器不允许装软件（公司电脑、公用机），但允许临时跑个 exe
    ///   · U 盘一带就走，比装完整安装包轻
    ///   · 「一个 exe 连任意电脑」最直接的落点——对方双击就起来
    ///
    /// 注意：绿色版只能**用户模式下临时运行**（双击后关掉窗口就停）。
    /// 要开机自启、锁屏可连，仍然得装成服务。
    /// </summary>
    /// <param name="targetDir">导出目录，不存在会自动建。</param>
    /// <returns>null 成功，否则中文错误说明。</returns>
    public static string? ExportPortable(string targetDir, int port = 5900,
                                        string password = "")
    {
        if (string.IsNullOrWhiteSpace(targetDir))
            return "导出目录为空。";
        if (port is < 1 or > 65535)
            return "端口必须在 1–65535 之间。";
        // VNC 传统认证只认 8 字节，超长要在导出前就拒绝，
        // 否则脚本能生成、对方双击后才在认证阶段炸。
        if (System.Text.Encoding.UTF8.GetByteCount(password) > 8)
            return "VNC 访问密码最多 8 个字节（英文 8 位 / 中文 2-3 位）。";

        string source = Path.Combine(AppContext.BaseDirectory, ServerExecutable);
        if (!File.Exists(source))
            return $"找不到被控端程序：{source}";

        try
        {
            Directory.CreateDirectory(targetDir);
            string exeDest = Path.Combine(targetDir, ServerExecutable);
            File.Copy(source, exeDest, overwrite: true);

            // 一键启动脚本：双击就用默认端口起来，用户不用记参数。
            //
            // 脚本内容必须**纯 ASCII**（项目硬规则，见记忆
            // bat-cmd-must-be-pure-ascii）：cmd.exe 按控制台代码页
            // （zh-CN 是 GBK/936）解析 .bat，而这里用 UTF-8 无 BOM 写盘。
            // 中文的 UTF-8 字节被当 GBK 解码会错位，重的会让 cmd 卡死，
            // 轻的让 echo 全是乱码。要显示中文只能用 chcp 65001 + 纯
            // ASCII 之外的非常规手段，不值得——中文说明放单独的 .txt。
            // 密码已经在导出时确定并混淆好，直接写进脚本。
            //
            // 为什么不能像原来那样写死 SecurityTypes=None：说明文件教用户
            // 「给 PortNumber 后面加 Password=你的密码」，但 SecurityTypes=None
            // 会让服务端用 SSecurityNone——processMsg 直接 return true，
            // 密码参数**完全不被读取**。用户以为设了密码，实际整个局域网
            // 都能连。这是会让人误判安全状态的问题，必须修。
            //
            // 服务端要的是 DES 混淆后的十六进制串（ObfuscatePassword），
            // 普通用户算不出来，所以只能在导出时算好写进脚本。
            string authArg = string.IsNullOrEmpty(password)
                ? "SecurityTypes=None"
                : $"Password={ObfuscatePassword(password)}";
            string startScript = Path.Combine(targetDir, "启动共享.bat");
            File.WriteAllText(startScript, $"""
                @echo off
                rem TuPigVNC portable server launcher.
                rem Keep this file pure ASCII - see project rules.
                echo ========================================
                echo   TuPigVNC Portable Server
                echo ========================================
                echo.
                echo Minimize this window. Do not close it.
                echo Remote side connects to  YOUR-IP:{port}
                echo (find your IP on the Sharing page)
                echo.
                echo Closing this window stops sharing.
                echo.
                "%~dp0TuPigVNCServer.exe" -noconsole PortNumber={port} {authArg}
                """, new UTF8Encoding(false));

            // 说明文件：写清楚怎么用、有什么限制。
            string readme = Path.Combine(targetDir, "使用说明.txt");
            File.WriteAllText(readme, """
                TuPigVNC 绿色版被控端
                ====================

                怎么用
                ------
                1. 双击「启动共享.bat」，窗口最小化别关
                2. 告诉对方你这台电脑的 IP（「本机共享」页上有）
                3. 对方在 TuPigVNC 里输入「IP:5900」就能连

                怎么停
                ------
                关掉那个黑色窗口即可。

                限制（重要）
                ------------
                · 只在你登录时可用。锁屏/注销后对方就断了。
                · 开机不会自启，每次重启要手动双击一次。
                · 想开机自启 → 用 TuPigVNC 安装包装成服务。

                安全
                ----
                导出时「本机共享」页上填了密码，脚本里就带了密码；
                没填就是无密码开放，局域网内任何人都能连。
                想改密码：在「本机共享」页填好新密码，重新导出一次。

                注意：这个密码只是 VNC 认证口令，不加密传输内容。
                需要真正安全请用 TuPigVNC 的 TLS/X.509 连接方式。
                """, new UTF8Encoding(false));

            return null;
        }
        catch (Exception ex)
        {
            return $"导出失败：{ex.Message}";
        }
    }

    public void Dispose() => Stop();
}
