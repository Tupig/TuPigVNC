using System.Runtime.InteropServices;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>在同一次 Win32 剪贴板独占访问内完成校验和修改。</summary>
internal static class WindowsClipboard
{
    private const uint UnicodeText = 13;
    internal sealed record Ownership(IntPtr Window, uint Sequence, uint Format, byte[] Marker, string Text);

    internal static bool TryWrite(IntPtr window, string text, uint? expectedSequence, out Ownership? ownership)
        => TryWrite(window, text, null, null, expectedSequence, out ownership);

    /// <summary>
    /// 写剪贴板，可带富格式（RTF / HTML）。
    ///
    /// <para><b>不变量（可判定）：</b>文本和归属标记在同一次
    /// <c>OpenClipboard</c> 独占访问内写入；富格式写入失败时，
    /// 已写好的纯文本仍可用。Win32 剪贴板不支持事务，
    /// 因此不能承诺富格式一定全部写入。</para>
    ///
    /// <para><b>纯文本永远写</b>：富格式是可选增强，纯文本是保底。
    /// 远端只给纯文本、或富格式取失败，都按纯文本落地，
    /// 任何程序都粘得出来。</para>
    ///
    /// <para><b>归属标记（marker）照旧写</b>：防回环靠它判断
    /// 「这次写入是不是本会话干的」。</para>
    ///
    /// <param name="rtf">RTF 字节（可空）。</param>
    /// <param name="html">HTML 字节（可空）。</param>
    internal static bool TryWrite(IntPtr window, string text,
        byte[]? rtf, byte[]? html, uint? expectedSequence, out Ownership? ownership)
    {
        ownership = null;
        if (window == IntPtr.Zero || text.Contains('\0')) return false;
        uint format = RegisterClipboardFormatW("TuPigVNC.RemoteClipboard.WriteId");
        uint rtfFormat = RegisterClipboardFormatW("Rich Text Format");
        uint htmlFormat = RegisterClipboardFormatW("HTML Format");
        if (format == 0) return false;
        string normalized = LineEndings.Normalize(text);
        byte[] marker = Guid.NewGuid().ToByteArray();
        IntPtr textMemory = IntPtr.Zero, markerMemory = IntPtr.Zero;
        IntPtr rtfMemory = IntPtr.Zero, htmlMemory = IntPtr.Zero;
        try
        {
            textMemory = Allocate(Encoding.Unicode.GetBytes(normalized.Replace("\n", "\r\n") + '\0'));
            markerMemory = Allocate(marker);
            if (rtf is { Length: > 0 }) rtfMemory = Allocate(rtf);
            if (html is { Length: > 0 }) htmlMemory = Allocate(html);
            if (textMemory == IntPtr.Zero || markerMemory == IntPtr.Zero || !TryOpen(window)) return false;
            try
            {
                if (expectedSequence is { } expected && (expected == 0 || GetClipboardSequenceNumber() != expected))
                    return false;
                if (!EmptyClipboard()) return false;
                if (!Transfer(UnicodeText, ref textMemory) || !Transfer(format, ref markerMemory))
                {
                    // Win32 无回滚：不保留半写入的数据，也不记录归属。
                    EmptyClipboard();
                    return false;
                }
                /* 富格式是**可选**的：写失败不能把已经写好的纯文本也弄没。
                   最好的情况是「纯文本 + 部分富格式」，这仍然可粘。
                   只在有数据时才写，且失败不致命。 */
                if (rtfMemory != IntPtr.Zero) Transfer(rtfFormat, ref rtfMemory);
                if (htmlMemory != IntPtr.Zero) Transfer(htmlFormat, ref htmlMemory);
            }
            finally { CloseClipboard(); }

            // CloseClipboard 会提交更新并推进序号。重新拿锁后先确认
            // 仍是这次写入，不能直接把别的程序的新序号记在本会话名下。
            if (OpenClipboard(window))
            {
                try
                {
                    uint sequence = GetClipboardSequenceNumber();
                    var candidate = new Ownership(window, sequence, format, marker, normalized);
                    if (sequence != 0 && Matches(candidate) && GetClipboardSequenceNumber() == sequence)
                        ownership = candidate;
                }
                finally { CloseClipboard(); }
            }
            return true;
        }
        finally
        {
            if (textMemory != IntPtr.Zero) GlobalFree(textMemory);
            if (markerMemory != IntPtr.Zero) GlobalFree(markerMemory);
            // 没被 Transfer 出去的（写失败或压根没写）要自己释放。
            if (rtfMemory != IntPtr.Zero) GlobalFree(rtfMemory);
            if (htmlMemory != IntPtr.Zero) GlobalFree(htmlMemory);
        }
    }

    internal static void ClearIfOwned(Ownership ownership)
    {
        if (!TryOpen(ownership.Window)) return;
        try
        {
            if (GetClipboardSequenceNumber() == ownership.Sequence && Matches(ownership) &&
                GetClipboardSequenceNumber() == ownership.Sequence)
                EmptyClipboard();
        }
        finally { CloseClipboard(); }
    }

    private static bool Matches(Ownership ownership)
    {
        if (GetClipboardOwner() != ownership.Window ||
            !Read(ownership.Format, ownership.Marker.Length, bytes => bytes.AsSpan().SequenceEqual(ownership.Marker)))
            return false;
        int limit = checked((ownership.Text.Length * 2 + 1) * sizeof(char));
        return Read(UnicodeText, limit, bytes =>
        {
            string text = Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1);
            int terminator = text.IndexOf('\0');
            return terminator >= 0 && LineEndings.Normalize(text[..terminator]) == ownership.Text;
        });
    }

    private static bool TryOpen(IntPtr window)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(window)) return true;
            if (attempt < 4) Thread.Sleep(10 * (attempt + 1));
        }
        return false;
    }

    private static bool Read(uint format, int limit, Func<byte[], bool> matches)
    {
        IntPtr memory = GetClipboardData(format);
        if (memory == IntPtr.Zero) return false;
        int size = (int)Math.Min((ulong)GlobalSize(memory), (ulong)limit);
        if (size == 0) return false;
        IntPtr address = GlobalLock(memory);
        if (address == IntPtr.Zero) return false;
        try
        {
            byte[] bytes = new byte[size];
            Marshal.Copy(address, bytes, 0, size);
            return matches(bytes);
        }
        finally { GlobalUnlock(memory); }
    }

    private static IntPtr Allocate(byte[] bytes)
    {
        IntPtr memory = GlobalAlloc(2, (nuint)bytes.Length); // GMEM_MOVEABLE
        if (memory == IntPtr.Zero) return IntPtr.Zero;
        IntPtr address = GlobalLock(memory);
        if (address == IntPtr.Zero) { GlobalFree(memory); return IntPtr.Zero; }
        try { Marshal.Copy(bytes, 0, address, bytes.Length); }
        finally { GlobalUnlock(memory); }
        return memory;
    }

    private static bool Transfer(uint format, ref IntPtr memory)
    {
        if (SetClipboardData(format, memory) == IntPtr.Zero) return false;
        memory = IntPtr.Zero; // 成功后由系统释放。
        return true;
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr memory);
}
