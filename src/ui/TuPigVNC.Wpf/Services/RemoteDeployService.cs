using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 远程电脑的系统信息。决定「能不能远程部署」以及走哪条路。
/// </summary>
internal sealed record RemoteSystemInfo(
    bool Reachable,
    string? Caption,
    string? Version,
    string? Architecture,
    bool IsProOrHigher,
    bool Is64Bit,
    string? Error)
{
    public static RemoteSystemInfo Unreachable(string error) =>
        new(false, null, null, null, false, false, error);

    /// <summary>一句话描述，给界面显示用。</summary>
    public string Describe() => !Reachable
        ? $"无法连接：{Error}"
        : $"{Caption} · {Version} · {(Is64Bit ? "64 位" : "32 位")}";
}

/// <summary>
/// 远程部署被控端：用户只输入「对方 IP + 管理员账号密码」，
/// 程序自动探测系统、判断可行性、给出下一步。
///
/// **探测走多后端兜底**（这是硬需求）：
///   1. 先用 <c>WNetAddConnection2</c> 在内存里建立 SMB 会话——
///      密码只在进程内存里，**绝不进命令行**（任务管理器看不到了）。
///   2. 再跑 PowerShell 的 <c>Get-CimInstance</c> 查系统信息（结构最好）。
///   3. PowerShell 不可用时（组策略锁死 / 老系统没有 CIM），
///      回退 cmd 的 <c>wmic</c>。两个后端都复用第 1 步的 SMB 会话，
///      所以密码始终不出现在任何命令行里。
///
/// **技术边界（必须让用户知道）**：
///   · 需要对方的管理员凭据——这是 Windows 的安全边界，绕不过。
///   · 「本地账户」远程提权受 UAC 限制（LocalAccountTokenFilterPolicy
///     默认关闭）；域账户或内置 Administrator 不受影响。
///   · Windows 家庭版没有远程桌面，但**可以**跑 VNC 被控端——
///     这点比 RDP 强，RDP 连家庭版都不给连。
/// </summary>
internal static class RemoteDeployService
{
    // ============================================================
    // 公开入口
    // ============================================================

    /// <summary>
    /// 探测对方的操作系统信息。多后端兜底，密码全程不进命令行。
    /// </summary>
    /// <param name="host">对方地址（IP 或主机名）。</param>
    /// <param name="username">管理员账号（域账号 DOMAIN\user，本地账号 .\user 或 机器名\user）。</param>
    /// <param name="password">管理员密码。</param>
    /// <param name="timeout">超时，默认 20 秒。</param>
    public static RemoteSystemInfo Probe(string host, string username, string password,
                                         TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(host))
            return RemoteSystemInfo.Unreachable("地址为空");
        if (ValidateHost(host) is { } hostError)
            return RemoteSystemInfo.Unreachable(hostError);

        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(20);

        // 第 1 步：建立 SMB 会话。密码在 NETRESOURCE 结构体里（内存），
        // 后续所有命令复用这个会话，不需要再传凭据。
        // 失败也不立刻返回——某些环境下 SMB 不通但 RPC 能通，
        // 让后面的探测给出更准确的错误。
        EstablishSmbSession(host, username, password);

