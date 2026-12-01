using System.IO;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 应用目录布局的唯一事实来源。
///
/// 为什么需要集中：安装后 exe 在 <c>{app}\bin\TuPigVNC.exe</c>，
/// 而安装脚本把用户数据放在 <c>{app}\User\</c>、日志放在
/// <c>{app}\logs\</c>——都在 exe 的上一级。绿色版解压即用时 exe 就在
/// 根目录，数据/日志放同级。两处（RunLog、HistoryStore、配置对话框）
/// 各写一份「exe 在 bin 下就往上一级」的逻辑，迟早会走样。
///
/// 全部走这里，改一处即全局生效。
/// </summary>
internal static class AppPaths
{
    /// <summary>
    /// 应用根目录：exe 在 <c>bin\</c> 子目录（安装布局）时取上一级，
    /// 否则就是 exe 所在目录（绿色版）。
    /// </summary>
    public static string RootDir
    {
        get
        {
            string exeDir = AppContext.BaseDirectory.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return ResolveRoot(exeDir);
        }
    }

    /// <summary>
    /// 由 exe 目录推应用根目录：目录名是 <c>bin</c>（不区分大小写）时
    /// 取上一级，否则原样返回。
    /// </summary>
    internal static string ResolveRoot(string exeDir)
    {
        string trimmed = exeDir.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(Path.GetFileName(trimmed), "bin", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrEmpty(parent))
                return parent;
        }
        // 裸盘符（如 exe 解压到 E:\ 根目录，exeDir="E:\" 被削成 "E:"）：
        // 必须补回分隔符。"E:" 是「盘符相对路径」，Path.Combine("E:","logs")
        // 得到 "E:logs"——相对当前工作目录，不是 E:\logs，历史和日志会
        // 落到错误位置（用户看到「记录丢了」）。
        if (trimmed.Length == 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0]))
            return trimmed + Path.DirectorySeparatorChar;
        return trimmed;
    }

    /// <summary>安装目录下的 logs\（日志）。</summary>
    public static string LogDir => Path.Combine(RootDir, "logs");

    /// <summary>安装目录下的 User\（历史、配置）。</summary>
    public static string UserDir => Path.Combine(RootDir, "User");
}
