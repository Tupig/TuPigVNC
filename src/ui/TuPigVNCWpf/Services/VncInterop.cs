using System.Runtime.InteropServices;
using System.Text;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// vnc_connect 的返回码（与 VncAbi.h 文件头约定一致）。
/// </summary>
internal enum VncConnectResult
{
    Ok = 0,
    InvalidArgument = -1,
    NetworkError = -2,
    HandshakeFailed = -3,
    AuthenticationFailed = -4,
    InternalError = -5,
    /// <summary>用户主动取消连接（#39）。不是故障，界面不应报错。</summary>
    Cancelled = -6,
}

internal static class VncConnectResultText
{
    /// <summary>
    /// 把连接结果枚举翻成中文。
    ///
    /// 为什么要这一层：连接失败时界面上原来显示的是
    /// <c>连接失败（NetworkError）：...</c>——枚举名直接拼进中文句子，
    /// 普通用户看不懂 NetworkError / HandshakeFailed。错误详情（服务器
    /// 原文）仍由 <see cref="RfbErrorText.Localize"/> 负责，这里只翻译
    /// 分类名。
    /// </summary>
    public static string Describe(this VncConnectResult result) => result switch
    {
        VncConnectResult.Ok => "成功",
        VncConnectResult.InvalidArgument => "地址或端口无效",
        VncConnectResult.NetworkError => "网络连接失败",
        VncConnectResult.HandshakeFailed => "协议握手失败",
        VncConnectResult.AuthenticationFailed => "认证失败",
        VncConnectResult.InternalError => "程序内部错误",
        VncConnectResult.Cancelled => "已取消",
        _ => $"未知错误（{result}）",
    };
}

// ---- 回调签名（全部 Cdecl；字符串统一 UTF-8）----
// 所有回调都在核心 DLL 的内部网络线程上触发，前端必须自行切回 UI 线程。

/// <summary>
/// 核心日志回调。level：0=ERROR, 30=INFO, 100=DEBUG；
/// name 是日志源名（如 "VncSession"），msg 是日志正文。
/// 在核心内部线程上调用，前端必须自行切线程。
/// </summary>
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void LogCallback(IntPtr ud, int level,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string msg);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ServerInitCallback(IntPtr ud, int width, int height,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string? name,
    int bpp, int depth, int rs, int gs, int bs);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void FrameUpdateCallback(IntPtr ud, int x, int y, int w, int h);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ErrorCallback(IntPtr ud,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string? msg, int fatal);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int CredentialsCallback(IntPtr ud,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string? host, int secure,
    IntPtr user, UIntPtr userLen, IntPtr pass, UIntPtr passLen);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int VerifyCertCallback(IntPtr ud, uint status, IntPtr cert, UIntPtr len);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int VerifyHostkeyCallback(IntPtr ud, IntPtr key, UIntPtr len,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string? fp);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ClipboardCallback(IntPtr ud,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string? text);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ClipboardAnnounceCallback(IntPtr ud, int available);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ClipboardRequestCallback(IntPtr ud);

/// <summary>Apple 图片剪贴板：远端 PNG 回调。data 仅回调期间有效，必须当场拷贝。</summary>
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void AppleImageCallback(IntPtr ud, IntPtr data, UIntPtr len);

/// <summary>Apple 通道远端 RTF 回调（#48）。</summary>
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void AppleRtfCallback(IntPtr ud, IntPtr data, UIntPtr len);
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void AppleHtmlCallback(IntPtr ud, IntPtr data, UIntPtr len);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void CursorCallback(IntPtr ud, int width, int height,
    int hotX, int hotY, IntPtr rgba);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void CursorPosCallback(IntPtr ud, int x, int y);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void NameCallback(IntPtr ud,
    [MarshalAs(UnmanagedType.LPUTF8Str)] string? name);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void LedCallback(IntPtr ud, uint state);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ResizeCallback(IntPtr ud, int width, int height);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void BellCallback(IntPtr ud);

/// <summary>
/// 与 VncAbi.h 的 struct VncCallbacks 严格同布局：
/// void* ud + 15 个函数指针。字段顺序不能动。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VncCallbacks
{
    public IntPtr ud;
    public ServerInitCallback? on_server_init;
    public FrameUpdateCallback? on_frame_update;
    public ErrorCallback? on_error;
    public CredentialsCallback? on_credentials;
    public VerifyCertCallback? on_verify_cert;
    public VerifyHostkeyCallback? on_verify_hostkey;
    public ClipboardCallback? on_clipboard;
    public ClipboardAnnounceCallback? on_clipboard_announce;
    public ClipboardRequestCallback? on_clipboard_request;
    public CursorCallback? on_cursor;
    public CursorPosCallback? on_cursor_pos;
    public NameCallback? on_name;
    public LedCallback? on_led;
    public ResizeCallback? on_resize;
    public BellCallback? on_bell;
}

/// <summary>
/// TuPigVNCCore.dll 的原始 P/Invoke 声明。
/// 接口是纯 C ABI（const char* / int / void*），跨 DLL 边界只用基础类型。
/// </summary>
internal static class VncInterop
{
    private const string Dll = "TuPigVNCCore";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr vnc_create(ref VncCallbacks cb);

    /// <summary>挂全局核心日志回调（传 null 取消）。进程内设一次即可。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_log_callback(LogCallback? cb, IntPtr ud);