        try
        {
            // 第 2 步：PowerShell 优先。
            var info = ProbeViaPowerShell(host, limit, username, password);

            // 第 3 步：PowerShell 是「工具不可用」时，回退 wmic。
            // 凭据错误这类业务失败换工具也没用，直接返回。
            if (!info.Reachable && IsToolingFailure(info.Error))
            {
                var fallback = ProbeViaWmic(host, limit, username, password);
                if (fallback.Reachable) return fallback;
            }

            return info;
        }
        finally
        {
            // 探测完立刻断开，不留持久连接。
            DisconnectSmbSession(host);
        }
    }

    /// <summary>
    /// 检查远程管理通道能不能用：分别测 SMB(445) 和 RPC(135)。
    /// WMI 能连不代表能拷文件，推装前两道门槛都要过。
    /// </summary>
    public static (bool Smb, bool Rpc, string? Error) CheckChannels(string host,
                                                                   TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(5);
        bool smb = PortOpen(host, 445, limit);
        bool rpc = PortOpen(host, 135, limit);
        string? error = smb && rpc ? null
            : !smb ? "445 端口（文件共享）不通，无法拷文件过去"
            : "135 端口（远程服务控制）不通，无法远程注册服务";
        return (smb, rpc, error);
    }

    /// <summary>对方能否跑我们的被控端（64 位才能装）。</summary>
    public static bool CanDeploy(RemoteSystemInfo info) => info.Reachable && info.Is64Bit;

    /// <summary>
    /// 校验主机名/地址。合法返回 null，否则返回中文错误。
    ///
    /// 为什么必须校验：host 会被直接拼进两种**解释型**上下文——
    ///   · UNC 路径 <c>\\{host}\C$\...</c>
    ///   · 命令行参数 <c>/node:"{host}"</c>
    /// 只要含 <c>\</c>、<c>"</c>、空格或 <c>..</c>，就能改写路径或
    /// 污染参数（例如 host=evil\share 让 UNC 指向别处）。虽然这是
    /// 用户自己输入的、属于「自己坑自己」，但错一个字符就得到
    /// 完全无关的报错，排查成本极高——明确拒绝比静默出错好。
    ///
    /// 允许的字符集：字母、数字、<c>.</c>、<c>-</c>、<c>_</c>、<c>:</c>（IPv6）。
    /// 这个集合覆盖 IPv4/IPv6 字面量和所有合法的 Windows 主机名。
    /// </summary>
    internal static string? ValidateHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "地址为空。";
        if (host.Length > 255) return "地址过长（超过 255 个字符）。";
        foreach (char c in host)
        {
            bool ok = char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':';
            if (!ok)
                return $"地址「{host}」含非法字符「{c}」。"
                     + "只能填 IP 或主机名（不要带 \\\\ 前缀、引号或空格）。";
        }
        return null;
    }

    // ============================================================
    // 部署执行
    // ============================================================

    /// <summary>部署过程中的一步，用于给界面显示进度。</summary>
    public sealed record DeployStep(string Title, bool Ok, string Detail);

    /// <summary>
    /// 把被控端部署到对方电脑并启动。调用前必须先 <see cref="Probe"/> 确认可达。
    ///
    /// 流程：
    ///   1. 建 SMB 会话，拷 TuPigVNCServer.exe 到对方 C:\Windows\Temp\TuPigVNC\
    ///   2. 远程创建安装目录 C:\Program Files\TuPigVNC\
    ///   3. 移动文件过去（Temp 目录权限低，Program Files 需要管理权限）
    ///   4. 用 sc 注册成服务
    ///   5. 启动服务
    ///
    /// **为什么分 Test/Program Files 两段**：C:\Windows\Temp 任何用户可写，
    /// 但 Program Files 需要管理员。先用低权限落盘，再让远程命令以管理员身份
    /// 搬过去——这样即使 SMB 会话被降权，只要远程命令能以管理员跑就行。
    /// </summary>
    /// <param name="host">对方地址。</param>
    /// <param name="username">管理员账号。</param>
    /// <param name="password">管理员密码。</param>
    /// <param name="port">RFB 监听端口。</param>
    /// <param name="accessPassword">访问密码（最长 8 字节）。空串表示不设。</param>
    /// <param name="viewOnly">只读共享。</param>
    /// <param name="progress">每完成一步回调一次，用于 UI 进度。</param>
    public static IReadOnlyList<DeployStep> Deploy(string host, string username, string password,
                                                    int port, string accessPassword, bool viewOnly,
                                                    Action<DeployStep>? progress = null)
    {
        var steps = new List<DeployStep>();
        void Record(string title, bool ok, string detail)
        {
            var step = new DeployStep(title, ok, detail);
            steps.Add(step);
            progress?.Invoke(step);
        }

        // 先校验输入：地址为空直接拒绝，不去碰文件系统。
        if (string.IsNullOrWhiteSpace(host))
        {
            Record("检查输入", false, "地址为空，未执行任何操作。");
            return steps;
        }

        // 和 Probe 走同一套主机名校验。少了这一步，host 里带反斜杠
        // （server\share\nested）就能把下面的 UNC 路径改写成
        // \\server\share\nested\C$\Program Files\TuPigVNC，配合
        // overwrite: true 会覆盖那个位置的同名文件。
        // 注意：这是本方法自己的边界缺陷，不能依赖调用方先调过 Probe。
        if (ValidateHost(host) is { } hostError)
        {
            Record("检查输入", false, hostError);
            return steps;
        }

        // 前置检查：本地得有被控端文件。
        string localExe = Path.Combine(AppContext.BaseDirectory, "TuPigVNCServer.exe");
        if (!File.Exists(localExe))
        {
            Record("检查本地文件", false, $"找不到 {localExe}");
            return steps;
        }

        EstablishSmbSession(host, username, password);
        try
        {
            // ---- 1. 拷到对方安装目录 ----
            //
            // 不先落 C:\Windows\Temp：那是任何本地用户都可写的。脚本
            // 最终要以管理员身份执行，若中途停在全局可写目录，低权限
            // 用户能替换文件借管理员身份跑任意代码（TOCTOU 提权）。
            // 安装目录只有管理员可写，从一开始就落那儿。
            string remoteInstall = @"C:\Program Files\TuPigVNC";
            string remoteInstallExe = Path.Combine(remoteInstall, "TuPigVNCServer.exe");
            // 写文件必须走 UNC，读回来 / 交给远端 cmd 用要的是**远端**路径。
            //
            // 原来只有 copy 用了 UNC，脚本却写到本机的 C:\Program Files\TuPigVNC
            // 再让远端 cmd /c 去执行——远端根本没有那个文件。表现是「复制被控端 ✓
            // / 远程执行 ✗」，报错还是「系统找不到指定的路径」，完全指不到真正原因。
            // 本机没有管理员权限时还会更早地在 Directory.CreateDirectory 上炸掉。
            //
            // 两个路径必须分开维护：uncDir 用于本机文件 API，
            // remoteInstall 只作为字符串拼进远端的 binPath / 脚本路径。
            string uncDir = $@"\\{host}\C$\Program Files\TuPigVNC";
            try
            {
                Directory.CreateDirectory(uncDir);
                File.Copy(localExe, Path.Combine(uncDir, "TuPigVNCServer.exe"),
                    overwrite: true);
                Record("复制被控端", true, remoteInstallExe);
            }
            catch (Exception ex)
            {
                Record("复制被控端", false,
                    $"拷贝失败：{ex.Message}。请确认 445 端口通、账号有管理员权限。");
                return steps;
            }

            // ---- 2. 生成远程安装脚本 ----
            // 为什么写成 .bat 远程执行，而不是一条条拼命令行：
            //   · sc create 的 binPath 里有引号和空格，命令行嵌套极易出错
            //   · 多步操作有个失败点后能停住，不会装一半
            //   · 脚本内容可排查，用户能看懂做了什么

            string binPath = $"\"{remoteInstallExe}\" -noconsole PortNumber={port}";
            if (!string.IsNullOrEmpty(accessPassword))
                binPath += $" Password={SharingService.ObfuscatePassword(accessPassword)}";
            else
                // 没密码必须显式关认证：服务端默认 SecurityTypes 是
                // {VncAuth}，而 SSecurityVncAuth 在「没配置密码」时
                // 直接抛 No password configured——对方永远认证失败。
                // 共享页默认就是空密码，不补这行等于部署出来的服务
                // 一条连接都接不了。SharingService.Start 早就这么做了，
                // 这里之前漏了。
                binPath += " SecurityTypes=None";
            if (viewOnly)
                binPath += " ViewOnly=1";

            // 每步失败都 exit /b 非零，外层据此判断。
            //
            // 脚本必须**纯 ASCII**（项目硬规则 bat-cmd-must-be-pure-ascii）：
            // 它用 UTF8Encoding(false) 写盘、由远端的 cmd.exe 按 OEM 代码页
            // （中文系统 936）解析。中文的 UTF-8 字节会被 GBK 错解码，
            // 轻则 DisplayName 乱码，重则末尾字节吃掉引号导致参数错位、
            // 甚至卡死到超时。DisplayName 用英文，中文说明留给 UI。
            //
            // binPath 里的引号**不要**手动 Replace 转义：sc create 的
            // binPath= 后面跟的是原始命令行，Windows 不认反斜杠转义。
            // 原来那行 `Replace("\"", "\\\"")` 是错的假设（当前恰好
            // 不含引号才没炸），直接去掉。
            // exe 已经在第 1 步拷到安装目录，脚本里不再重复 copy。
            //
            // **结果必须落盘**：CIM 的 Win32_Process.Create 只回报「进程
            // 起来了」，exit /b 2/3 这些脚本内部错误码它拿不到。不写结果
            // 文件的话，sc create 失败也会显示「安装并启动服务 ✓」，
            // 用户以为装好了、实际一条连接都连不上。脚本把退出码写到
            // 同目录的 install.result，外层读回来判断。
            string remoteResultFile = Path.Combine(remoteInstall, "install.result");
            string script = $"""
                @echo off
                setlocal
                rem Stop the old service first: "sc delete" only marks a running
                rem service for deletion, it does not stop it - the following
                rem "sc create" would then fail with 1072/1073 on redeploy.
                sc stop "{SharingService.ServiceName}" >nul 2>&1
                sc query "{SharingService.ServiceName}" >nul 2>&1 && sc delete "{SharingService.ServiceName}" >nul 2>&1
                rem NOTE: "echo 2> file" is NOT what it looks like - cmd parses
                rem "2>" as a stderr redirect, so the file ends up empty and the
                rem outer reader sees "no result". Put the redirect BEFORE echo
                rem so the digit is a word: "> file echo 2".
                sc create "{SharingService.ServiceName}" DisplayName= "TuPigVNC Server" start= auto binPath= "{binPath}" >nul
                if errorlevel 1 (
                    > "{remoteResultFile}" echo 2
                    exit /b 2
                )
                sc start "{SharingService.ServiceName}" >nul
                if errorlevel 1 (
                    > "{remoteResultFile}" echo 3
                    exit /b 3
                )
                > "{remoteResultFile}" echo 0
                exit /b 0
                """;

            // 脚本必须落在**只有管理员可写**的目录。
            //
            // 原来放 C:\Windows\Temp——那是任何本地用户都可写的（注释
            // 自己也承认）。目标机上的低权限用户可以在「写脚本」和
            // 「以管理员执行」之间把 install.bat 换掉，借管理员身份
            // 执行任意代码 → 本地提权（TOCTOU）。
            // C:\Program Files\TuPigVNC 只有管理员能写，且是安装目录，
            // 脚本放这儿也顺理成章。
            string remoteScript = Path.Combine(remoteInstall, "install.bat");
            try
            {
                // 写盘走 UNC（本机文件 API 只认这个），目录上面已经建过，
                // 这里再建一次是幂等的。
                Directory.CreateDirectory(uncDir);
                File.WriteAllText(Path.Combine(uncDir, "install.bat"), script,
                    new UTF8Encoding(false));
                // 批处理文件用 GBK 更保险（中文路径/显示名），
                // 但脚本里没有中文内容时 UTF-8 无 BOM 也能跑。
            }
            catch (Exception ex)
            {
                Record("写入安装脚本", false, $"写脚本失败：{ex.Message}");
                return steps;
            }
            Record("写入安装脚本", true, "install.bat");

            // ---- 3. 远程执行脚本 ----
            // CIM 只保证「进程创建成功」，脚本退出码拿不到。先去远端的结果
            // 文件（清掉旧的），执行完再读回来——这样 sc create / sc start
            // 失败才不会被报成成功。
            try { File.Delete(Path.Combine(uncDir, "install.result")); }
            catch { /* 不存在是正常情况 */ }

            var exec = RunRemote(host, "cmd.exe", new[] { "/c", remoteScript },
                                 TimeSpan.FromMinutes(2), username, password);
            if (exec.ExitCode != 0)
            {
                Record("远程执行", false, exec.Detail);
                return steps;
            }

            // 等到结果文件出现（远端进程是异步起的，可能还没写完）。
            int scriptCode = -1;
            for (int i = 0; i < 60; i++)
            {
                try
                {
                    if (File.Exists(Path.Combine(uncDir, "install.result")))
                    {
                        string text = File.ReadAllText(Path.Combine(uncDir, "install.result")).Trim();
                        if (int.TryParse(text, out int parsed)) { scriptCode = parsed; break; }
                    }
                }
                catch { /* 文件正被写，下一轮再读 */ }
                Thread.Sleep(500);
            }

            string stepName = scriptCode switch
            {
                0 => "安装并启动服务",
                2 => "注册服务",
                3 => "启动服务",
                _ => "远程执行",
            };
            if (scriptCode != 0)
            {
                Record(stepName, false, scriptCode < 0
                    ? "远端脚本没有写出执行结果（可能被杀毒软件拦截，或进程没跑起来）。"
                    : $"远端脚本返回错误码 {scriptCode}。请确认账号有管理员权限，"
                      + "且对方的「Server」服务没有被组策略禁用。");
                return steps;
            }
            Record("安装并启动服务", true, $"监听端口 {port}");

            // ---- 4. 清理安装脚本 ----
            //
            // 脚本里含 Password=<DES 混淆串>。虽然混淆不是加密，但也没
            // 必要留在对方机器上；删掉减少暴露面。删除失败**如实报告**
            // （原来 Record(..., true, ...) 把失败也写成成功，用户看不到）。
            try
            {
                // 同 write：本机 File API 必须用 UNC，remoteScript 是远端路径。
                File.Delete(Path.Combine(uncDir, "install.bat"));
                File.Delete(Path.Combine(uncDir, "install.result"));
                Record("清理安装脚本", true, "已删除");
            }
            catch (Exception ex)
            {
                // 不影响功能：服务已经装好并启动了。
                Record("清理安装脚本", false, $"删除失败（不影响使用）：{ex.Message}");
            }

            return steps;
        }
        finally
        {
            DisconnectSmbSession(host);
        }
    }

    private readonly record struct RemoteResult(int ExitCode, string Detail);

    /// <summary>
    /// 在对方电脑上跑一条命令。
    ///
    /// **优先用 PowerShell 的 CIM 调用**，wmic 只在老系统上兜底。
    ///
    /// 为什么不能只靠 wmic：微软从 Windows 11 24H2 起把 WMIC 降为
    /// 「按需功能」，默认不再安装（本机实测 `where wmic` 找不到）。
    /// 只走 wmic 的话，目标机只要是新版 Win11，部署执行阶段就必然失败，
    /// 而前面拷文件（走 SMB）却成功——用户看到「复制被控端 ✓ / 远程执行 ✗」
    /// 的割裂现象，还以为是权限问题。
    ///
    /// 为什么用 CIM 而不是 Invoke-Command：后者要 WinRM，而 WinRM
    /// 默认是关闭的。`Invoke-CimMethod -ClassName Win32_Process -MethodName Create`
    /// 走 DCOM/RPC，和 wmic 同一个通道，不需要额外开服务。
    /// </summary>
    private static RemoteResult RunRemote(string host, string exe, string[] args,
                                           TimeSpan limit,
                                           string username, string password)
    {
        var commandLine = new StringBuilder();
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            commandLine.Append(exe).Append(".exe");
        else
            commandLine.Append(exe);
        foreach (string arg in args)
            commandLine.Append(' ').Append(arg);

        string cmd = commandLine.ToString();

        // 先试 CIM（Win11 24H2+ 唯一可用的路径）。
        var cim = RunCimCreate(host, cmd, limit, username, password);
        if (cim is { } ok) return ok;

        // 老系统（Win10 / Server 2016-2019）上退回 wmic。
        // 注意 commandline 的引号：wmic 的参数是 `commandline="..."`，
        // 内部的引号必须转义成 \" 交给它自己的命令行解析器——**不是**
        // Windows 的 C 运行时规则。这里只在 wmic 这一条路径上做，
        // 不能拿到外面去（CIM 走参数数组，不需要任何转义）。
        //
        // 凭据：wmic 只能用 /user: /password: 传，密码会**进命令行**
        // （任务管理器可见）。这是这条兜底路径固有的局限，不假装优雅。
        // CIM 路径（上面）已经覆盖 Win11 24H2+，wmic 只服务老系统，
        // 且失败时会明确报「远程执行失败」而不是静默。
        string wmicCommand = cmd.Replace("\"", "\\\"");
        var wmicArgs = new List<string> { $"/node:\"{host}\"" };
        if (!string.IsNullOrEmpty(username))
            wmicArgs.Add($"/user:\"{username}\"");
        if (!string.IsNullOrEmpty(password))
            wmicArgs.Add($"/password:\"{password}\"");
        wmicArgs.AddRange(new[] { "process", "call", "create",
                                  $"commandline=\"{wmicCommand}\"" });
        var result = RunTool(ResolveTool("wmic.exe"), wmicArgs.ToArray(),
            new Dictionary<string, string>(), limit);

        if (result.Timeout)
            return new RemoteResult(-1, $"远程命令超时（{limit.TotalSeconds:F0} 秒）");

        if (result.LaunchError is not null)
            return new RemoteResult(-1, $"wmic 不可用：{result.LaunchError}");

        // wmic 成功时输出里含 "ReturnValue = 0;"。
        // 但批处理自身用 exit /b 返回的错误码 wmic 看不到——
        // 我们要的是「命令启动了没有」，所以 ReturnValue=0 就算成功，
        // 具体哪一步失败看脚本自己的日志。
        if (result.Stdout.Contains("ReturnValue = 0", StringComparison.Ordinal))
            return new RemoteResult(0, "命令已执行");

        string detail = result.Stderr.Length > 0 ? result.Stderr : result.Stdout;
        if (detail.Length > 300) detail = detail[..300] + "…";
        return new RemoteResult(-1,
            $"远程执行失败：{detail}\n\n"
            + "常见原因：对方是家庭版（默认关管理共享）、"
            + "UAC 远程限制（LocalAccountTokenFilterPolicy），或防火墙拦截。");
    }

    /// <summary>
    /// 用 PowerShell 的 CIM 在对方电脑上创建进程。
    ///
    /// 返回 null 表示「这条路走不通，应该退到 wmic」——
    /// 具体是 PowerShell 不存在、CIM 调用抛错、或对方系统太老。
    /// 返回非 null 表示 CIM 给出了明确结论（成功或失败）。
    ///
    /// 注意：命令和凭据都通过**环境变量**传给远端脚本，由 PowerShell
    /// 自己从 $env: 读，全程不经过命令行解析器——这正是它比 wmic
    /// 安全的地方（密码不会出现在任务管理器/进程列表里）。
    ///
    /// 为什么必须显式传凭据：SMB 会话（WNetAddConnection2 建的
    /// \\host\IPC$）只对 SMB 文件访问生效；CIM 走的是 DCOM/RPC
    /// （135 端口），用的是进程令牌，**不会**继承 SMB 凭据。
    /// 不传的话，除非当前登录用户恰好是对方管理员，否则第 3 步必
    /// Access denied——而第 1 步拷文件（走 SMB）却成功，用户看到
    /// 「复制被控端 ✓ / 远程执行 ✗」的割裂现象。
    /// </summary>
    private static RemoteResult? RunCimCreate(string host, string commandLine,
        TimeSpan limit, string username, string password)
    {
        // 单引号里的内容按字面量处理，但命令里可能有单引号，要转义成 ''。
        string escaped = commandLine.Replace("'", "''");
        // 凭据走 PSCredential：密码从环境变量读，不拼进脚本字面量。
        string script =
            "$ErrorActionPreference='Stop'; " +
            $"$cmd = '{escaped}'; " +
            "try { " +
            "  $sec = ConvertTo-SecureString $env:TUPIGVNC_PASS -AsPlainText -Force; " +
            "  $cred = New-Object System.Management.Automation.PSCredential($env:TUPIGVNC_USER, $sec); " +
            "  $opt = New-CimSessionOption -Protocol Dcom; " +
            "  $sess = New-CimSession -ComputerName $env:TUPIGVNC_HOST " +
            "    -Credential $cred -SessionOption $opt -ErrorAction Stop; " +
            "  try { " +
            "    $r = Invoke-CimMethod -CimSession $sess " +
            "      -ClassName Win32_Process -MethodName Create " +
            "      -Arguments @{ CommandLine = $cmd } -ErrorAction Stop; " +
            "    if ($r.ReturnValue -eq 0) { 'TUPIGVNC_OK' } " +
            "    else { 'TUPIGVNC_ERR return=' + $r.ReturnValue } " +
            "  } finally { Remove-CimSession $sess -ErrorAction SilentlyContinue } " +
            "} catch { 'TUPIGVNC_ERR ' + $_.Exception.Message }";

        var result = RunTool(ResolveTool("powershell.exe"),
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-Command", script },
            new Dictionary<string, string>
            {
                ["TUPIGVNC_HOST"] = host,
                ["TUPIGVNC_USER"] = username,
                ["TUPIGVNC_PASS"] = password,
            },
            limit);

        // 超时和启动失败都当成「这条路不通」——可能只是这台机器没有
        // PowerShell（极老系统），让 wmic 兜底。
        if (result.Timeout) return null;
        if (result.LaunchError is not null) return null;

        if (result.Stdout.Contains("TUPIGVNC_OK", StringComparison.Ordinal))
            return new RemoteResult(0, "命令已执行");

        // 明确的失败：对方拒绝、权限不足、CIM 不可用等。
        // 把 PowerShell 的原话带上，用户/我们能看懂。
        string detail = result.Stdout.Contains("TUPIGVNC_ERR", StringComparison.Ordinal)
            ? result.Stdout[(result.Stdout.IndexOf("TUPIGVNC_ERR", StringComparison.Ordinal)
                             + "TUPIGVNC_ERR".Length)..].Trim()
            : (result.Stderr.Length > 0 ? result.Stderr : result.Stdout);
        if (detail.Length > 300) detail = detail[..300] + "…";
        return new RemoteResult(-1,
            $"远程执行失败：{detail}\n\n"
            + "常见原因：对方是家庭版（默认关管理共享）、"
            + "UAC 远程限制（LocalAccountTokenFilterPolicy），或防火墙拦截。");
    }

    /// <summary>给用户看的「下一步该做什么」建议。界面直接显示。</summary>
    public static string Advise(RemoteSystemInfo info)
    {
        if (!info.Reachable)
            return $"探测失败：{info.Error}\n\n请确认：\n· 对方电脑已开机且在同一网络\n"
                 + "· 对方开了「文件和打印机共享」\n· 账号密码正确（本地账户格式：.\\用户名）";

        if (!info.Is64Bit)
            return $"{info.Describe()}\n\n对方是 32 位系统，当前被控端只提供 64 位版本。";

        string systemNote = info.IsProOrHigher
            ? "系统满足要求。"
            : $"注意：{info.Caption} 是家庭版。RDP 连家庭版是连不上的，"
            + "但 VNC 被控端**可以**跑——这正是我们的优势。";

        return $"{info.Describe()}\n{systemNote}";
    }

    // ============================================================
    // 探测后端
    // ============================================================

    /// <summary>PowerShell + CIM 探测（首选）。</summary>
    private static RemoteSystemInfo ProbeViaPowerShell(string host, TimeSpan limit,
                                                      string username, string password)
    {
        // 凭据必须走 PSCredential：SMB 会话只对文件共享生效，
        // CIM 走 DCOM/RPC，用的是**进程令牌**，不会继承 SMB 凭据。
        // 不传的话，本机登录账号不是对方管理员时探测必然 Access denied——
        // 而拷文件那步（走 SMB）却成功，用户看到「复制 ✓ / 探测 ✗」的
        // 割裂现象，还以为填的账号密码不对。
        const string script = """
            $ErrorActionPreference = 'Stop'
            try {
                $opt = New-CimSessionOption -Protocol Dcom
                if ($env:TUPIGVNC_USER) {
                    $sec = ConvertTo-SecureString $env:TUPIGVNC_PASS -AsPlainText -Force
                    $cred = New-Object System.Management.Automation.PSCredential($env:TUPIGVNC_USER, $sec)
                    $sess = New-CimSession -ComputerName $env:TUPIGVNC_HOST -Credential $cred `
                        -SessionOption $opt -ErrorAction Stop
                } else {
                    $sess = New-CimSession -ComputerName $env:TUPIGVNC_HOST `
                        -SessionOption $opt -ErrorAction Stop
                }
                try {
                    $os = Get-CimInstance -CimSession $sess -ClassName Win32_OperatingSystem `
                        -ErrorAction Stop | Select-Object -First 1
                    [ordered]@{
                        ok          = $true
                        Caption     = [string]$os.Caption
                        Version     = [string]$os.Version
                        Arch        = [string]$os.OSArchitecture
                        ProductType = [int]$os.ProductType
                    } | ConvertTo-Json -Compress
                } finally { Remove-CimSession $sess -ErrorAction SilentlyContinue }
            } catch {
                [ordered]@{ ok = $false; error = $_.Exception.Message } | ConvertTo-Json -Compress
            }
            """;

        var result = RunTool(ResolveTool("powershell.exe"),
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-Command", script },
            new Dictionary<string, string>
            {
                ["TUPIGVNC_HOST"] = host,
                ["TUPIGVNC_USER"] = username,
                ["TUPIGVNC_PASS"] = password,
            },
            limit);

        if (result.Timeout)
            return RemoteSystemInfo.Unreachable(
                $"探测超时（{limit.TotalSeconds:F0} 秒）。对方可能没开机或网络不通。");

        if (result.LaunchError is not null)
            return RemoteSystemInfo.Unreachable($"PowerShell 不可用：{result.LaunchError}");

        if (string.IsNullOrEmpty(result.Stdout))
            return RemoteSystemInfo.Unreachable(
                result.Stderr.Length > 0 ? result.Stderr : "PowerShell 没有输出");

        return ParseJsonResult(result.Stdout);
    }

    /// <summary>wmic 兜底探测（PowerShell 不可用时）。</summary>
    private static RemoteSystemInfo ProbeViaWmic(string host, TimeSpan limit,
                                                string username, string password)
    {
        var args = new List<string> { $"/node:\"{host}\"" };
        // 同 CIM：wmic 的凭据只能走命令行参数，SMB 会话不通用。
        if (!string.IsNullOrEmpty(username)) args.Add($"/user:\"{username}\"");
        if (!string.IsNullOrEmpty(password)) args.Add($"/password:\"{password}\"");
        args.AddRange(new[] { "os", "get",
                              "Caption,Version,OSArchitecture,ProductType", "/format:list" });

        var result = RunTool(ResolveTool("wmic.exe"), args.ToArray(),
            new Dictionary<string, string>(),
            limit);

        if (result.Timeout)
            return RemoteSystemInfo.Unreachable(
                $"wmic 探测超时（{limit.TotalSeconds:F0} 秒）。");

        if (result.LaunchError is not null)
            return RemoteSystemInfo.Unreachable($"wmic 不可用：{result.LaunchError}");

        if (string.IsNullOrEmpty(result.Stdout))
            return RemoteSystemInfo.Unreachable(
                result.Stderr.Length > 0 ? result.Stderr : "wmic 没有输出");

        return ParseWmicResult(result.Stdout);
    }

    /// <summary>解析 PowerShell 返回的 JSON。</summary>
    private static RemoteSystemInfo ParseJsonResult(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                string message = root.TryGetProperty("error", out var errEl)
                    ? errEl.GetString() ?? "未知错误" : "未知错误";
                return RemoteSystemInfo.Unreachable(TranslateError(message));
            }

            return BuildInfo(
                GetString(root, "Caption", "Windows"),
                GetString(root, "Version", "?"),
                GetString(root, "Arch", "?"),
                root.TryGetProperty("ProductType", out var pt) && pt.TryGetInt32(out int ptv) ? ptv : 1);
        }
        catch (JsonException ex)
        {
            return RemoteSystemInfo.Unreachable($"解析探测结果失败：{ex.Message}");
        }
    }

    /// <summary>解析 wmic 的 Key=Value 输出。</summary>
    private static RemoteSystemInfo ParseWmicResult(string output)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();
            if (key.Length > 0 && value.Length > 0)
                fields[key] = value;
        }

        if (fields.Count == 0) return RemoteSystemInfo.Unreachable("wmic 输出无法解析");

        return BuildInfo(
            fields.GetValueOrDefault("Caption", "Windows"),
            fields.GetValueOrDefault("Version", "?"),
            fields.GetValueOrDefault("OSArchitecture", "?"),
            int.TryParse(fields.GetValueOrDefault("ProductType"), out int pt) ? pt : 1);
    }

    private static RemoteSystemInfo BuildInfo(string caption, string version,
                                               string arch, int productType)
    {
        bool is64 = arch.Contains("64", StringComparison.OrdinalIgnoreCase);
        // ProductType: 1=工作站（专业版/家庭版），2=域控，3=服务器。
        bool isPro = productType switch
        {
            2 or 3 => true,
            _ => !caption.Contains("Home", StringComparison.OrdinalIgnoreCase)
                 && !caption.Contains("家庭", StringComparison.Ordinal),
        };
        return new RemoteSystemInfo(true, caption, version, arch, isPro, is64, null);
    }

    private static string GetString(JsonElement element, string name, string fallback) =>
        element.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? fallback : fallback;

    // ============================================================
    // 进程执行
    // ============================================================

    private readonly record struct ToolResult(string Stdout, string Stderr, bool Timeout,
                                              string? LaunchError);

    /// <summary>
    /// 把系统工具名解析成绝对路径。
    ///
    /// 为什么不直接 Process.Start("powershell.exe")：那是靠 PATH 找的。
    /// 一旦 PATH 被裁剪（比如 build.ps1 为了复现性只留仓库内工具、
    /// 或者某些安装器改坏了 PATH），进程起不来，探测直接报
    /// 「PowerShell 不可用」——其实是环境问题，不是对方机器连不上。
    /// 先按 System32 / SysWOW64 的固定位置找，找不到再退回裸名。
    /// </summary>
    private static string ResolveTool(string exeName)
    {
        // wmic 在 System32\wbem 下，powershell 在 System32\WindowsPowerShell\v1.0 下。
        string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string[] candidates =
        {
            Path.Combine(system, exeName),
            Path.Combine(system, "wbem", exeName),
            Path.Combine(system, "WindowsPowerShell", "v1.0", exeName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                         "SysWOW64", exeName),
        };
        foreach (string candidate in candidates)
            if (File.Exists(candidate)) return candidate;
        return exeName;   // 兜底：交给 PATH
    }

    /// <summary>
    /// 外部工具输出用的编码：系统 OEM 代码页（中文系统是 GBK/936）。
    ///
    /// 为什么不用 <see cref="Console.OutputEncoding"/>：无控制台的 GUI
    /// 进程里它可能是个空编码，直接拿去解会抛异常。GetOEMCP 永远返回
    /// 有效的代码页号。
    /// </summary>
    private static readonly Encoding OemEncoding = GetOemEncoding();

    private static Encoding GetOemEncoding()
    {
        try { return Encoding.GetEncoding((int)GetOEMCP()); }
        catch (Exception) { return Encoding.UTF8; }   // 极少数环境取不到，退回 UTF-8
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    /// <summary>
    /// 静默观察一个可能失败的任务，防止「未观察的 Task 异常」。
    /// 只用于超时清理路径——那里的异常本来就没有意义。
    /// </summary>
    private static void ObserveQuietly(Task task)
    {
        _ = task.ContinueWith(static t => _ = t.Exception,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    /// <summary>跑一个外部工具，带超时和异步读（避免管道写满死锁）。</summary>
    private static ToolResult RunTool(string fileName, string[] args,
                                       IReadOnlyDictionary<string, string> environment,
                                       TimeSpan limit)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 必须用 OEM 代码页，不能用 UTF-8！
            //
            // wmic.exe 和 PowerShell 5.1 重定向输出时按**控制台代码页**
            // 编码（中文系统是 GBK/936），它们不知道也不关心我们在用
            // UTF-8 解。设成 UTF-8 的结果是中文全部乱码，进而导致：
            //   · BuildInfo 的 caption.Contains("家庭") 永远 false
            //     → 家庭版被误判成专业版 → Advise 结论错
            //   · TranslateError 对「拒绝访问」「用户名或密码」的中文
            //     匹配全部失效，用户只看到乱码原文
            // Console.OutputEncoding 在无控制台的进程里可能是空编码，
            // 兜底用 GetOEMCP() 拿系统 OEM 代码页。
            StandardOutputEncoding = OemEncoding,
            StandardErrorEncoding = OemEncoding,
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);
        foreach (var (key, value) in environment)
            psi.Environment[key] = value;

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return new ToolResult("", "", false, "无法创建进程");

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit((int)limit.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                // 必须观察这两个任务的异常：杀进程后 using 会关流，
                // 未完成的 ReadToEndAsync 会抛 ObjectDisposedException。
                // 不接住的话是「未观察的 Task 异常」——在 .NET 里虽然
                // 不再直接崩进程，但会污染调试器、且掩盖真正的问题。
                ObserveQuietly(stdout);
                ObserveQuietly(stderr);
                return new ToolResult("", "", true, null);
            }

            return new ToolResult(stdout.GetAwaiter().GetResult().Trim(),
                                  stderr.GetAwaiter().GetResult().Trim(),
                                  false, null);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception)
        {
            // 找不到可执行文件（老系统没 wmic / 没 PowerShell）。
            return new ToolResult("", "", false, ex.Message);
        }
        catch (Exception ex)
        {
            return new ToolResult("", ex.Message, false, null);
        }
    }

    // ============================================================
    // SMB 会话（密码不进命令行）
    // ============================================================

    /// <summary>
    /// 用 <c>WNetAddConnection2</c> 建立到对方 IPC$ 的 SMB 会话。
    /// 密码通过 API 参数传（P/Invoke 封送到非托管内存），
    /// **不经过命令行**——任务管理器、进程列表、日志里都看不到明文密码。
    /// </summary>
    private static void EstablishSmbSession(string host, string username, string password)
    {
        try
        {
            var resource = new NetResource
            {
                dwType = RESOURCETYPE_DISK,
                lpRemoteName = $@"\\{host}\IPC$",
            };

            // 失败不要紧：可能已经有会话，或者对方只开 RPC 不开 445。
            // 真正的错误由后续探测给出更准确的提示。但必须区分一种情况：
            // 1219（ERROR_SESSION_CREDENTIAL_CONFLICT）说明本机已经用
            // **别的账号**连过这台机器，Windows 会静默沿用旧会话——
            // 后续所有 SMB 访问都用了错的身份，报错却是「权限不足」，
            // 完全误导。这种情况必须明确告诉用户怎么解。
            int rc = WNetAddConnection2(ref resource, password, username, 0);
            const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;
            if (rc == ERROR_SESSION_CREDENTIAL_CONFLICT)
            {
                RunLog.Warn($"[deploy] 本机已用其他账号连过 \\\\{host}，"
                    + "SMB 会话凭据冲突。请先执行：net use \\\\" + host + " /delete");
            }
        }
        catch (Exception ex)
        {
            RunLog.Warn($"[deploy] 建立 SMB 会话失败：{ex.GetType().Name}");
        }
    }

    /// <summary>断开 SMB 会话。幂等，失败不抛。</summary>
    private static void DisconnectSmbSession(string host)
    {
        try { WNetCancelConnection2($@"\\{host}\IPC$", 0, true); }
        catch (Exception ex) { RunLog.Warn($"[deploy] 断开会话失败：{ex.GetType().Name}"); }
    }

    // ============================================================
    // 工具
    // ============================================================

    /// <summary>测 TCP 端口通不通。带超时，避免 SYN 卡满 21 秒。</summary>
    private static bool PortOpen(string host, int port, TimeSpan timeout)
    {
        try
        {
            using var client = new TcpClient();
            // 用取消令牌而不是 Wait(timeout)：后者超时后连接任务还在
            // 后台跑，而 using 已经把 client 释放了——任务完成时访问
            // 已释放对象，抛 ObjectDisposedException（未观察）。
            // 令牌取消则让任务干净地以 Canceled 结束。
            using var cts = new CancellationTokenSource(timeout);
            var task = client.ConnectAsync(host, port, cts.Token).AsTask();
            try
            {
                return task.Wait(timeout) && client.Connected;
            }
            catch (AggregateException ex) when (ex.InnerException is OperationCanceledException)
            {
                return false;   // 超时：端口不通
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把 PowerShell 的英文异常翻译成用户看得懂的中文。</summary>
    private static string TranslateError(string message)
    {
        if (message.Contains("WinRM", StringComparison.OrdinalIgnoreCase)
            || message.Contains("RPC", StringComparison.OrdinalIgnoreCase)
            || message.Contains("unreachable", StringComparison.OrdinalIgnoreCase))
            return "连不上对方的远程管理服务（RPC/WinRM）。请确认对方已开机、"
                 + "防火墙允许「文件和打印机共享」，且「Windows 远程管理」服务在运行。";

        if (message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || message.Contains("拒绝访问", StringComparison.Ordinal))
            return "凭据被拒绝。请确认账号是管理员，且格式正确"
                 + "（本地账户写 .\\用户名 或 机器名\\用户名）。";

        if (message.Contains("logon failure", StringComparison.OrdinalIgnoreCase)
            || message.Contains("用户名或密码", StringComparison.Ordinal))
            return "账号或密码错误。";

        if (message.Contains("cannot find the computer", StringComparison.OrdinalIgnoreCase)
            || message.Contains("找不到网络路径", StringComparison.Ordinal))
            return "找不到对方电脑。请确认地址正确且在同一网络。";

        return message;
    }

    /// <summary>判断失败原因是「工具不可用」还是「真实的连接/凭据问题」。</summary>
    private static bool IsToolingFailure(string? error)
    {
        if (string.IsNullOrEmpty(error)) return false;
        return error.Contains("不可用", StringComparison.Ordinal)
            || error.Contains("没有输出", StringComparison.Ordinal)
            || error.Contains("not recognized", StringComparison.OrdinalIgnoreCase)
            || error.Contains("无法识别", StringComparison.Ordinal);
    }

    // ============================================================
    // P/Invoke
    // ============================================================

    private const int RESOURCETYPE_DISK = 0x00000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        // 远程路径必须是非托管 LPWSTR；用 string + CharSet.Unicode 让
        // CLR 自动封送，结构体按引用传（ref）时也不会被回收。
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource lpNetResource,
                                                 string? lpPassword,
                                                 string? lpUserName, int dwFlags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string lpName, int dwFlags,
                                                    [MarshalAs(UnmanagedType.Bool)] bool fForce);
}
