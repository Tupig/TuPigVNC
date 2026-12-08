using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 命令行参数解析。逐条对照 <c>src/vncviewer/vncviewer.cxx</c> 的 main 循环：
/// <list type="bullet">
/// <item><c>host</c> / <c>host:display</c> / <c>host::port</c> —— 直接连接</item>
/// <item><c>*.tigervnc</c> 等含路径分隔符的参数 —— 当作配置文件载入</item>
/// <item><c>-listen [port]</c> —— 监听模式，等服务器反向连入</item>
/// <item><c>-via &lt;gateway&gt;</c> —— 经 SSH 网关建隧道</item>
/// <item><c>-h</c>/<c>--help</c>、<c>-v</c>/<c>--version</c></item>
/// </list>
/// 其他 <c>-参数</c> 原版交给 <c>core::Configuration::handleParamArg</c> 覆盖配置；
/// 本版不修改原生全局配置，遇到未知参数明确报错而不是静默忽略。
/// </summary>
public sealed record CommandLineOptions
{
    /// <summary>要连接的服务器地址（含 <c>:display</c> 或 <c>::port</c>）。</summary>
    public string? Server { get; init; }

    /// <summary>要载入的配置文件路径。</summary>
    public string? ConfigFile { get; init; }

    /// <summary>是否进入监听模式（等服务器反向连入）。</summary>
    public bool Listen { get; init; }

    /// <summary>监听端口，默认 5500（原版行为）。</summary>
    public int ListenPort { get; init; } = 5500;

