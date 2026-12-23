namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 文本行尾归一化。
///
/// <para><b>为什么单独一个文件</b>：<c>WindowsClipboard</c> 只依赖
/// <c>ClipboardBridge.NormalizeLineEndings</c> 这一个方法，但
/// <c>ClipboardBridge</c> 本身依赖 <c>VncSession</c>（在另一个程序集），
/// 于是「只测剪贴板写入」就得把整个 WPF 层的依赖链拖进测试工程。
/// 把这一个无状态的方法独立出来，两个使用者都引用它，
/// 测试也能只编译真正要测的那部分 —— <b>不复制逻辑</b>。</para>
///
/// <para><b>语义</b>：CRLF 和 CR 都归一成 LF。写入 Win32 剪贴板时
/// 再把 LF 换回 CRLF（UnicodeText 格式要求 CRLF）。
/// 归一化的目的：让「同样的内容」有唯一的字节表示，
/// 否则防回环的哈希会因为行尾不同而对不上。</para>
/// </summary>
internal static class LineEndings
{
    /// <summary>CRLF / CR → LF。</summary>
    public static string Normalize(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n');
}
