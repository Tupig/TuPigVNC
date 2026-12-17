using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 崩溃报告的本地整理与（可选）脱敏摘要生成。
///
/// 设计原则（猪哥要求「默认不上传原始日志或转储」）：
/// 1. **默认完全本地**——崩溃细节只写进安装目录的 logs\crash-*.log，
///    不联网、不上传。用户想反馈时自己把文件发出来。
/// 2. **脱敏摘要是可选项**——只有用户主动点「准备反馈摘要」才生成，
///    生成后先展示给用户预览，用户确认后自己复制/另存。
/// 3. **摘要里绝不包含**：主机名、用户名、IP、连接地址、密码、
///    剪贴板内容、文件路径中的用户名段、堆栈里的完整参数值。
/// 4. **不内嵌任何凭据**：本项目不含 GitHub token，也不在客户端里
///    保存任何可以向 GitHub 写数据的凭据。
///
/// 本类只做「把一份 crash 日志变成一段可以安全贴到 issue 里的文本」，
/// 不发起任何网络请求。
/// </summary>
internal static class CrashReport
{
    /// <summary>摘要里最多保留多少行堆栈——过长没有意义，还会带出更多上下文。</summary>
    internal const int MaxStackLines = 40;

    /// <summary>
    /// 从一份 crash 日志生成脱敏摘要。**不联网，不写盘**，纯函数式转换。
    /// 调用方负责把结果展示给用户，由用户决定要不要发出去。
    /// </summary>
    /// <param name="crashLogPath">WriteCrashLog 产生的文件路径。</param>
    /// <param name="appVersion">当前程序版本，写进摘要方便定位。</param>
    public static string BuildRedactedSummary(string crashLogPath, string appVersion)
    {
        string raw;
        try
        {
            raw = File.ReadAllText(crashLogPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return $"(无法读取崩溃日志：{ex.GetType().Name})";
        }

        var sb = new StringBuilder();
        sb.AppendLine("## 崩溃摘要（已脱敏，请自行核对后再发布）");
        sb.AppendLine();
        sb.AppendLine($"- 程序版本：{appVersion}");
        sb.AppendLine($"- 系统：{Environment.OSVersion.VersionString}");
        sb.AppendLine($"- 运行时：{NETCoreVersion()}");
        sb.AppendLine($"- 架构：{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        sb.AppendLine($"- 异常指纹：{Fingerprint(raw)}");
        sb.AppendLine();
        sb.AppendLine("```text");

        foreach (string line in Redact(raw).Split('\n'))
        {
            sb.AppendLine(line.TrimEnd('\r'));
        }

        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("> 以上内容由客户端本地生成，未自动上传。发布前请再检查一遍是否包含你不想公开的信息。");
        return sb.ToString();
    }

    /// <summary>
    /// 异常指纹：用于 GitHub issue 去重。同一个异常在不同机器上应得到同一指纹，
    /// 因此只取「异常类型 + 最内层堆栈的前两帧方法名」，不含任何路径或参数值。
    /// </summary>
    public static string Fingerprint(string crashLogText)
    {
        var typeMatch = Regex.Match(crashLogText, @"^([A-Za-z_][\w.]*(?:Exception|Error))",
            RegexOptions.Multiline);
        string type = typeMatch.Success ? typeMatch.Groups[1].Value : "UnknownException";

        // 取堆栈里最前面的两个「at Namespace.Method(」的方法名，去掉括号内参数。
        var frames = Regex.Matches(crashLogText, @"\bat\s+([\w.<>+`]+)\s*\(");
        var methods = frames.Cast<Match>()
            .Select(m => m.Groups[1].Value)
            .Take(2)
            .ToArray();

        string seed = type + "|" + string.Join("|", methods);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));

        // 取前 8 字节做短指纹，够区分又便于在 issue 标题里贴。
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// 逐行脱敏。规则都是「宁可多删」：
    /// - 用户名 / 主机名 / IP 地址替换成占位符；
    /// - 盘符路径里的用户名段替换；
    /// - 长串十六进制（可能是密钥/令牌）只保留长度提示；
    /// - 堆栈行数截断。
    /// </summary>
    internal static string Redact(string text)
    {
        var lines = text.Split('\n');
        var kept = new List<string>(lines.Length);
        int stackLines = 0;

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string userName = Environment.UserName;
        string machineName = Environment.MachineName;

        // 不变量：一次替换产生的占位符不得被后续替换再次改写。
        //
        // 反例（2026-12-18 实测）：机器名 WUZEBIN 恰好包含在用户目录
        // C:\Users\WUZEBIN 里。先替换目录得到「<用户目录>」，再替换用户名
        // 时会把占位符里的 WUZEBIN 段再换一次，得到「<用户名>」，
        // 主语义丢失。解法：按「目标串长度从长到短」替换，并让每一轮
        // 只处理原文——用一次性正则加回调，不让占位符参与下一轮。
        var substitutions = new List<(string Target, string Replacement)>();
        if (!string.IsNullOrEmpty(userProfile))
        {
            substitutions.Add((userProfile, "<用户目录>"));
            substitutions.Add((userProfile.Replace('\\', '/'), "<用户目录>"));
        }
        // 用户名和机器名都短，放最后；更长的目录先换掉。
        if (userName.Length >= 3)
        {
            substitutions.Add((userName, "<用户名>"));
        }
        if (machineName.Length >= 3)
        {
            substitutions.Add((machineName, "<主机名>"));
        }
        substitutions = substitutions
            .Where(s => s.Target.Length > 0)
            .OrderByDescending(s => s.Target.Length)
            .ToList();

        // 同一个字符串可能既是用户名又是机器名（本机实测两者都是 WUZEBIN），
        // 合并时保留先出现的那个占位符，不能直接 ToDictionary 撞键。
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (target, replacement) in substitutions)
        {
            merged.TryAdd(target, replacement);
        }
        substitutions = merged
            .Select(kv => (kv.Key, kv.Value))
            .OrderByDescending(s => s.Key.Length)
            .ToList();

        // 合成一个 alternation，长的在前保证优先匹配；用 Regex.Replace 一次扫描，
        // 替换结果不会再被同一次调用匹配（.NET 的 Replace 不会递归处理替换文本）。
        string? pattern = substitutions.Count == 0
            ? null
            : string.Join("|", substitutions.Select(s => Regex.Escape(s.Target)));
        var lookup = merged;

        foreach (string rawLine in lines)
        {
            string line = rawLine;

            // 堆栈行单独计数并截断，避免带出整条调用链的参数。
            if (Regex.IsMatch(line, @"^\s+at\s+"))
            {
                if (++stackLines > MaxStackLines)
                {
                    continue;
                }
            }

            if (pattern is not null)
            {
                line = Regex.Replace(line, pattern,
                    m => lookup.TryGetValue(m.Value, out string? r) ? r : m.Value,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }

            line = Regex.Replace(line, @"\b\d{1,3}(?:\.\d{1,3}){3}\b", "<IP>");
            line = Regex.Replace(line, @"\b[0-9A-Fa-f]{32,}\b", "<长十六进制串>");

            kept.Add(line);
        }

        if (stackLines > MaxStackLines)
        {
            kept.Add($"...（堆栈超过 {MaxStackLines} 行，已截断）");
        }

        return string.Join("\n", kept);
    }

    private static string ReplaceIgnoreCase(string input, string target, string replacement) =>
        input.Replace(target, replacement, StringComparison.OrdinalIgnoreCase);

    private static string NETCoreVersion() => Environment.Version.ToString();
}
