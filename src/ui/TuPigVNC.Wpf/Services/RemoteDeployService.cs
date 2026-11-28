using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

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

        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(20);

        // 第 1 步：建立 SMB 会话。密码在 NETRESOURCE 结构体里（内存），
        // 后续所有命令复用这个会话，不需要再传凭据。
        // 失败也不立刻返回——某些环境下 SMB 不通但 RPC 能通，
        // 让后面的探测给出更准确的错误。
        EstablishSmbSession(host, username, password);

        try
        {
            // 第 2 步：PowerShell 优先。
            var info = ProbeViaPowerShell(host, limit);

            // 第 3 步：PowerShell 是「工具不可用」时，回退 wmic。
            // 凭据错误这类业务失败换工具也没用，直接返回。
            if (!info.Reachable && IsToolingFailure(info.Error))
            {
                var fallback = ProbeViaWmic(host, limit);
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
    private static RemoteSystemInfo ProbeViaPowerShell(string host, TimeSpan limit)
    {
        const string script = """
            $ErrorActionPreference = 'Stop'
            try {
                $os = Get-CimInstance -ComputerName $env:TUPIGVNC_HOST -ClassName Win32_OperatingSystem -ErrorAction Stop |
                      Select-Object -First 1
                [ordered]@{
                    ok          = $true
                    Caption     = [string]$os.Caption
                    Version     = [string]$os.Version
                    Arch        = [string]$os.OSArchitecture
                    ProductType = [int]$os.ProductType
                } | ConvertTo-Json -Compress
            } catch {
                [ordered]@{ ok = $false; error = $_.Exception.Message } | ConvertTo-Json -Compress
            }
            """;

        var result = RunTool("powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-Command", script },
            new Dictionary<string, string> { ["TUPIGVNC_HOST"] = host },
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
    private static RemoteSystemInfo ProbeViaWmic(string host, TimeSpan limit)
    {
        var result = RunTool("wmic.exe",
            new[] { $"/node:\"{host}\"", "os", "get",
                    "Caption,Version,OSArchitecture,ProductType", "/format:list" },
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
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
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
            // 真正的错误由后续探测给出更准确的提示。
            WNetAddConnection2(ref resource, password, username, 0);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[deploy] 建立 SMB 会话失败：{ex.GetType().Name}");
        }
    }

    /// <summary>断开 SMB 会话。幂等，失败不抛。</summary>
    private static void DisconnectSmbSession(string host)
    {
        try { WNetCancelConnection2($@"\\{host}\IPC$", 0, true); }
        catch (Exception ex) { Debug.WriteLine($"[deploy] 断开会话失败：{ex.GetType().Name}"); }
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
            var task = client.ConnectAsync(host, port);
            return task.Wait(timeout) && client.Connected;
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