    /// <summary>SSH 网关主机（<c>-via</c>）。</summary>
    public string? Via { get; init; }

    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }

    /// <summary>解析失败时的中文说明；成功时为 null。</summary>
    public string? Error { get; init; }

    public static CommandLineOptions Parse(IReadOnlyList<string> args)
    {
        string? server = null;
        string? configFile = null;
        string? via = null;
        bool listen = false;
        int listenPort = 5500;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];

            switch (arg)
            {
                case "-h" or "--help":
                    return new CommandLineOptions { ShowHelp = true };
                case "-v" or "--version":
                    return new CommandLineOptions { ShowVersion = true };
                case "-via" or "--via":
                    if (i + 1 >= args.Count)
                        return new CommandLineOptions { Error = "-via 后面需要网关主机名。" };
                    // 下一个参数是选项的话说明网关根本没给（-via -listen）。
                    // 无条件吞掉会把 -listen/-h 当成主机名，既没提示缺参数，
                    // 又静默丢掉了用户真正想要的操作。
                    if (args[i + 1].StartsWith('-') && args[i + 1].Length > 1)
                        return new CommandLineOptions { Error = "-via 后面需要网关主机名。" };
                    via = args[++i];
                    continue;
                case "-listen" or "--listen":
                    listen = true;
                    // 端口是可选的：下一个参数是纯数字才当作端口。
                    if (i + 1 < args.Count && IsPort(args[i + 1]))
                        listenPort = int.Parse(args[++i]);
                    continue;
            }

            if (arg.StartsWith('-') && arg.Length > 1)
                return new CommandLineOptions
                {
                    Error = $"无法识别的参数「{arg}」。本版不支持用命令行覆盖原生配置项，" +
                            $"请在界面里设置，或用 -h 查看支持的形式。",
                };

            // 含路径分隔符的参数当作配置文件（原版 potentiallyLoadConfigurationFile）。
            // 带 .tigervnc 扩展名的也算：在配置文件所在目录下直接跑
            // `TuPigVNC.exe my.tigervnc` 是最自然的用法，只认分隔符的话
            // 会被当成服务器地址，然后报一个完全无关的 DNS 错误。
            if (arg.Contains('/') || arg.Contains('\\') || arg.Contains('=')
                || arg.EndsWith(".tigervnc", StringComparison.OrdinalIgnoreCase))
            {
                if (configFile is not null)
                    return new CommandLineOptions { Error = "只能指定一个配置文件。" };
                configFile = arg;
                continue;
            }

            if (server is not null)
                return new CommandLineOptions { Error = $"多余的参数「{arg}」；只能指定一个服务器地址。" };

            // 地址里显式写了端口就必须是合法端口：host::port 或 host:display。
            // 不校验的话，host:99999 会一路走到 TCP 连接，最后报一个
            // 跟参数完全无关的网络错误，用户根本不知道是地址写错了。
            //
            // 两种写法的合法范围不同，必须分开判：
            //   host::port    —— 直接端口，1..65535
            //   host:display  —— 显示号，0..59535（0 是合法显示号，
            //                    换算成 5900 端口；老写法 host:0 很常见）
            if (TrySplitExplicitPort(arg, out string hostPart, out string portText,
                                     out bool isDirectPort))
            {
                bool ok = isDirectPort
                    ? IsPort(portText)
                    : IsDisplay(portText);
                if (!ok)
                    return new CommandLineOptions
                    {
                        Error = isDirectPort
                            ? $"端口「{portText}」超出 1-65535 范围（地址：{arg}）。"
                            : $"显示号「{portText}」超出 0-59635 范围（地址：{arg}）。",
                    };
                if (hostPart.Length == 0)
                    return new CommandLineOptions { Error = $"地址「{arg}」缺少主机名。" };
            }

            server = arg;
        }

        // 同时指定 -via 和 -listen 毫无意义（原版明确报错）。
        if (listen && via is not null)
            return new CommandLineOptions { Error = "-listen 和 -via 不能同时使用。" };

        if (listen)
        {
            // 监听模式下位置参数只能是端口。但配置文件（含路径分隔符
            // 或 = 的）不算——它已经在上面进了 configFile 分支。
            if (server is not null && !IsPort(server))
                return new CommandLineOptions { Error = $"-listen 只接受端口号，收到「{server}」。" };
            if (server is not null && IsPort(server))
                listenPort = int.Parse(server);
            // 带上配置文件：-listen 之前可能已经解析过 *.tigervnc，
            // 只返回 Listen/ListenPort 的话调用方拿不到它，用户指定的
            // 配置会被静默丢弃（不会报错，只是不生效——最难排查那种）。
            return new CommandLineOptions
            {
                Listen = true,
                ListenPort = listenPort,
                ConfigFile = configFile,
            };
        }

        return new CommandLineOptions { Server = server, ConfigFile = configFile, Via = via };
    }

    /// <summary>直接端口的合法范围：1-65535。</summary>
    private static bool IsPort(string value) =>
        value.Length is > 0 and <= 5 && value.All(char.IsAsciiDigit) && int.TryParse(value, out int port)
        && port is > 0 and <= 65535;

    /// <summary>
    /// 显示号的合法范围：0-59635（端口 = 5900 + 显示号，不能超过 65535）。
    /// 显示号 0 是合法的（就是默认端口 5900），不能和直接端口共用
    /// <see cref="IsPort"/>——那样 host:0 会被当成非法地址拒绝。
    /// </summary>
    private static bool IsDisplay(string value) =>
        value.Length is > 0 and <= 5 && value.All(char.IsAsciiDigit) && int.TryParse(value, out int display)
        && display is >= 0 and <= 65535 - 5900;

    /// <summary>
    /// 拆出地址里「显式指定的端口」。
    /// 支持 <c>host::port</c>（双冒号，直接端口）和 <c>host:display</c>（显示号）。
    /// 没有冒号、或末尾不是纯数字时返回 false（交给后续解析）。
    /// IPv6 字面量（含多个冒号）不在此处理，视为无需校验。
    /// </summary>
    /// <param name="isDirectPort">
    /// true 表示 <paramref name="portText"/> 是直接端口（<c>::</c> 写法），
    /// false 表示是显示号（单冒号写法）。两者合法范围不同，调用方必须分开校验。
    /// </param>
    private static bool TrySplitExplicitPort(string address, out string host,
                                             out string portText, out bool isDirectPort)
    {
        host = address;
        portText = "";
        isDirectPort = false;

        if (string.IsNullOrEmpty(address)) return false;

        // 方括号 IPv6 字面量必须先处理：方括号里本身就有 `::`，
        // 直接走下面的双冒号分支会把 `]` 后面的内容（甚至方括号内的
        // 尾段）误当成端口。例如 [::1] 会被拆成 host="[:" port="1]"，
        // 然后报「端口 1] 越界」——标准 IPv6 写法连不上。
        if (address[0] == '[')
        {
            int close = address.IndexOf(']');
            if (close < 0) return false;   // 方括号不闭合，交给后续解析报错
            host = address[..(close + 1)]; // 含方括号，只用于判断非空
            // `]` 后没有内容 → 纯 IPv6 无显式端口，无需校验。
            if (close + 1 >= address.Length) return false;
            // `]` 后必须是 `:port`，否则不是合法端口写法。
            if (address[close + 1] != ':') return false;
            int numStart = close + 2;
            // `]::port` 是显式端口；`]:display` 是显示号。跳过的是
            // **第一个**冒号，第二个才是「这是端口」的标志。
            // 原实现只跳一个冒号，[::1]::5900 会得到 ":5900" 被拒。
            if (numStart < address.Length && address[numStart] == ':')
            {
                isDirectPort = true;
                numStart++;
            }
            portText = address[numStart..];
            return portText.Length > 0;
        }

        // 双冒号形式：host::port
        int doubleColon = address.LastIndexOf("::", StringComparison.Ordinal);
        if (doubleColon > 0)
        {
            // 多个双冒号说明是 IPv6，不在这里校验。
            if (address.IndexOf("::", StringComparison.Ordinal) != doubleColon) return false;
            host = address[..doubleColon];
            portText = address[(doubleColon + 2)..];
            isDirectPort = true;
            return portText.Length > 0;
        }

        // 单冒号形式：host:display，且主机部分不能再有冒号（否则是 IPv6）
        int colon = address.LastIndexOf(':');
        if (colon <= 0) return false;
        if (address[..colon].Contains(':')) return false;

        host = address[..colon];
        portText = address[(colon + 1)..];
        isDirectPort = false;
        return portText.Length > 0;
    }

    /// <summary>帮助文本。对照原版 usage()，只列本版实际支持的形式。</summary>
    public static string HelpText(string programName) => new StringBuilder()
        .AppendLine()
        .AppendLine($"用法：{programName} [参数] [主机][:显示号]")
        .AppendLine($"      {programName} [参数] [主机][::端口]")
        .AppendLine($"      {programName} [参数] -listen [端口]")
        .AppendLine($"      {programName} [参数] [.tigervnc 配置文件]")
        .AppendLine()
        .AppendLine("参数：")
        .AppendLine("  -listen [端口]   监听模式，等待 VNC 服务器反向连入（默认端口 5500）")
        .AppendLine("  -via <网关>      经 SSH 网关建立隧道；需要 OpenSSH 和已配置的密钥")
        .AppendLine("  -h, --help       显示本帮助")
        .AppendLine("  -v, --version    显示版本号")
        .AppendLine()
        .AppendLine("显示号与端口：主机:1 表示 5901 端口；主机::5901 直接指定端口。")
        .ToString();
}