    /// <summary>设置核心日志级别：0=ERROR, 30=INFO, 100=DEBUG。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_log_level(int level);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_connect(IntPtr s,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string host, int port,
        [Out] byte[]? err, UIntPtr errLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_listen(IntPtr s, int port, int acceptTimeoutMs,
        [Out] byte[]? err, UIntPtr errLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    // 缝迁移第 4 步：产品已不再调用（VncSession.StartLoop 走托管驱动）。
    // 保留导入仅为兼容；第 6 步 ABI 瘦身时评估移除。
    public static extern void vnc_start_loop(IntPtr s);

    /* ==== 缝迁移第 3 步：托管驱动事件循环 ==== */
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int vnc_loop_prepare(IntPtr s);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int vnc_pump_once(IntPtr s, int timeoutMs);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void vnc_loop_complete(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_stop(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_destroy(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_framebuffer(IntPtr s, IntPtr data,
        int width, int height, int stride);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_send_key(IntPtr s, int systemKeyCode,
        uint keyCode, uint keySym);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_send_key_release(IntPtr s, int systemKeyCode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_send_pointer(IntPtr s, int x, int y,
        ushort buttonmask);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_refresh(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_shared(IntPtr s, int shared);

    // ---- 自动更新（阻塞，调用方负责放后台线程）----

    /// <summary>
    /// 原生 <c>VncReleaseInfo</c> 的镜像。
    ///
    /// **字段必须是字节数组，不能是 string**：
    /// 原生侧 <c>copyError</c>（VncAbi.cxx:30）是裸 <c>memcpy</c>，
    /// 写进去的是 release.version 的**原始 UTF-8 字节**。
    /// 用 <c>ByValTStr</c> 会让封送层按 <c>CharSet</c> 解码——默认 Ansi
    /// 即系统代码页（中文机 GBK），中文名字/描述直接乱码，纯英文碰巧
    /// 正常所以很难发现。
    ///
    /// 也不能改成 <c>CharSet.Unicode</c>：原生是 <c>char[]</c> 不是
    /// <c>wchar_t[]</c>，按 2 字节/字符读会整体错位。
    ///
    /// 正确做法：按字节收，再手动 UTF-8 解码（见 <see cref="ReadFixedUtf8"/>）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VncReleaseInfo
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public byte[]? version;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public byte[]? name;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public byte[]? publishedAt;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1024)] public byte[]? htmlUrl;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1024)] public byte[]? downloadUrl;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1024)] public byte[]? checksumUrl;
        public long size;
        public IntPtr notes;
        public UIntPtr notesCapacity;
    }

    /// <summary>把定长字节缓冲按 UTF-8 解到第一个 NUL 为止。</summary>
    internal static string ReadFixedUtf8(byte[]? buffer)
    {
        if (buffer is null || buffer.Length == 0) return "";
        int end = Array.IndexOf(buffer, (byte)0);
        if (end < 0) end = buffer.Length;
        return end == 0 ? "" : Encoding.UTF8.GetString(buffer, 0, end);
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_check_update(ref VncReleaseInfo info,
        [Out] byte[]? err, UIntPtr errLen);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_compare_versions(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? a,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? b);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_download_and_install(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string url,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? checksumUrl,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? version,
        [Out] byte[]? err, UIntPtr errLen);

    /* 下载进度回调：downloaded 已下载字节，total 总字节（0=未知），phase 0下载/1校验/2安装。 */
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void DownloadProgressFn(ulong downloaded, ulong total, int phase, IntPtr userdata);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_download_and_install_ex(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string url,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? checksumUrl,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? version,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? mirrorPrefix,
        DownloadProgressFn? progress, IntPtr userdata,
        [Out] byte[]? err, UIntPtr errLen);

    /* 请求取消正在进行的下载/校验。可从任意线程调用。 */
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_cancel_update();

    /* 清除取消标志。开始新下载前、起下载线程之前调用。 */
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_reset_update_cancel();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_request_clipboard(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_announce_clipboard(IntPtr s, int available);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_send_clipboard(IntPtr s,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    // ---- 富格式剪贴板 ----

    // [Out] 不能省：原生写入、托管回读的缓冲必须标 Out，否则封送层
    // 可能走「复制入 / 复制出」以外的路径（虽然对 blittable 的 byte[]
    // 当前实现是直接 pin，但那是实现细节，不该依赖）。
    // vnc_copy_frame 早就标了，这两处之前漏了。
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern UIntPtr vnc_get_clipboard_data(IntPtr s, int format,
        [Out] byte[]? buf, UIntPtr capacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint vnc_get_clipboard_formats(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_send_clipboard_data(IntPtr s, int format,
        byte[] data, UIntPtr len);

    // ---- Apple 图片剪贴板（实验性）----

    /// <summary>
    /// 发 PNG 图片给 Apple 对端（走私有 pasteboard 通道）。
    /// 返回 1=已发出；0=非 Apple 对端 / 通道未激活 / 入队失败 / 字节非 PNG。
    /// </summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_send_apple_image(IntPtr s, byte[] png, UIntPtr len);

    /// <summary>
    /// 注册远端 PNG 回调（事件循环线程触发，data 仅回调期间有效）。
    /// fn 传 null 取消注册。fn/ud 由原生侧持有，托管委托必须钉住防 GC。
    /// </summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_apple_image_callback(IntPtr s,
        AppleImageCallback? fn, IntPtr ud);

    [DllImport("TuPigVNCCore", EntryPoint = "vnc_send_apple_rtf")]
    internal static extern int vnc_send_apple_rtf(
        IntPtr handle,
        byte[] rtf, uint len);

    [DllImport("TuPigVNCCore", EntryPoint = "vnc_set_apple_rtf_callback")]
    internal static extern void vnc_set_apple_rtf_callback(
        IntPtr handle,
        AppleRtfCallback? fn, IntPtr ud);

    /// <summary>
    /// 注册远端 HTML 回调（#48）。旧核心无此符号时静默降级（不影响文本剪贴板）。
    /// </summary>
    [DllImport("TuPigVNCCore", EntryPoint = "vnc_set_apple_html_callback")]
    internal static extern void vnc_set_apple_html_callback(
        IntPtr s,
        AppleHtmlCallback? fn, IntPtr ud);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_encoding(IntPtr s, int encoding);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_compress_level(IntPtr s, int level);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_quality_level(IntPtr s, int level);

    // ---- 安全类型 ----

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int vnc_set_security_types(IntPtr s, string types);

    // [Out] 同理：原生写、托管读。
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_security_types([Out] byte[] buffer, UIntPtr capacity);

    // 必须 CharSet.Utf8，不能 Ansi。
    //
    // 头文件（VncAbi.h:234）约定 const char* 是 UTF-8，路径最终交给
    // GnuTLS 的 X509CA.setParam——它按 UTF-8 解释文件路径。
    // Ansi 会按系统 ACP（中文系统 GBK）编码，两边都碰巧是 ACP 时能跑，
    // 一旦路径含生僻字/emoji、或系统切到「UTF-8 beta」，CA 就加载失败，
    // 表现为 TLS 握手失败、且报错和路径完全无关。
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_x509_ca(IntPtr s,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_x509_crl(IntPtr s,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    // ---- 音频 ----

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_audio_enabled(IntPtr s, int enabled);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_audio_available(IntPtr s);

    // ---- 网络统计 ----

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_get_stats(IntPtr s,
        out uint updates, out uint pixels, out uint bytes, out ulong bitsPerSecond);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_get_extended_stats(IntPtr s,
        out uint rttMs, out uint frameGapMs, out uint droppedFrames,
        out uint rttUnsupported);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_get_clipboard_reception(IntPtr s,
        out uint serverCutTextCount, out uint notifyCount,
        out uint provideCount, out uint capsReceived);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_get_apple_channel(IntPtr s,
        out uint channelState, out uint guardBlocked);

    /// <summary>文件粘贴能力（#47）：0=Unknown 1=Supported 2=NotSupported。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_get_file_paste_capability(IntPtr s,
        out uint capability);

    /// <summary>
    /// 因事件队列满而被丢弃的操作数（#79）。队列上限 1000，满了直接丢弃——
    /// 发送方以为发出去了，其实被扔在门口。没有这个计数就无法区分
    /// 「客户端丢了」与「对端响应幅度小」。
    /// </summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_get_dropped_queued_events(IntPtr s,
        out uint dropped);

    /// <summary>行车记录仪快照（缝迁移第 1 步）：ABI 调用/回调计数字符串。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern UIntPtr vnc_get_abi_snapshot(IntPtr s, byte[] buf, UIntPtr cap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_get_frame_timing(IntPtr s,
        out ulong decodeUs, out ulong copyUs, out ulong frameUs, out ulong completedFrames);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_get_frame_request_samples(IntPtr s,
        out uint medianMs, out uint count, out uint continuous);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_rtt_measured(IntPtr s);

    /* 测试钩子：直接写入 RTT 统计（只给回归测试用）。 */
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_test_set_rtt_stats(IntPtr s, uint rttMs, int measured);

    /* 测试钩子：伪造服务器是否通告 SetDesktopSize 能力。 */
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_test_set_supports_desktop_size(IntPtr s, int supported);

    /* 测试钩子：输入队列里排着多少待处理操作。 */
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_test_queued_event_count(IntPtr s);

    /* 测试钩子：清空输入队列（丢弃，不执行）。 */
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_test_clear_queue(IntPtr s);

    /* 测试钩子：RTT 测量实际使用的 fence flags。 */
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint vnc_test_rtt_fence_flags();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_measure_rtt(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_set_auto_select_quality(IntPtr s, int enabled);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_request_remote_size(IntPtr s, int width, int height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_request_screen_layout(IntPtr s, int width,
        int height, [In] int[] screens, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_test_add(int a, int b);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr vnc_version();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vnc_request_stop(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_copy_frame(IntPtr s, [Out] byte[]? data,
        UIntPtr capacity, int stride, out int width, out int height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int vnc_copy_frame_rect(IntPtr s, [Out] byte[]? data,
        UIntPtr capacity, int destStride, int destX, int destY,
        int rectX, int rectY, int rectW, int rectH);

    // ---- 托管侧便捷方法 ----

    public static int TestAdd(int a, int b) => vnc_test_add(a, b);

    public static string Version()
    {
        try
        {
            IntPtr p = vnc_version();
            return p == IntPtr.Zero ? "(null)" : Marshal.PtrToStringUTF8(p) ?? "(null)";
        }
        catch (Exception ex)
        {
            return $"核心 DLL 不可用（{ex.GetType().Name}）";
        }
    }
}

/// <summary>
/// VncSession 的托管包装：负责保持回调委托存活、把原生字符串转成托管字符串，
/// 并在 Dispose 时释放原生会话（vnc_destroy 内部会停事件循环）。
/// </summary>
internal sealed class VncSession : IDisposable, ILoopSession
{
    private IntPtr _handle;
    private readonly VncCallbacks _callbacks;

    /// <summary>
    /// 保护「取句柄 → 调原生」这一段。
    ///
    /// 为什么需要：所有输入方法都是
    /// <c>if (_handle != IntPtr.Zero) VncInterop.xxx(_handle, ...)</c>——
    /// 两次独立读 _handle。SessionWindow.Window_Closing 里是
    /// <c>await Task.Run(_session.Dispose)</c>，后台线程可能正好在
    /// 这两次读之间把 _handle 置零并 vnc_destroy。
    ///
    /// C 侧只有「在事件循环线程上」才延迟删除（VncAbi.cxx:206），
    /// 从 UI 线程调就是立即 <c>delete s</c>。于是 UI 线程拿着已经
    /// 释放的指针调 vnc_send_key → 堆损坏 / 偶发崩溃。
    ///
    /// 加一把锁让「判空 + 调用」和 Dispose 的「置零 + 销毁」互斥。
    /// 锁粒度极小（只包一次原生调用），不会成为性能瓶颈。
    /// </summary>
    private readonly object _handleLock = new();

    /// <summary>
    /// 正在原生调用里、尚未返回的线程数。
    ///
    /// 光靠 <c>lock</c> 不够：Dispose 把 _handle 置零之后，别的线程可能
    /// 已经拿着句柄进了原生调用（比如 SendKey 正在写网络），这时立刻
    /// vnc_destroy 就是 UAF。Dispose 必须等这些调用全部返回。
    ///
    /// 读写都在 _handleLock 内，用 Monitor.Wait/Pulse 等待归零。
    /// </summary>
    private int _inflight;

    /// <summary>
    /// Dispose 等超时后要释放的句柄。谁把它取走（Exchange 成
    /// <see cref="IntPtr.Zero"/>）谁负责调 vnc_destroy。
    ///
    /// 为什么需要它：Dispose 等待超时说明**还有线程拿着句柄在原生调用里**，
    /// 此刻 vnc_destroy 就是 UAF——对方恢复后继续解引用已释放的内存。
    /// 正确做法是把释放权交给最后一个 Unpin：它归零时对象已经没人用了。
    /// 事件循环线程上销毁的情形也靠这条兜住（那里 vnc_destroy 只做延迟
    /// 删除，不释放内存，同样安全）。
    /// </summary>
    private IntPtr _pendingDestroy;

    /// <summary>
    /// 在原生调用期间「钉住」句柄：句柄有效就加一，返回它；
    /// 已释放则返回 <see cref="IntPtr.Zero"/>，调用方直接返回。
    /// 必须与 <see cref="Unpin"/> 成对使用（try/finally）。
    /// </summary>
    private IntPtr Pin()
    {
        lock (_handleLock)
        {
            if (_handle == IntPtr.Zero) return IntPtr.Zero;
            _inflight++;
            return _handle;
        }
    }

    private void Unpin()
    {
        IntPtr pending;
        lock (_handleLock)
        {
            if (--_inflight > 0)
                return;
            Monitor.PulseAll(_handleLock);
            // Dispose 等超时后把释放权托付给了最后一个 Unpin。取走它，
            // 但不在这儿调 vnc_destroy——那会 join 事件循环线程，而当前
            // 线程可能正持着别的锁，容易和调用方形成锁环。放到锁外做。
            pending = Interlocked.Exchange(ref _pendingDestroy, IntPtr.Zero);
        }

        if (pending != IntPtr.Zero)
        {
            try
            {
                VncInterop.vnc_destroy(pending);
            }
            catch
            {
            }
        }
    }

    // 必须用字段钉住这些委托：原生侧只存函数指针，托管对象一旦被 GC
    // 回收就会变成野指针。
    private readonly ServerInitCallback _onServerInit;
    private readonly FrameUpdateCallback _onFrameUpdate;
    private readonly ErrorCallback _onError;
    private readonly CredentialsCallback _onCredentials;
    private readonly VerifyCertCallback _onVerifyCert;
    private readonly VerifyHostkeyCallback _onVerifyHostkey;
    private readonly ClipboardCallback _onClipboard;
    private readonly ClipboardAnnounceCallback _onClipboardAnnounce;
    private readonly ClipboardRequestCallback _onClipboardRequest;
    // Apple 图片回调：委托钉在实例字段上（仿 VncLogSink.s_callback 模式）——
    // 原生 vnc_set_apple_image_callback 只存函数指针，托管委托一旦被 GC
    // 回收，下一次原生回调就是野函数指针，直接崩溃。
    private readonly AppleImageCallback _onAppleImage;
    /* 缝迁移第 2 步：native→managed 事件经泵分发（野指针类 bug 结构性消灭）。
       三个同步回调（credentials/verify_cert/verify_hostkey）不经过泵，第 4 步处理。 */
    private readonly VncEventPump _pump = new();
    // 缝迁移第 3 步：事件循环驱动权在托管侧。StartLoop 改为起 VncLoopDriver
    // 逐轮调 vnc_pump_once；C++ 的 vnc_start_loop 内部线程路径保留但不再走。
    private VncLoopDriver? _loopDriver;
    private readonly AppleRtfCallback _onAppleRtf;
    private readonly AppleHtmlCallback _onAppleHtml;
    private Action<byte[]>? _appleImageHandler;
    private Action<byte[]>? _appleRtfHandler;
    private Action<byte[]>? _appleHtmlHandler;
    private readonly CursorCallback _onCursor;
    private readonly CursorPosCallback _onCursorPos;
    private readonly NameCallback _onName;
    private readonly LedCallback _onLed;
    private readonly ResizeCallback _onResize;
    private readonly BellCallback _onBell;

    /// <summary>连接建立（服务器初始化完成）。参数：宽、高、桌面名称。</summary>
    public event Action<int, int, string>? ServerInit;

    /// <summary>一帧更新完成。参数：脏矩形 x、y、w、h。</summary>
    public event Action<int, int, int, int>? FrameUpdate;

    /// <summary>连接断开或致命错误。参数：消息、是否致命。</summary>
    public event Action<string, bool>? Error;

    private string? _fatalError;
    // 订阅后再读此值，接住握手线程与会话窗口交接期间的断线。
    internal string? FatalError => System.Threading.Volatile.Read(ref _fatalError);

    /// <summary>服务器名称/桌面名改变。</summary>
    public event Action<string>? NameChanged;

    /// <summary>
    /// 光标形状改变。参数：宽、高、热点 X、热点 Y、预乘 RGBA 位图。
    /// 位图按回调期间有效处理，订阅方需要自己拷贝。
    /// </summary>
    public event Action<int, int, int, int, byte[]>? CursorChanged;

    /// <summary>服务器剪贴板文本。</summary>
    public event Action<string>? ClipboardReceived;

    /// <summary>
    /// 扩展剪贴板：远端剪贴板内容有变化。参数为 true 时应调用
    /// <see cref="RequestClipboard"/> 拉取内容；false 表示远端已清空。
    /// 新版服务器默认走扩展协议，不处理这里剪贴板会完全不通。
    /// </summary>
    public event Action<bool>? ClipboardAnnounced;

    /// <summary>扩展剪贴板：服务器要求发送本地剪贴板，应读取本机内容后调 <see cref="SendClipboard"/>。</summary>
    public event Action? ClipboardRequested;

    /// <summary>
    /// 需要用户名/密码时调用。返回 null 表示取消连接。
    /// 参数：host、是否加密、是否需要用户名、是否需要密码。
    /// 该委托在后台网络线程上调用，实现方必须自行切回 UI 线程。
    /// </summary>
    public Func<string, bool, bool, bool, (string User, string Password)?>? CredentialProvider { get; set; }

    /// <summary>服务器要求响铃。原版就是 <c>fl_beep()</c>，这里交给界面播放系统提示音。</summary>
    public event Action? Bell;

    /// <summary>键盘 LED 状态：bit0=CapsLock、bit1=NumLock、bit2=ScrollLock。</summary>
    public event Action<uint>? LedChanged;

    /// <summary>
    /// 服务器证书需要用户确认时调用。返回 true 才继续连接。
    /// 参数：gnutls 状态位、证书 DER 字节、SHA-256 指纹。
    /// 未设置时一律拒绝——不会静默接受未知证书。
    /// 该委托在后台网络线程上调用，实现方必须自行切回 UI 线程。
    /// </summary>
    public Func<uint, byte[], string, bool>? CertificateVerifier { get; set; }

    /// <summary>
    /// SSH 主机密钥需要用户确认时调用。返回 true 才继续连接。
    /// 参数：公钥字节、SHA-256 指纹（服务端给的原样字符串）。
    /// 未设置时一律拒绝。该委托在后台网络线程上调用。
    /// </summary>
    public Func<byte[], string, bool>? HostKeyVerifier { get; set; }

    /// <summary>最近一次证书/主机密钥确认的指纹，供界面在断线后补显示。</summary>
    internal string? LastTrustFingerprint => System.Threading.Volatile.Read(ref _trustFingerprint);

    private string? _trustFingerprint;

    public VncSession()
    {
        _onServerInit = OnServerInit;
        _onFrameUpdate = OnFrameUpdate;
        _onError = OnError;
        _onCredentials = OnCredentials;
        _onVerifyCert = OnVerifyCert;
        _onVerifyHostkey = OnVerifyHostkey;
        _onClipboard = OnClipboard;
        _onClipboardAnnounce = OnClipboardAnnounce;
        _onClipboardRequest = OnClipboardRequest;
        _onAppleImage = OnAppleImage;
        _onAppleRtf = OnAppleRtf;
        _onAppleHtml = OnAppleHtml;
        _pump.Dispatch += DispatchPumpedEvent;
        _onCursor = OnCursor;
        _onCursorPos = (ud, x, y) => { };
        _onName = OnName;
        _onLed = OnLed;
        _onResize = (ud, w, h) => { };
        _onBell = OnBell;

        _callbacks = new VncCallbacks
        {
            ud = IntPtr.Zero,
            on_server_init = _onServerInit,
            on_frame_update = _onFrameUpdate,
            on_error = _onError,
            on_credentials = _onCredentials,
            on_verify_cert = _onVerifyCert,
            on_verify_hostkey = _onVerifyHostkey,
            on_clipboard = _onClipboard,
            on_clipboard_announce = _onClipboardAnnounce,
            on_clipboard_request = _onClipboardRequest,
            on_cursor = _onCursor,
            on_cursor_pos = _onCursorPos,
            on_name = _onName,
            on_led = _onLed,
            on_resize = _onResize,
            on_bell = _onBell,
        };

        _handle = VncInterop.vnc_create(ref _callbacks);
        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException("vnc_create 返回 NULL");
    }

    public bool IsValid => _handle != IntPtr.Zero;

    /// <summary>同步连接（会阻塞，调用方负责放到后台线程）。</summary>
    public VncConnectResult Connect(string host, int port, out string error)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) { error = "会话已释放"; return VncConnectResult.InvalidArgument; }
        try
        {
            var buffer = new byte[1024];
            int rc = VncInterop.vnc_connect(handle, host, port, buffer, (UIntPtr)buffer.Length);
            error = rc == 0 ? "" : DecodeUtf8CString(buffer);
            return (VncConnectResult)rc;
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 监听模式：绑定端口等服务器反向连入（阻塞，调用方负责放后台线程）。
    /// </summary>
    public VncConnectResult Listen(int port, int acceptTimeoutMs, out string error)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) { error = "会话已释放"; return VncConnectResult.InvalidArgument; }
        try
        {
            var buffer = new byte[1024];
            int rc = VncInterop.vnc_listen(handle, port, acceptTimeoutMs, buffer, (UIntPtr)buffer.Length);
            error = rc == 0 ? "" : DecodeUtf8CString(buffer);
            return (VncConnectResult)rc;
        }
        finally { Unpin(); }
    }

    public void RequestStop()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_request_stop(handle); }
        finally { Unpin(); }
    }

    /// <summary>
    /// 只问核心「当前帧多大」，不拷贝像素。
    ///
    /// 为什么需要：分辨率**缩小**时（1920×1080 → 1280×720），新帧的脏矩形
    /// 完全落在旧位图范围内，靠「矩形越界」判断不出来。位图不重建的话，
    /// 右侧和底部会一直残留上一次的画面。
    ///
    /// 走的是 <c>vnc_copy_frame</c> 传 data=null 的路径：原生侧只写两个
    /// int 就返回，没有像素拷贝，每帧调一次的开销可以忽略。
    /// </summary>
    public bool TryGetFrameSize(out int width, out int height)
    {
        width = 0;
        height = 0;
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return false;
        try
        {
            VncInterop.vnc_copy_frame(handle, null, UIntPtr.Zero, 0, out width, out height);
            return width > 0 && height > 0;
        }
        finally { Unpin(); }
    }

    public byte[]? CopyFrame(out int width, out int height)
    {
        width = 0;
        height = 0;
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return null;
        try
        {
            VncInterop.vnc_copy_frame(handle, null, UIntPtr.Zero, 0, out width, out height);
            if (width <= 0 || height <= 0) return null;
            int stride = checked(width * 4);
            var pixels = new byte[checked(stride * height)];
            int rc = VncInterop.vnc_copy_frame(handle, pixels, (UIntPtr)pixels.Length,
                stride, out int actualWidth, out int actualHeight);
            if (rc != 0 || actualWidth != width || actualHeight != height) return null;
            return pixels;
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 只把脏矩形拷进已有的整帧缓冲。<paramref name="target"/> 是完整帧
    /// （width*4*height 字节），矩形左上角在 (rectX, rectY)。
    /// 返回 true 表示有数据被拷入；false 表示矩形在帧外或参数无效。
    ///
    /// 4K 下整帧 33MB，每帧全拷是纯浪费——只搬变化的矩形。
    /// </summary>
    public bool CopyFrameRect(byte[] target, int targetWidth, int targetHeight,
        int rectX, int rectY, int rectW, int rectH)
    {
        ArgumentNullException.ThrowIfNull(target);
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (targetWidth <= 0 || targetHeight <= 0) return false;
            int stride = checked(targetWidth * 4);
            if (target.Length < checked((long)stride * targetHeight)) return false;
            /* destX/destY 传 (rectX, rectY)：矩形写回整帧缓冲的「原位」。
               调用方随后用 offset = rectY*stride + rectX*4 调 WritePixels，
               两边必须对「矩形在哪」有同一个假设。
               之前传 (0,0) 把矩形写到缓冲左上角，而 WritePixels 从
               (rectX,rectY) 读——只因核心当前 framebufferUpdateEnd 永远
               发整帧 (0,0,w,h)（rectX/rectY 恒为 0）才碰巧正确。一旦
               启用了真正的脏矩形（X/Y≠0），画面就会错位。 */
            return VncInterop.vnc_copy_frame_rect(handle, target, (UIntPtr)target.Length,
                stride, rectX, rectY, rectX, rectY, rectW, rectH) == 0;
        }
        finally { Unpin(); }
    }

    public void StartLoop()
    {
        // 缝迁移第 3 步：托管驱动路径。driver 起专职线程逐轮 pump_once，
        // 事件回调仍经 _pump 分发（第 2 步），行为与 C++ 内部线程路径一致。
        if (_loopDriver != null && _loopDriver.IsRunning)
            return;
        _loopDriver?.Dispose();
        var driver = new VncLoopDriver(this);
        if (!driver.Start())
        {
            driver.Dispose();
            return;
        }
        _loopDriver = driver;
    }


    /// <summary>准备托管驱动循环。0 = 不能开始（未连接/已在跑）。</summary>
    public int LoopPrepare()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return 0;
        try { return VncInterop.vnc_loop_prepare(handle); }
        finally { Unpin(); }
    }

    /// <summary>执行一轮事件循环。0 = 必须停止并收尾。</summary>
    public int PumpOnce(int timeoutMs)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return 0;
        try { return VncInterop.vnc_pump_once(handle, timeoutMs); }
        finally { Unpin(); }
    }

    /// <summary>托管循环退出后的收尾（必须恰好一次）。</summary>
    public void LoopComplete()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_loop_complete(handle); }
        finally { Unpin(); }
    }

    public void Stop()
    {
        // 缝迁移第 3 步：托管路径下停驱动器（内部会 RequestStop 打断
        // 阻塞的 select/recv）；C++ 路径兼容保留。
        if (_loopDriver != null)
        {
            _loopDriver.Stop();
            return;
        }
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_stop(handle); }
        finally { Unpin(); }
    }

    public void SetFramebuffer(IntPtr data, int width, int height, int stride)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_set_framebuffer(handle, data, width, height, stride); }
        finally { Unpin(); }
    }

    public void SendKey(int systemKeyCode, uint keyCode, uint keySym)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_send_key(handle, systemKeyCode, keyCode, keySym); }
        finally { Unpin(); }
    }

    public void SendKeyRelease(int systemKeyCode)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_send_key_release(handle, systemKeyCode); }
        finally { Unpin(); }
    }

    public void SendPointer(int x, int y, ushort buttonmask)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_send_pointer(handle, x, y, buttonmask); }
        finally { Unpin(); }
    }

    public void Refresh()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_refresh(handle); }
        finally { Unpin(); }
    }

    /// <summary>
    /// 是否共享会话。必须在 <see cref="Connect"/> 之前调用。
    /// 旧核心 DLL 没有这个导出时安静跳过：共享只是"不断开其他查看器"，
    /// 缺它不影响连接本身，绝不能因此让用户连不上。
    /// </summary>
    public void SetShared(bool shared)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try { VncInterop.vnc_set_shared(handle, shared ? 1 : 0); }
            catch (EntryPointNotFoundException) { /* 旧核心：保持默认（不共享）。 */ }
            catch (DllNotFoundException) { /* 交给 Connect 报错，不在这里重复。 */ }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 设置安全类型（逗号分隔的 TigerVNC 名字）。必须在 <see cref="Connect"/> 之前调用。
    /// 返回 true 表示核心接受了这份组合；false 表示有名字本核心不认识，
    /// 整份被拒绝。调用方应把这个错误如实告诉用户，不能假装设置成功。
    /// </summary>
    public bool SetSecurityTypes(string types)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return false;
        try
        {
            try { return VncInterop.vnc_set_security_types(handle, types) == 0; }
            catch (EntryPointNotFoundException) { return false; }
            catch (DllNotFoundException) { return false; }
        }
        finally { Unpin(); }
    }

    /// <summary>本核心实际编译进去的安全类型（逗号分隔），供界面把不支持的项置灰。</summary>
    public static string AvailableSecurityTypes()
    {
        var buffer = new byte[512];
        try
        {
            int written = VncInterop.vnc_security_types(buffer, (UIntPtr)buffer.Length);
            return written < 0 ? "" : DecodeUtf8CString(buffer);
        }
        catch (EntryPointNotFoundException) { return ""; }
        catch (DllNotFoundException) { return ""; }
    }

    public void SetX509CA(string path) => TrySetX509(path, isCrl: false);
    public void SetX509CRL(string path) => TrySetX509(path, isCrl: true);

    /// <summary>
    /// 是否协商并播放服务器音频。必须在 <see cref="Connect"/> 之前调用：
    /// 音频能力位随 SetEncodings 一起发出。
    /// </summary>
    public void SetAudioEnabled(bool enabled)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try { VncInterop.vnc_set_audio_enabled(handle, enabled ? 1 : 0); }
            catch (EntryPointNotFoundException) { /* 旧核心没有音频，忽略。 */ }
            catch (DllNotFoundException) { /* 交给 Connect 报错。 */ }
        }
        finally { Unpin(); }
    }

    /// <summary>音频后端是否可用（没有播放设备时为 false）。</summary>
    public bool IsAudioAvailable
    {
        get
        {
            IntPtr handle = Pin();
            if (handle == IntPtr.Zero) return false;
            try
            {
                try { return VncInterop.vnc_audio_available(handle) != 0; }
                catch (EntryPointNotFoundException) { return false; }
                catch (DllNotFoundException) { return false; }
            }
            finally { Unpin(); }
        }
    }

    /// <summary>网络统计快照：累计帧更新数、解码像素数、收到字节数、带宽估算。</summary>
    public (uint Updates, uint Pixels, uint Bytes, ulong BitsPerSecond) GetStats()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return (0, 0, 0, 0);
        try
        {
            try
            {
                VncInterop.vnc_get_stats(handle, out uint updates, out uint pixels,
                    out uint bytes, out ulong bitsPerSecond);
                return (updates, pixels, bytes, bitsPerSecond);
            }
            catch (EntryPointNotFoundException) { return (0, 0, 0, 0); }
            catch (DllNotFoundException) { return (0, 0, 0, 0); }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 扩展统计快照：往返延迟、帧间隔、丢帧数。
    /// 和 <see cref="GetStats"/> 分开是为了兼容旧核心——
    /// 旧 DLL 没有这个符号时退回 0，不拖垮整个统计。
    /// </summary>
    public (uint RttMs, uint FrameGapMs, uint DroppedFrames, bool RttUnsupported) GetExtendedStats()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return (0, 0, 0, false);
        try
        {
            try
            {
                VncInterop.vnc_get_extended_stats(handle, out uint rttMs,
                    out uint frameGapMs, out uint droppedFrames, out uint rttUnsupported);
                return (rttMs, frameGapMs, droppedFrames, rttUnsupported != 0);
            }
            catch (EntryPointNotFoundException) { return (0, 0, 0, false); }
            catch (DllNotFoundException) { return (0, 0, 0, false); }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 剪贴板接收诊断计数（活 2，2026-12-14）。
    /// 「未收到服务器任何剪贴板消息」判据 = 四个计数全 0。
    /// 旧核心没有这个符号时退回全 0（同 GetExtendedStats 兜底写法——
    /// 老核心+新前端组合下显示「未收到」是诚实降级，不崩溃）。
    /// </summary>
    public (uint ServerCutTextCount, uint NotifyCount, uint ProvideCount, bool CapsReceived)
        GetClipboardReception()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return (0, 0, 0, false);
        try
        {
            try
            {
                VncInterop.vnc_get_clipboard_reception(handle, out uint sct,
                    out uint notify, out uint provide, out uint caps);
                return (sct, notify, provide, caps != 0);
            }
            catch (EntryPointNotFoundException) { return (0, 0, 0, false); }
            catch (DllNotFoundException) { return (0, 0, 0, false); }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// Apple 私有剪贴板通道状态（活 6，2026-12-15）。
    /// ChannelState: 0=未启用 1=Active 2=Degraded。
    /// 旧核心没有这个符号时退回 0（未启用）——诚实降级：不假装支持。
    /// </summary>
    public (uint ChannelState, uint GuardBlocked) GetAppleChannel()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return (0, 0);
        try
        {
            try
            {
                VncInterop.vnc_get_apple_channel(handle, out uint state,
                    out uint blocked);
                return (state, blocked);
            }
            catch (EntryPointNotFoundException) { return (0, 0); }
            catch (DllNotFoundException) { return (0, 0); }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 文件粘贴能力（#47 的只读探测结论）。
    ///
    /// 返回 0=Unknown（还没探测到，或对端不是 Apple）、1=Supported
    /// （对端在 promises 里声明了文件类 flavour）、2=NotSupported
    /// （对端是 Apple 但没声明文件类 flavour）。
    ///
    /// 不变量（可判定）：**探测不到时必须返回 Unknown（0）**，不得乐观地
    /// 返回 Supported——上层据此决定文案，乐观会让用户以为能传文件。
    /// 旧核心没有这个符号时退回 Unknown（0），是诚实的降级。
    /// </summary>
    public FilePasteCapability GetFilePasteCapability()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return FilePasteCapability.Unknown;
        try
        {
            try
            {
                VncInterop.vnc_get_file_paste_capability(handle, out uint cap);
                return cap switch
                {
                    1 => FilePasteCapability.Supported,
                    2 => FilePasteCapability.NotSupported,
                    _ => FilePasteCapability.Unknown,
                };
            }
            catch (EntryPointNotFoundException) { return FilePasteCapability.Unknown; }
            catch (DllNotFoundException) { return FilePasteCapability.Unknown; }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 因事件队列满而被丢弃的操作数（#79，诊断用）。
    /// 旧核心没有这个导出时返回 0（不影响功能，只是没有这个诊断）。
    /// </summary>
    public uint GetDroppedQueuedEvents()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return 0;
        try
        {
            try
            {
                VncInterop.vnc_get_dropped_queued_events(handle, out uint dropped);
                return dropped;
            }
            catch (EntryPointNotFoundException) { return 0; }
            catch (DllNotFoundException) { return 0; }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 行车记录仪快照（缝迁移第 1 步）：ABI 调用/回调计数导成一行文本，
    /// 供 perf 日志对照基线。旧核心无此导出时返回空串（诊断缺失，不影响功能）。
    /// </summary>
    public string GetAbiSnapshot()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return string.Empty;
        try
        {
            try
            {
                // 先问长度，再分配——与 GetClipboardData 同款两段式。
                UIntPtr need = VncInterop.vnc_get_abi_snapshot(handle, null, UIntPtr.Zero);
                if (need == UIntPtr.Zero) return string.Empty;
                var buf = new byte[(long)need];
                UIntPtr got = VncInterop.vnc_get_abi_snapshot(handle, buf, (UIntPtr)buf.Length);
                if (got == UIntPtr.Zero) return string.Empty;
                int n = (int)got;
                if (n > 0 && buf[n - 1] == 0) n--;   // 去掉 NUL
                return System.Text.Encoding.UTF8.GetString(buf, 0, n);
            }
            catch (EntryPointNotFoundException) { return string.Empty; }
            catch (DllNotFoundException) { return string.Empty; }
        }
        finally { Unpin(); }
    }

    /// <summary>请求写出到下一帧的时间差；旧核心返回无样本。</summary>
    public (uint MedianMs, uint Count, bool Continuous) GetFrameRequestSamples()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return (0, 0, false);
        try
        {
            try
            {
                VncInterop.vnc_get_frame_request_samples(handle, out uint median, out uint count, out uint continuous);
                return (median, count, continuous != 0);
            }
            catch (EntryPointNotFoundException) { return (0, 0, false); }
            catch (DllNotFoundException) { return (0, 0, false); }
        }
        finally { Unpin(); }
    }

    /// <summary>活 12 分段耗时（累计微秒）：解码 / 拷贝 / 整帧。只用于性能定位。</summary>
    public (ulong DecodeUs, ulong CopyUs, ulong FrameUs, ulong CompletedFrames) GetFrameTiming()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return (0, 0, 0, 0);
        try
        {
            try
            {
                VncInterop.vnc_get_frame_timing(handle, out ulong d, out ulong c, out ulong f,
                    out ulong n);
                return (d, c, f, n);
            }
            catch (EntryPointNotFoundException) { return (0, 0, 0, 0); }
            catch (DllNotFoundException) { return (0, 0, 0, 0); }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 是否至少成功测过一次 RTT。
    /// 本地/局域网 RTT 取整为 0ms 是合法的，不能靠 RttMs &gt; 0 判断。
    /// 旧核心没有这个符号时退回 RttMs &gt; 0 的旧判断。
    /// </summary>
    public bool IsRttMeasured()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return false;
        try
        {
            try { return VncInterop.vnc_rtt_measured(handle) != 0; }
            catch (EntryPointNotFoundException) { return GetExtendedStats().RttMs > 0; }
            catch (DllNotFoundException) { return false; }
        }
        finally { Unpin(); }
    }

    /// <summary>发一个 fence 测往返延迟。异步，结果下次 <see cref="GetExtendedStats"/> 可见。</summary>
    public void MeasureRtt()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try { VncInterop.vnc_measure_rtt(handle); }
            catch (EntryPointNotFoundException) { /* 旧核心：忽略。 */ }
            catch (DllNotFoundException) { }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 按实测带宽自动调整 JPEG 质量（原版 autoSelect 行为）。
    /// 必须在 <see cref="Connect"/> 之前调用。
    /// </summary>
    public void SetAutoSelectQuality(bool enabled)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try { VncInterop.vnc_set_auto_select_quality(handle, enabled ? 1 : 0); }
            catch (EntryPointNotFoundException) { /* 旧核心：保持固定质量。 */ }
            catch (DllNotFoundException) { }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 请求服务器把远程桌面设成指定尺寸（RemoteResize）。
    /// 服务器不支持 SetDesktopSize 时会忽略——不保证一定生效。
    /// </summary>
    public void RequestRemoteSize(int width, int height)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try { VncInterop.vnc_request_remote_size(handle, width, height); }
            catch (EntryPointNotFoundException) { /* 旧核心：忽略。 */ }
            catch (DllNotFoundException) { }
        }
        finally { Unpin(); }
    }

    /* ---- 测试钩子 ---- */

    /// <summary>
    /// 伪造「服务器是否通告 SetDesktopSize 能力」。
    /// 真实服务器不会通告时，客户端应静默忽略 resize 请求而不是断连。
    /// </summary>
    internal void TestSetSupportsDesktopSize(bool supported)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_test_set_supports_desktop_size(handle, supported ? 1 : 0); }
        finally { Unpin(); }
    }

    /// <summary>输入队列里排着多少待处理操作（-1 表示句柄无效）。</summary>
    internal int TestQueuedEventCount()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return -1;
        try { return VncInterop.vnc_test_queued_event_count(handle); }
        finally { Unpin(); }
    }

    /// <summary>清空输入队列（丢弃，不执行）。</summary>
    internal void TestClearQueue()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_test_clear_queue(handle); }
        finally { Unpin(); }
    }

    private void TrySetX509(string path, bool isCrl)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try
            {
                if (isCrl) VncInterop.vnc_set_x509_crl(handle, path);
                else VncInterop.vnc_set_x509_ca(handle, path);
            }
            catch (EntryPointNotFoundException) { /* 旧核心或未编译 GnuTLS：忽略。 */ }
            catch (DllNotFoundException) { /* 交给 Connect 报错。 */ }
        }
        finally { Unpin(); }
    }

    public void SendClipboard(string text)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_send_clipboard(handle, text); }
        finally { Unpin(); }
    }

    /// <summary>向服务器请求当前剪贴板内容（收到远端 announce 后调用）。</summary>
    public void RequestClipboard()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_request_clipboard(handle); }
        finally { Unpin(); }
    }

    /// <summary>告诉服务器本机剪贴板是否有内容；false 表示请服务器推送当前内容。</summary>
    public void AnnounceClipboard(bool available)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_announce_clipboard(handle, available ? 1 : 0); }
        finally { Unpin(); }
    }

    // ---- 富格式剪贴板 ----

    /// <summary>剪贴板格式位，和原生 <c>VNC_CLIPBOARD_*</c> 一致。</summary>
    public const int ClipboardUtf8 = 1 << 0;
    public const int ClipboardRtf = 1 << 1;
    public const int ClipboardHtml = 1 << 2;
    public const int ClipboardDib = 1 << 3;
    public const int ClipboardFiles = 1 << 4;

    /// <summary>远端剪贴板支持的格式位掩码。0 表示只有纯文本（旧协议）。</summary>
    public uint GetClipboardFormats()
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return 0;
        try
        {
            try { return VncInterop.vnc_get_clipboard_formats(handle); }
            catch (EntryPointNotFoundException) { return 0; }
            catch (DllNotFoundException) { return 0; }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 取远端指定格式的剪贴板数据。format 是 <see cref="ClipboardUtf8"/> 等之一。
    /// 没有数据返回 null（不是空数组——空数组是「格式存在但内容为空」）。
    /// </summary>
    public byte[]? GetClipboardData(int format)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return null;
        try
        {
            try
            {
                // 先问长度，再分配——避免大剪贴板（图片动辄几 MB）反复试错。
                UIntPtr size = VncInterop.vnc_get_clipboard_data(handle, format, null, UIntPtr.Zero);
                long length = (long)size;
                if (length <= 0 || length > 64 * 1024 * 1024) return null;   // 64MB 上限

                var buffer = new byte[length];
                UIntPtr copied = VncInterop.vnc_get_clipboard_data(handle, format, buffer,
                    (UIntPtr)buffer.Length);
                long actual = (long)copied;
                if (actual <= 0) return null;
                if (actual < length) Array.Resize(ref buffer, (int)actual);
                return buffer;
            }
            catch (EntryPointNotFoundException) { return null; }
            catch (DllNotFoundException) { return null; }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 发送富格式剪贴板。format 是 <see cref="ClipboardUtf8"/> 等之一。
    /// 返回 false 表示服务器不支持扩展剪贴板——调用方应回退到
    /// <see cref="SendClipboard"/> 发纯文本。
    /// </summary>
    public bool SendClipboardData(int format, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero || data.Length == 0)
        {
            if (handle != IntPtr.Zero) Unpin();
            return false;
        }
        try
        {
            try
            {
                return VncInterop.vnc_send_clipboard_data(handle, format, data,
                    (UIntPtr)data.Length) != 0;
            }
            catch (EntryPointNotFoundException) { return false; }
            catch (DllNotFoundException) { return false; }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 发 PNG 图片给 Apple 对端（实验性，走私有 pasteboard 通道）。
    ///
    /// 不变量（可判定）：发给原生的字节必须以 PNG 魔数
    /// <c>89 50 4E 47 0D 0A 1A 0A</c> 开头——原生 sendAppleImage 也会
    /// 拒绝非 PNG，这里不重复校验，但调用方（ClipboardBridge）必须保证
    /// 只把 PNG 编码器的输出传进来。
    ///
    /// 返回 false = 非 Apple 对端 / 通道未激活 / 入队失败 / 旧核心无此
    /// 符号（EntryPointNotFound 按不支持处理，与 SendClipboardData 同款）。
    /// </summary>
    public bool SendAppleImage(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero || png.Length == 0)
        {
            if (handle != IntPtr.Zero) Unpin();
            return false;
        }
        try
        {
            try
            {
                return VncInterop.vnc_send_apple_image(handle, png,
                    (UIntPtr)png.Length) != 0;
            }
            catch (EntryPointNotFoundException) { return false; }
            catch (DllNotFoundException) { return false; }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 注册/取消远端 PNG 图片回调（Apple 通道，实验性）。handler 为 null
    /// 取消注册。回调在事件循环线程触发，字节在回调返回后即失效——本方法
    /// 内部当场拷贝成托管数组后再上抛，订阅方拿到的数组可安全持有。
    /// </summary>
    public void SetAppleImageCallback(Action<byte[]>? handler)
    {
        _appleImageHandler = handler;
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try
            {
                VncInterop.vnc_set_apple_image_callback(handle,
                    handler is null ? null : _onAppleImage, IntPtr.Zero);
            }
            catch (EntryPointNotFoundException)
            {
                // 旧核心无此符号：订阅方拿不到图片，但不影响文本剪贴板。
            }
            catch (DllNotFoundException) { }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 发 RTF 富文本给 Apple 对端（#48 双向）。
    ///
    /// 不变量（可判定）：交给原生���字节必须以 "{\rtf1" 开头——
    /// 原生侧也会拒绝，这里先挡住，省一次跨语言调用。
    ///
    /// 返回 false = 非 Apple 对端 / 通道未激活 / RTF 头非法 / 旧核心无此符号。
    /// </summary>
    public bool SendAppleRtf(byte[] rtf)
    {
        ArgumentNullException.ThrowIfNull(rtf);
        if (rtf.Length < 6 || rtf[0] != (byte)'{' || rtf[1] != (byte)'\\' ||
            rtf[2] != (byte)'r' || rtf[3] != (byte)'t' || rtf[4] != (byte)'f')
            return false;
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return false;
        try
        {
            try
            {
                return VncInterop.vnc_send_apple_rtf(handle, rtf, (uint)rtf.Length) != 0;
            }
            catch (EntryPointNotFoundException) { return false; }
            catch (DllNotFoundException) { return false; }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 注册/取消远端 RTF 回调（Apple 通道，#48）。handler 为 null 取消注册。
    /// 回调在事件循环线程触发，字节在回调返回后即失效——本方法内部当场
    /// 拷贝成托管数组后再上抛，订阅方拿到的数组可安全持有。
    /// </summary>
    public void SetAppleRtfCallback(Action<byte[]>? handler)
    {
        _appleRtfHandler = handler;
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try
            {
                VncInterop.vnc_set_apple_rtf_callback(handle,
                    handler is null ? null : _onAppleRtf, IntPtr.Zero);
            }
            catch (EntryPointNotFoundException)
            {
                // 旧核心无此符号：订阅方拿不到富文本，但不影响文本剪贴板。
            }
            catch (DllNotFoundException) { }
        }
        finally { Unpin(); }
    }

    /// <summary>
    /// 注册远端 HTML 回调（#48）。原生给的是**已转成 CF_HTML 格式**的字节。
    /// </summary>
    public void SetAppleHtmlCallback(Action<byte[]>? handler)
    {
        _appleHtmlHandler = handler;
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try
        {
            try
            {
                VncInterop.vnc_set_apple_html_callback(handle,
                    handler is null ? null : _onAppleHtml, IntPtr.Zero);
            }
            catch (EntryPointNotFoundException)
            {
                // 旧核心无此符号：订阅方拿不到 HTML，但不影响文本剪贴板。
            }
            catch (DllNotFoundException) { }
        }
        finally { Unpin(); }
    }

    public void SetEncoding(int encoding)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_set_encoding(handle, encoding); }
        finally { Unpin(); }
    }

    public void SetCompressLevel(int level)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_set_compress_level(handle, level); }
        finally { Unpin(); }
    }

    public void SetQualityLevel(int level)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_set_quality_level(handle, level); }
        finally { Unpin(); }
    }

    public void RequestScreenLayout(int width, int height, int[] screens, int count)
    {
        IntPtr handle = Pin();
        if (handle == IntPtr.Zero) return;
        try { VncInterop.vnc_request_screen_layout(handle, width, height, screens, count); }
        finally { Unpin(); }
    }

    private void OnServerInit(IntPtr ud, int w, int h, string? name,
        int bpp, int depth, int rs, int gs, int bs)
    {
        try { _pump.Post(new VncEventPump.RemoteEvent(0, w, h, 0, 0, name ?? "", null, 0)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnServerInit)); }
    }

    private void OnFrameUpdate(IntPtr ud, int x, int y, int w, int h)
    {
        try { _pump.Post(new VncEventPump.RemoteEvent(1, x, y, w, h, null, null, 0)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnFrameUpdate)); }
    }

    private void OnError(IntPtr ud, string? message, int fatal)
    {
        string reason = message ?? "";
        if (fatal != 0)
        {
            if (string.IsNullOrWhiteSpace(reason)) reason = "远程会话已断开。";
            Interlocked.CompareExchange(ref _fatalError, reason, null);
            reason = FatalError!;
        }
        try { _pump.Post(new VncEventPump.RemoteEvent(2, fatal, 0, 0, 0, reason, null, 0)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnError)); }
    }

    private int OnVerifyCert(IntPtr ud, uint status, IntPtr cert, UIntPtr len)
    {
        try
        {
            var verifier = CertificateVerifier;
            if (verifier is null)
            {
                // 没有界面接管就拒绝；未知证书不能因为缺实现而被放行。
                ReportCallbackFailure(nameof(OnVerifyCert));
                return 0;
            }

            byte[] bytes = ReadBuffer(cert, len);
            string fingerprint = TrustFingerprint.ComputeSha256(bytes);
            System.Threading.Interlocked.Exchange(ref _trustFingerprint, fingerprint);
            return verifier(status, bytes, fingerprint) ? 1 : 0;
        }
        catch (Exception)
        {
            ReportCallbackFailure(nameof(OnVerifyCert));
            return 0;
        }
    }

    private int OnVerifyHostkey(IntPtr ud, IntPtr key, UIntPtr len, string? fp)
    {
        try
        {
            var verifier = HostKeyVerifier;
            if (verifier is null)
            {
                ReportCallbackFailure(nameof(OnVerifyHostkey));
                return 0;
            }

            byte[] bytes = ReadBuffer(key, len);
            string fingerprint = string.IsNullOrWhiteSpace(fp)
                ? TrustFingerprint.ComputeSha256(bytes)
                : fp;
            System.Threading.Interlocked.Exchange(ref _trustFingerprint, fingerprint);
            return verifier(bytes, fingerprint) ? 1 : 0;
        }
        catch (Exception)
        {
            ReportCallbackFailure(nameof(OnVerifyHostkey));
            return 0;
        }
    }

    /// <summary>按原生长度拷贝缓冲区；长度异常时直接拒绝，避免越界读。</summary>
    private static byte[] ReadBuffer(IntPtr data, UIntPtr length)
    {
        ulong size = length.ToUInt64();
        if (size == 0)
            return Array.Empty<byte>();
        if (data == IntPtr.Zero)
            throw new ArgumentException("Missing verifier buffer");
        // 证书和公钥都不可能接近 int 上限；异常长度按不可信处理。
        if (size > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(length));

        var bytes = new byte[(int)size];
        Marshal.Copy(data, bytes, 0, bytes.Length);
        return bytes;
    }

    private void OnCursor(IntPtr ud, int width, int height, int hotX, int hotY, IntPtr rgba)
    {
        try
        {
            // 尺寸和指针都要先校验：原生端可能传空光标（0×0）表示"用默认形状"。
            if (width <= 0 || height <= 0)
            {
                _pump.Post(new VncEventPump.RemoteEvent(9, 0, 0, 0, 0, null, Array.Empty<byte>(), 0));
                return;
            }
            long bytes = (long)width * height * 4;
            if (bytes > int.MaxValue || rgba == IntPtr.Zero)
            {
                ReportCallbackFailure(nameof(OnCursor));
                return;
            }

            // 回调返回后原生缓冲可能被复用，必须当场拷贝。
            var pixels = new byte[(int)bytes];
            Marshal.Copy(rgba, pixels, 0, pixels.Length);
            _pump.Post(new VncEventPump.RemoteEvent(9, width, height, hotX, hotY, null, pixels, 0));
        }
        catch (Exception) { ReportCallbackFailure(nameof(OnCursor)); }
    }

    private void OnClipboard(IntPtr ud, string? text)
    {
        try { _pump.Post(new VncEventPump.RemoteEvent(3, 0, 0, 0, 0, text ?? "", null, 0)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnClipboard)); }
    }

    /// <summary>扩展剪贴板：远端剪贴板内容有变化（available=0 表示被清空）。</summary>
    private void OnClipboardAnnounce(IntPtr ud, int available)
    {
        try { _pump.Post(new VncEventPump.RemoteEvent(4, available, 0, 0, 0, null, null, 0)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnClipboardAnnounce)); }
    }

    /// <summary>扩展剪贴板：服务器要求我们发送本地剪贴板。</summary>
    private void OnClipboardRequest(IntPtr ud)
    {
        try { _pump.Post(new VncEventPump.RemoteEvent(5, 0, 0, 0, 0, null, null, 0)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnClipboardRequest)); }
    }

    /// <summary>
    /// Apple 图片回调（事件循环线程）：原生缓冲回调返回后会被复用，
    /// 必须当场 Marshal.Copy 成托管数组再上抛。
    /// </summary>
    private void OnAppleImage(IntPtr ud, IntPtr data, UIntPtr len)
    {
        try
        {
            var handler = _appleImageHandler;
            if (handler is null || data == IntPtr.Zero) return;
            long bytes = (long)len;
            if (bytes <= 0 || bytes > int.MaxValue)
            {
                ReportCallbackFailure(nameof(OnAppleImage));
                return;
            }
            var png = new byte[(int)bytes];
            Marshal.Copy(data, png, 0, png.Length);
            handler(png);
        }
        catch (Exception) { ReportCallbackFailure(nameof(OnAppleImage)); }
    }

    private void OnAppleRtf(IntPtr ud, IntPtr data, UIntPtr len)
    {
        try
        {
            var handler = _appleRtfHandler;
            if (handler is null || data == IntPtr.Zero) return;
            long bytes = (long)len;
            if (bytes <= 0 || bytes > int.MaxValue)
            {
                ReportCallbackFailure(nameof(OnAppleRtf));
                return;
            }
            /* 不变量（可判定）：交给订阅方的字节必须是原生给的**原样**内容——
               不转码不截断。RTF 头 "{\rtf1" 是解析器的格式判据，
               动了 Word/浏览器就解析失败（#48）。 */
            var rtf = new byte[(int)bytes];
            Marshal.Copy(data, rtf, 0, rtf.Length);
            handler(rtf);
        }
        catch (Exception) { ReportCallbackFailure(nameof(OnAppleRtf)); }
    }
    private void OnAppleHtml(IntPtr ud, IntPtr data, UIntPtr len)
    {
        try
        {
            var handler = _appleHtmlHandler;
            if (handler is null || data == IntPtr.Zero) return;
            long bytes = (long)len;
            if (bytes <= 0 || bytes > int.MaxValue)
            {
                ReportCallbackFailure(nameof(OnAppleHtml));
                return;
            }
            /* 不变量（可判定）：交给订阅方的字节必须是原生给的**原样**内容——
               不转码不截断。原生已把它转成合法的 CF_HTML（带版本头与字节偏移），
               这里再动一个字节，Word/浏览器就会解析失败（#48）。 */
            var html = new byte[(int)bytes];
            Marshal.Copy(data, html, 0, html.Length);
            handler(html);
        }
        catch (Exception) { ReportCallbackFailure(nameof(OnAppleHtml)); }
    }

    /// <summary>
    /// 泵线程分发：把队列事件还原成原事件 Invoke（订阅方零改动）。
    ///
    /// 不变量：本方法只在泵线程上跑；单条失败记日志不影响后续事件
    /// （VncEventPump 已 catch，这里再兜一层防分发器自身状态损坏）。
    /// </summary>
    private void DispatchPumpedEvent(VncEventPump.RemoteEvent e)
    {
        try
        {
            switch (e.Kind)
            {
                case 0: ServerInit?.Invoke(e.A, e.B, e.Text ?? ""); break;
                case 1: FrameUpdate?.Invoke(e.A, e.B, e.C, e.D); break;
                case 2: Error?.Invoke(e.Text ?? "", e.A != 0); break;
                case 3: ClipboardReceived?.Invoke(e.Text ?? ""); break;
                case 4: ClipboardAnnounced?.Invoke(e.A != 0); break;
                case 5: ClipboardRequested?.Invoke(); break;
                case 6: NameChanged?.Invoke(e.Text ?? ""); break;
                case 7: LedChanged?.Invoke((uint)e.Extra); break;
                case 8: Bell?.Invoke(); break;
                case 9: CursorChanged?.Invoke(e.A, e.B, e.C, e.D,
                             e.Bytes ?? Array.Empty<byte>()); break;
                default:
                    ReportCallbackFailure($"UnknownPumpedKind:{e.Kind}");
                    break;
            }
        }
        catch (Exception) { ReportCallbackFailure($"Dispatch:{e.Kind}"); }
    }


    private void OnBell(IntPtr ud)
    {
        try { _pump.Post(new VncEventPump.RemoteEvent(8, 0, 0, 0, 0, null, null, 0)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnBell)); }
    }

    private void OnLed(IntPtr ud, uint state)
    {
        try { _pump.Post(new VncEventPump.RemoteEvent(7, 0, 0, 0, 0, null, null, state)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnLed)); }
    }

    private void OnName(IntPtr ud, string? name)
    {
        try { _pump.Post(new VncEventPump.RemoteEvent(6, 0, 0, 0, 0, name ?? "", null, 0)); }
        catch (Exception) { ReportCallbackFailure(nameof(OnName)); }
    }

    private static void ReportCallbackFailure(string callback)
    {
        // 不能转发到 Error：它自己的订阅者也可能抛异常。不要记录异常或回调数据。
        try { System.Diagnostics.Trace.WriteLine($"VNC managed callback failed: {callback}"); }
        catch (Exception) { /* 诊断监听器也不能把异常带回原生线程。 */ }
    }

    private int OnCredentials(IntPtr ud, string? host, int secure,
        IntPtr user, UIntPtr userLen, IntPtr pass, UIntPtr passLen)
    {
        byte[]? userBytes = null;
        byte[]? passBytes = null;
        try
        {
            var provider = CredentialProvider;
            if (provider is null)
                return 0;

            var result = provider(host ?? "", secure != 0,
                userLen != UIntPtr.Zero, passLen != UIntPtr.Zero);
            if (result is null)
                return 0;

            int userCapacity = checked((int)userLen.ToUInt64());
            int passCapacity = checked((int)passLen.ToUInt64());
            // 两个字段都完整校验成功后才开始写，绝不截断凭据后报成功。
            userBytes = EncodeCredential(user, userCapacity, result.Value.User);
            passBytes = EncodeCredential(pass, passCapacity, result.Value.Password);
            WriteUtf8(user, userCapacity, userBytes);
            WriteUtf8(pass, passCapacity, passBytes);
            return 1;
        }
        catch (Exception)
        {
            ReportCallbackFailure(nameof(OnCredentials));
            return 0;
        }
        finally
        {
            if (userBytes is not null) Array.Clear(userBytes);
            if (passBytes is not null) Array.Clear(passBytes);
        }
    }

    private static byte[]? EncodeCredential(IntPtr dest, int capacity, string value)
    {
        if (capacity == 0)
            return null; // 原生端不需要该字段。
        if (dest == IntPtr.Zero)
            throw new ArgumentException("Missing credential buffer");
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0'))
            throw new ArgumentException("Embedded credential terminator");

        var encoding = new System.Text.UTF8Encoding(false, true);
        if (encoding.GetByteCount(value) >= capacity)
            throw new ArgumentException("Credential buffer too small");
        return encoding.GetBytes(value);
    }

    /// <summary>只写入已完整校验的 UTF-8 字节，保留结尾 NUL 并清空尾部。</summary>
    private static void WriteUtf8(IntPtr dest, int capacity, byte[]? bytes)
    {
        if (bytes is null)
            return;

        Marshal.Copy(bytes, 0, dest, bytes.Length);
        for (int i = bytes.Length; i < capacity; i++)
            Marshal.WriteByte(dest, i, 0);
    }

    private static string DecodeUtf8CString(byte[] buffer)
    {
        int end = Array.IndexOf(buffer, (byte)0);
        if (end < 0)
            end = buffer.Length;
        return System.Text.Encoding.UTF8.GetString(buffer, 0, end);
    }

    /// <summary>
    /// 兜底释放：调用方忘了 Dispose 时，GC 在回收本对象前把原生会话
    /// 关掉。没有这一层的话，原生事件循环会继续跑并调用早已被回收的
    /// 委托——那是野指针，进程直接崩。
    ///
    /// 注意：终结器运行在专门的 GC 线程上，不能碰任何托管对象
    /// （包括锁），所以这里只做「取句柄 + 调 vnc_destroy」。
    /// </summary>
    ~VncSession()
    {
        // 若 Dispose 超时把释放权寄存给了最后一个 Unpin，且本对象已经
        // 被 GC 回收，说明那些在途调用永远不会再回来了——这里兜底释放，
        // 否则原生会话永久泄漏。
        Interlocked.Exchange(ref _pendingDestroy, IntPtr.Zero);

        IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle == IntPtr.Zero)
            return;
        try
        {
            VncInterop.vnc_destroy(handle);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        // 锁内「取走」句柄，但 **vnc_destroy 必须在锁外**。
        //
        // 为什么不整个放锁内：vnc_destroy 会 requestStop + join 事件循环
        // 线程，而事件循环线程上的回调（Error/Cursor 等）可能反过来
        // 调托管代码甚至 SendPointer——持锁 join 就是死锁。
        IntPtr handle;
        lock (_handleLock)
        {
            handle = _handle;
            _handle = IntPtr.Zero;

            // 置零之后还要等在途的原生调用返回，否则它们手里的句柄
            // 会在 vnc_destroy 之后继续被解引用（UAF）。
            //
            // Monitor.Wait 会释放 _handleLock，所以 Pin/Unpin 不会被卡住。
            // 输入类调用都是毫秒级，正常等一下就过去了。
            //
            // 必须带超时：若 Dispose 是从**事件循环线程**上被调用的
            // （Error 回调里同步销毁），而另一个线程正持 Pin 在 vnc_stop
            // 里 join 事件循环线程——两边就会互锁。那种场景下这个 Pin
            // 永远不会归零，超时后放弃等待直接往下走：vnc_destroy 在
            // 事件循环线程上只走「延迟删除」，不会释放内存，所以仍然安全。
            var deadline = Environment.TickCount64 + 5000;
            while (_inflight > 0)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    RunLog.Warn($"[interop] Dispose 等待在途调用超时（{_inflight} 个未返回），"
                        + "改为交给最后一个 Unpin 释放");
                    // 关键：超时**不能**直接 vnc_destroy。在途调用恢复后
                    // 还会用这个句柄，先释放就是 UAF。把释放权寄存给
                    // 最后一个 Unpin——它归零时对象才真没人用了。
                    _pendingDestroy = handle;
                    handle = IntPtr.Zero;
                    break;
                }
                Monitor.Wait(_handleLock, (int)Math.Min(remaining, 1000));
            }
        }
        if (handle == IntPtr.Zero)
            return;

        // 已经走正常释放路径，别让终结器再跑一遍
        GC.SuppressFinalize(this);

        // 缝迁移第 2 步：先停事件泵——Stop 后队列残留事件按不变量丢弃，
        // 订阅方不会再收到已销毁会话的回调。
        _pump.Dispose();

        // 缝迁移第 3 步：先停托管循环驱动（Stop→Join 驱动线程→complete
        // 已在驱动线程内调过），再 destroy。驱动线程的 pump 还可能持
        // Pin 在途，Dispose 顶部的 inflight 等待会兜住它。
        try
        {
            _loopDriver?.Dispose();
            _loopDriver = null;
        }
        catch { }

        try
        {
            VncInterop.vnc_destroy(handle);
        }
        catch
        {
            // DLL 没导出该符号时不至于把 UI 拖垮
        }
    }
}
