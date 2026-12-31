/*
 * TuPigVNC · 原生核心 C ABI（阶段 1 完整版）
 *
 * C# WPF 前端通过 P/Invoke 调用本 DLL。
 *
 * 设计原则：
 *   1. 只暴露 C 类型（const char* / uint8_t* / int / void*），STL 类型绝不出 DLL 边界
 *      —— 避免不同 CRT 版本的堆/字符串 ABI 冲突
 *   2. 所有异常在 DLL 内部 catch，转成错误码（0 = 成功，负数 = 错误）
 *   3. 内存所有权：
 *      - DLL 创建的对象（VncSession*）必须调 vnc_destroy 释放
 *      - 像素缓冲由 C# 分配（Marshal.AllocHGlobal），DLL 只写不改大小
 *      - 回调里传出的 const char* / const uint8_t* 只在回调期间有效，需要保留请自行拷贝
 *   4. 线程模型（缝迁移第 3/4 步后的现状）：
 *      - **托管驱动路径（产品现行）**：C# VncLoopDriver 起专职线程，
 *        逐轮调 vnc_pump_once；事件分发经 VncEventPump 泵线程。
 *        事件循环线程 = pump_once 的调用线程（pumpOnce 内登记身份）。
 *      - C++ 内部线程路径（vnc_start_loop）仅为兼容保留。
 *      - 3 个同步回调（credentials/verify_cert/verify_hostkey）在
 *        connect/listen 调用线程上同步触发，语义在 C# 侧闭环
 *        （异常全包、null 拒绝——见 VncInterop.cs）。
 *      - C# 侧必须 Dispatcher.Invoke/BeginInvoke 切回 UI 线程
 *   5. 像素格式固定 32bpp BGRX（小端下内存布局 B,G,R,X）
 *
 * 帧缓冲契约定稿（缝迁移第 5 步）：
 *    【所有权】缓冲由 C# 分配并拥有（HGlobal 或托管数组），
 *              C++ 只在调用期间写入，绝不保存指针跨调用使用。
 *    【尺寸】width/height 来自 vnc_copy_frame 的出参或 on_resize 回调，
 *            缓冲必须 >= stride * height 字节（stride 单位=字节）。
 *    【stride】字节跨度 = 行物理字节数；行内容只有 width*4 字节有效，
 *            行末填充不定义。stride >= width*4 必须，负值非法。
 *    【错误码】vnc_copy_frame / vnc_copy_frame_rect 共用：
 *              0 成功；1 无数据（空帧/矩形在帧外）；-1 参数非法或容量不足。
 *    【写边界】C++ 对任意 (w,h,stride,capacity) 组合绝不越界写——
 *              64 位坐标运算、矩形裁剪到帧内、行末按字节校验。
 *              契约测试（sessionlife-prop）与变异验证守护。
 *    【并发】拷贝走 fbMutex_（与事件循环的快照发布互斥）；
 *            拷贝期间快照不被改写，返回的像素是原子一致的。
 *
 * 错误码约定（vnc_connect 返回值）：
 *    0  = 成功
 *   -1  = 参数非法
 *   -2  = 网络连接失败（DNS / 拒绝 / 超时）
 *   -3  = 协议握手失败
 *   -4  = 认证失败
 *   -5  = 内部异常（详见 err 缓冲）
 */

#ifndef TUPIGVNC_VNCABI_H_
#define TUPIGVNC_VNCABI_H_

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#  ifdef TUPIGVNC_CORE_EXPORTS
#    define VNC_API __declspec(dllexport)
#  else
#    define VNC_API __declspec(dllimport)
#  endif
#else
#  define VNC_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* ========================================================================
 * 不透明句柄
 * ====================================================================== */

typedef struct VncSession VncSession;

/* ========================================================================
 * 回调表
 *
 * 所有函数指针都允许为 NULL（表示前端不关心该事件）。
 * ud 是创建时传入的用户数据指针，原样回传。
 * ====================================================================== */

typedef struct VncCallbacks {
  void* ud;

  /* ---- 连接生命周期 ---- */

  /* 服务器初始化完成（连接建立的最后一步）。
     name      : 桌面名称（UTF-8，可能为空字符串）
     width/height: 初始帧缓冲尺寸
     bpp/depth : 像素位数 / 颜色深度（目前固定 32/24）
     rs/gs/bs  : 每个颜色分量的高位偏移（目前固定 16/8/0） */
  void (*on_server_init)(void* ud, int width, int height, const char* name,
                         int bpp, int depth, int rs, int gs, int bs);

  /* 一帧更新完成（framebufferUpdateEnd）。
     前端应在此把像素缓冲刷到屏幕上（x,y,w,h 是本次更新的脏矩形，
     目前实现里总是整个帧缓冲，后续可优化成真正的脏矩形）。 */
  void (*on_frame_update)(void* ud, int x, int y, int w, int h);

  /* 连接断开或发生致命错误。
     msg   : UTF-8 错误描述
     fatal : 非 0 表示连接已不可用，前端应关闭会话窗口 */
  void (*on_error)(void* ud, const char* msg, int fatal);

  /* ---- 需要前端同步响应的回调（返回 0 = 取消/失败，非 0 = 成功） ---- */

  /* 需要用户名/密码。
     user/userLen, pass/passLen : 输出缓冲（UTF-8，含结尾 \0）。
     前端应在 UI 线程弹对话框，把结果写进缓冲后返回。
     本回调在内部网络线程上调用，前端必须自行切线程并等结果。 */
  int (*on_credentials)(void* ud, const char* host, int secure,
                        char* user, size_t userLen,
                        char* pass, size_t passLen);

  /* 证书校验（TLS）。status 见 rfb::Security 的 CertStatus 枚举。 */
  int (*on_verify_cert)(void* ud, unsigned int status,
                        const uint8_t* cert, size_t len);

  /* SSH 主机密钥校验。fp 是 UTF-8 指纹字符串。 */
  int (*on_verify_hostkey)(void* ud, const uint8_t* key, size_t len,
                           const char* fp);

  /* ---- 状态通知 ---- */

  /* 服务器发来的剪贴板文本（UTF-8）。仅在「获得焦点」时才会真正同步。
     两条协议路径都会走到这里：旧版 ServerCutText，以及扩展剪贴板的
     ClipboardProvide。 */
  void (*on_clipboard)(void* ud, const char* text);

  /* 服务器通知「远端剪贴板有变化」。available=0 表示远端剪贴板被清空。
     托管侧收到 available=1 后应调用 vnc_request_clipboard() 拉取内容；
     这正是原版 Viewport::handleClipboardAnnounce 的语义。 */
  void (*on_clipboard_announce)(void* ud, int available);

  /* 服务器请求我们发送本地剪贴板（扩展剪贴板的 ClipboardRequest 或
     announceClipboard 的隐式请求）。托管侧应读取本机剪贴板后调用
     vnc_send_clipboard_data()。 */
  void (*on_clipboard_request)(void* ud);

  /* 光标形状改变。rgba 是 width*height*4 字节的预乘 RGBA 位图。 */
  void (*on_cursor)(void* ud, int width, int height, int hotX, int hotY,
                    const uint8_t* rgba);

  /* 光标位置改变（服务器端光标本地渲染的场合）。 */
  void (*on_cursor_pos)(void* ud, int x, int y);

  /* 桌面名称改变。 */
  void (*on_name)(void* ud, const char* name);

  /* 键盘 LED 状态（bit0=CapsLock, bit1=NumLock, bit2=ScrollLock）。 */
  void (*on_led)(void* ud, unsigned int state);

  /* 远程帧缓冲尺寸改变（服务器分辨率变化 / 多显示器切换）。 */
  void (*on_resize)(void* ud, int width, int height);

  /* 响铃。 */
  void (*on_bell)(void* ud);

} VncCallbacks;

/* ========================================================================
 * 会话生命周期
 * ====================================================================== */

/* 创建会话。cb 会被拷贝一份，调用后 cb 指针即可释放。
   失败返回 NULL。 */
VNC_API VncSession* vnc_create(const VncCallbacks* cb);

/* 建立到 host:port 的连接（同步，会阻塞）。
   成功后会话处于「已连接但未开始事件循环」状态。
   err/errLen : 失败时写入 UTF-8 错误描述（可为 NULL）。
   返回 0 成功，负数见文件头错误码约定。 */
VNC_API int vnc_connect(VncSession* s, const char* host, int port,
                        char* err, size_t errLen);

/* 启动内部事件循环线程（非阻塞，立即返回）。
   所有回调都在该线程上触发。重复调用无副作用。
   ⚠ 缝迁移第 4 步起，托管侧（VncLoopDriver）走 vnc_loop_prepare/
   vnc_pump_once/vnc_loop_complete 驱动循环，本入口不再被产品调用，
   仅为兼容保留（第 6 步 ABI 瘦身时评估移除）。两条路径共用同一份
   pumpOnce 循环体，行为一致。 */
VNC_API void vnc_start_loop(VncSession* s);

/* 请求停止事件循环并等待线程退出（会阻塞）。
   实现会先 shutdown socket，让阻塞中的 recv/send 立刻返回，正常情况下
   会在几十毫秒内退出；只有对端长时间占着发送缓冲这类极端情况才会更久。
   在事件循环线程上调用时只置停止标志、立即返回，不会 join 自己。 */
VNC_API void vnc_stop(VncSession* s);

/* 销毁会话。内部会自动请求停止。
   若在事件循环线程（例如回调里）调用，不会当场删除——那会析构 joinable
   的线程并触发 std::terminate。此时改为「标记待销毁」，由事件循环线程
   退出前自行释放。调用方在回调返回后必须视为句柄已失效。

   ⚠ 托管驱动路径的销毁契约（双子代理审查 C++-#1 结案，2026-12-29）：
   托管驱动（vnc_loop_prepare + 逐轮 vnc_pump_once）模式下，驱动线程
   不是本 DLL 创建的，vnc_destroy **不会**（也不该）替调用方 join 它。
   调用方必须保证：调 vnc_destroy 前驱动线程已退出（先停泵、join
   驱动线程，再销毁）。参考实现见托管侧 VncInterop.Dispose——顺序是
   _loopDriver.Dispose()（Stop→Join）→ vnc_destroy。裸调不守此序的
   后果是 pumpOnce 访问已释放对象（UAF），ABI 层无法兜底。 */
VNC_API void vnc_destroy(VncSession* s);

/* ==== 缝迁移第 3 步：托管驱动事件循环 ====
   三个入口配一套协议使用：
     vnc_loop_prepare(s)      → true 则驱动线程可以开始逐轮调用 pump；
     vnc_pump_once(s, tMs)    → 执行一轮（返回 false = 必须停止）；
     vnc_loop_complete(s)     → 退出后收尾（复位标志、deferred delete）。
   与 vnc_start_loop/vnc_stop 的内部线程路径互斥使用；
   两个路径共用同一份 pumpOnce 循环体，行为一致。 */

/* 准备托管驱动：复位停止标志、标记循环已启动。
   返回 false 表示不能开始（socket 未建立 / 已有循环在跑）。 */
VNC_API int vnc_loop_prepare(VncSession* s);

/* 执行一轮事件循环（drain 队列 → 冲刷输出 → Apple 通道超时检查 →
   socket 等待 → 处理网络消息）。
   timeoutMs 是 socket 等待上限，取值 [0, 1000]，越界按 100 处理。
   返回 true = 继续下一轮；false = 必须停止并调用 vnc_loop_complete。
   线程约束：必须始终由同一个驱动线程调用（回调在该线程触发）。 */
VNC_API int vnc_pump_once(VncSession* s, int timeoutMs);

/* 托管驱动退出后的收尾：复位 loopStarted_/loopThreadId_，
   处理 deferred delete（回调线程里销毁会话的那条路径）。
   循环结束后必须调用恰好一次。 */
VNC_API void vnc_loop_complete(VncSession* s);

/* ========================================================================
 * 帧缓冲
 * ====================================================================== */

/* 设置像素缓冲。data 由 C# 分配（Marshal.AllocHGlobal），
   必须至少 width*height*4 字节。
   DLL 只写不读，且不会释放 data。
   在 on_server_init 或 on_resize 之后调用。 */
VNC_API void vnc_set_framebuffer(VncSession* s, uint8_t* data,
                                 int width, int height, int stride);

/* ========================================================================
 * 输入
 * ====================================================================== */

/* 按下键。systemKeyCode 是 Windows 虚拟键码（VK_*），
   keyCode 是扫描码，keySym 是 X11 keysym（DLL 内部会自行处理映射）。 */
VNC_API void vnc_send_key(VncSession* s, int systemKeyCode,
                          uint32_t keyCode, uint32_t keySym);

/* 松开键。 */
VNC_API void vnc_send_key_release(VncSession* s, int systemKeyCode);

/* 鼠标事件。pos 是远程帧缓冲坐标；buttonmask 是 X11 风格位掩码
   （bit0=左, bit1=中, bit2=右, bit3/4=滚轮上/下）。 */
VNC_API void vnc_send_pointer(VncSession* s, int x, int y,
                              uint16_t buttonmask);

/* 请求服务器重发整个帧缓冲。 */
VNC_API void vnc_refresh(VncSession* s);

/* ========================================================================
 * 会话选项
 * ====================================================================== */

/* 是否共享会话（不断开其他查看器）。
   必须在 vnc_connect 之前调用：这个标志在协议初始化时随 ClientInit 一起发出，
   连上之后再改对本次会话无效。默认值为不共享。 */
VNC_API void vnc_set_shared(VncSession* s, int shared);

/* 监听模式：绑定本地端口，阻塞等待服务器反向连入（原版 -listen）。
   acceptTimeoutMs 为 0 表示一直等。成功返回 0；参数错误 -1；
   超时 / 取消 / 建连失败 -2；未预期的异常 -5。
   注意：这个函数会阻塞调用线程，必须放到后台线程。 */
VNC_API int vnc_listen(VncSession* s, int port, int acceptTimeoutMs,
                       char* err, size_t errLen);

/* ========================================================================
 * 安全类型
 * ====================================================================== */

/* 设置协商用的安全类型列表（逗号分隔的 TigerVNC 名字）。
   任何一个名字认不出来就整份拒绝（返回 -1），绝不静默丢弃——
   用户以为关掉了加密、实际还在用，是安全问题。 */
VNC_API int vnc_set_security_types(VncSession* s, const char* types);

/* 本核心实际编译进去的安全类型（逗号分隔）。写进调用方缓冲，
   返回写入的字节数（不含结尾 '\0'）；缓冲不够时返回 -1。
   用来把界面上不支持的选项置灰。 */
VNC_API int vnc_security_types(char* buffer, size_t capacity);

/* X.509 证书校验用的 CA 证书 / CRL 文件路径（PEM）。 */
VNC_API void vnc_set_x509_ca(VncSession* s, const char* path);
VNC_API void vnc_set_x509_crl(VncSession* s, const char* path);

/* ========================================================================
 * 音频
 * ====================================================================== */

/* 启用 / 关闭音频（QEMU 音频扩展）。必须在 vnc_connect 之前调用：
   它决定 SetEncodings 里要不要带音频伪编码。 */
VNC_API void vnc_set_audio_enabled(VncSession* s, int enabled);

/* 音频后端是否可用（有播放设备且已启用）。 */
VNC_API int vnc_audio_available(VncSession* s);

/* ========================================================================
 * 网络统计
 * ====================================================================== */

/* 活 12 分段耗时（累计微秒）：解码 / 拷贝 / 整帧处理。
   只用于性能定位，UI 不显示。任一输出指针可为 NULL。 */
VNC_API void vnc_get_frame_timing(VncSession* s, unsigned long long* decodeUs,
                                  unsigned long long* copyUs,
                                  unsigned long long* frameUs,
                                  unsigned long long* completedFrames);

/* 帧请求写出到下一帧开始的时间差估算（中位数 + 有效样本数）。
   连续更新模式下不采样，Continuous 输出 1 表示该指标不可测。
   任一输出指针可为 NULL。不保证时间差对应本次请求（RFB 无请求 ID）。 */
VNC_API void vnc_get_frame_request_samples(VncSession* s, unsigned* medianMs,
                                           unsigned* count, unsigned* continuous);

/* 活 13 诊断：UI 快照缓冲的**实际占用字节数**（capacity，不是 size）。
   不变量：每次 copyToExternal 结束后容量必须精确等于当前尺寸字节数
   （sw*sh*4），不留任何余量。
   返回 0 表示会话无效或还未收到首帧。 */
VNC_API size_t vnc_get_snapshot_capacity(VncSession* s);

/* 取累计统计：帧数、像素数、字节数和当前带宽估算（bit/s）。
   任一输出指针可为 NULL。 */
VNC_API void vnc_get_stats(VncSession* s, unsigned* updates,
                           unsigned* pixels, unsigned* bytes,
                           unsigned long long* bitsPerSecond);

/* 取扩展统计（性能浮层用）：往返延迟、帧间隔、丢帧数。
   任一输出指针可为 NULL。
   rttUnsupported 输出 1 表示服务器不回 fence（测不出延迟），
   UI 应显示「不支持」而不是无限「测量中」。 */
VNC_API void vnc_get_extended_stats(VncSession* s, unsigned* rttMs,
                                    unsigned* lastFrameGapMs,
                                    unsigned* droppedFrames,
                                    unsigned* rttUnsupported);

/* 剪贴板接收诊断计数（活 2，2026-12-14）。
   「未收到」判据 = 四个全 0。C ABI 参数按位置读，只许末尾追加。
   旧核心没有这个符号时，C# 侧须有 EntryPointNotFoundException 兜底。 */
/* #47：文件粘贴能力（只读探测结论）。
   0=Unknown（还没探测到 / 对端不是 Apple）、1=Supported（对端在
   promises 里声明了文件类 flavour）、2=NotSupported（对端是 Apple
   但没声明文件类 flavour）。 */
VNC_API void vnc_get_file_paste_capability(VncSession* s,
                                           unsigned* capability);

/* #79：因事件队列满而被丢弃的操作数（诊断用）。
   队列上限 1000，满了直接丢弃——发送方以为发出去了，其实被扔在门口。
   没有这个计数就无法区分「客户端丢了」与「对端响应幅度小」。
   旧核心没有这个符号时，C# 侧须有 EntryPointNotFoundException 兜底。 */
VNC_API void vnc_get_dropped_queued_events(VncSession* s,
                                        unsigned* dropped);

/* 行车记录仪快照（缝迁移第 1 步）：ABI 调用/回调计数导成一行文本。
   返回值写入 buf（以 NUL 结尾），返回写入的字节数。buf 为 NULL 时
   返回需要的长度。旧核心无此符号时 C# 侧 EntryPointNotFound 兜底。 */
VNC_API size_t vnc_get_abi_snapshot(VncSession* s, char* buf, size_t cap);

VNC_API void vnc_get_clipboard_reception(VncSession* s,
                                         unsigned* serverCutTextCount,
                                         unsigned* notifyCount,
                                         unsigned* provideCount,
                                         unsigned* capsReceived);

/* Apple 私有剪贴板通道状态（活 6，2026-12-15）。
   channelState: 0=未启用 1=Active 2=Degraded
   guardBlocked: 被 Apple 守卫拦下的扩展剪贴板发送次数（诊断）
   托管层用 channelState 区分通道类型：Apple 通道下 capsReceived 恒为 0，
   不能据此判定「服务器不支持剪贴板」（那会说反）。
   旧核心没有这个符号时，C# 侧须有 EntryPointNotFoundException 兜底。 */
VNC_API void vnc_get_apple_channel(VncSession* s,
                                   unsigned* channelState,
                                   unsigned* guardBlocked);

/* 是否至少成功测到过一次 RTT。
   必须单独查询：本地/局域网连接 RTT 取整为 0ms 是合法的，
   用 rttMs > 0 判断「测到没」会让 UI 永远停在「测量中…」。
   旧核心没有这个符号时，C# 侧退回 rttMs > 0 的旧判断。 */
VNC_API int vnc_rtt_measured(VncSession* s);

/* 发一个 fence 测量往返延迟。异步——结果写进扩展统计的 rttMs，
   调用方下次 vnc_get_extended_stats 就能看到。 */
VNC_API void vnc_measure_rtt(VncSession* s);

/* 自动按带宽调整 JPEG 质量（12~16 Mbps 滞回带）。 */
VNC_API void vnc_set_auto_select_quality(VncSession* s, int enabled);

/* 把远程桌面设成单个指定尺寸（窗口变化时同步远程分辨率）。
   服务器不支持 SetDesktopSize 时核心会忽略——调用方不能假装成功。 */
VNC_API void vnc_request_remote_size(VncSession* s, int width, int height);

/* ========================================================================
 * 剪贴板
 * ====================================================================== */

VNC_API void vnc_request_clipboard(VncSession* s);
VNC_API void vnc_announce_clipboard(VncSession* s, int available);
VNC_API void vnc_send_clipboard(VncSession* s, const char* text);

/* ---- 扩展剪贴板：富格式 ---- */

/* 剪贴板格式位（和 rfb::clipboard* 一致）。
   为什么用 int 不用枚举：C ABI 里枚举大小不确定，
   用 int 保证跨编译器一致。 */
#define VNC_CLIPBOARD_UTF8  (1 << 0)
#define VNC_CLIPBOARD_RTF   (1 << 1)
#define VNC_CLIPBOARD_HTML  (1 << 2)
#define VNC_CLIPBOARD_DIB   (1 << 3)
#define VNC_CLIPBOARD_FILES (1 << 4)

/* 取远端提供的剪贴板里指定格式的数据。
   format 是上面的 VNC_CLIPBOARD_* 位标志（单个 2 的幂，1<<0..4），
   不是数组下标。传多个位或越界返回 0。
   buf 为 NULL 时只返回长度；长度足够时写入并返回写入字节数；
   返回 0 表示该格式没有数据。调用方负责分配 buf。 */
VNC_API size_t vnc_get_clipboard_data(VncSession* s, int format,
                                       uint8_t* buf, size_t capacity);

/* 取远端剪贴板支持的格式位掩码。0 表示只有纯文本（旧协议）。 */
VNC_API unsigned vnc_get_clipboard_formats(VncSession* s);

/* 发送富格式剪贴板数据。format 是 VNC_CLIPBOARD_* 位标志（单个 2 的幂）。
   和 vnc_send_clipboard 的区别：这个走扩展剪贴板的 Provide 动作，
   服务器支持时保留 RTF/HTML 等富格式；不支持时调用方应回退到
   vnc_send_clipboard 发纯文本。 */
/* Apple 图片剪贴板（实验性）：发送 PNG 到 Apple 对端。返回 1=已发出。
   非 Apple 对端 / 通道未激活 / PNG 签名非法 / 队列满都返回 0。 */
VNC_API int vnc_send_apple_image(VncSession* s, const uint8_t* png, size_t len);

/* Apple 图片剪贴板（实验性）：注册远端 PNG 回调（事件循环线程触发，
   data 只在回调期间有效）。fn 可为 null（取消）。 */
VNC_API void vnc_set_apple_image_callback(
  VncSession* s,
  void (*fn)(void* ud, const uint8_t* data, size_t len),
  void* ud);

/* Apple RTF 剪贴板（#48 双向）：发送 RTF 给 Apple 对端。
   返回 1=已入队，0=非 Apple 对端/通道未激活/RTF 头非法/队列满。 */
VNC_API int vnc_send_apple_rtf(VncSession* s, const uint8_t* rtf, uint32_t len);

/* Apple RTF 剪贴板（#48）：注册远端 RTF 回调（事件循环线程触发，
   data 只在回调期间有效）。fn 可为 null（取消）。
   注意：RTF/HTML 走**独立回调**到达，与传统 ServerCutText 纯文本
   路径并行（双子代理审查 C#-#3 结案，2026-12-29——托管侧聚焦路径
   的富格式由这些回调驱动，不是漏读；配对逻辑见 RemoteRichPairing）。 */
VNC_API void vnc_set_apple_rtf_callback(
  VncSession* s,
  void (*fn)(void* ud, const uint8_t* data, size_t len),
  void* ud);

/* Apple HTML 剪贴板（#48）：注册远端 HTML 回调（事件循环线程触发，
   data 只在回调期间有效）。fn 可为 null（取消）。
   data 是**已转成 Windows CF_HTML 格式**的字节（含版本头与字节偏移）。 */
VNC_API void vnc_set_apple_html_callback(
  VncSession* s,
  void (*fn)(void* ud, const uint8_t* data, size_t len),
  void* ud);

VNC_API int vnc_send_clipboard_data(VncSession* s, int format,
                                     const uint8_t* data, size_t len);

/* ========================================================================
 * 编码 / 画质
 * ====================================================================== */

VNC_API void vnc_set_encoding(VncSession* s, int encoding);
VNC_API void vnc_set_compress_level(VncSession* s, int level);
VNC_API void vnc_set_quality_level(VncSession* s, int level);

/* ========================================================================
 * 多显示器
 *
 * screens 是 size 个 int 的数组，每 4 个一组：
 *   [x, y, 宽, 高]
 * ====================================================================== */

VNC_API void vnc_request_screen_layout(VncSession* s, int width, int height,
                                       const int* screens, int count);

/* ========================================================================
 * 测试 / 元信息
 * ====================================================================== */

/* 非阻塞停止请求；最终销毁仍须在非回调线程等待退出。 */
VNC_API void vnc_request_stop(VncSession* s);
/* 复制已发布 BGRX 快照；返回 0 成功、1 无帧、-1 容量不足/参数错误。
   width/height 始终返回当前快照尺寸，可用 NULL data 查询尺寸。 */
VNC_API int vnc_copy_frame(VncSession* s, uint8_t* data, size_t capacity,
                            int stride, int* width, int* height);
/* 只拷贝脏矩形到目标缓冲的 (destX, destY) 处，用于 4K 脏矩形合成。
   返回 0 成功、1 无数据（矩形完全在帧外或空帧）、-1 参数错误/容量不足。 */
VNC_API int vnc_copy_frame_rect(VncSession* s, uint8_t* data, size_t capacity,
                                 int destStride, int destX, int destY,
                                 int rectX, int rectY, int rectW, int rectH);
VNC_API const char* vnc_version(void);

/* ========================================================================
 * 自动更新
 *
 * 复用 src/common/core/UpdateChecker：GitHub Releases API 查询 +
 * 域名白名单 + 强制 SHA-256 校验 + 静默安装。
 * 所有函数都是阻塞的（内部走 WinHTTP），调用方必须放到后台线程。
 * 字符串一律 UTF-8，输出缓冲由调用方提供。
 * ====================================================================== */

/* 查询最新发行版。成功返回 0，并把字段写进调用方缓冲；
   失败返回负数并把原因写进 err。字段用 NULL 表示"不关心"。
   版本比较由调用方自己做（见 vnc_compare_versions）。 */
typedef struct VncReleaseInfo {
  char version[64];
  char name[256];
  char publishedAt[64];
  char htmlUrl[1024];
  char downloadUrl[1024];
  char checksumUrl[1024];
  long long size;
  /* 发行说明可能很长，单独由调用方给缓冲 */
  char* notes;
  size_t notesCapacity;
} VncReleaseInfo;

VNC_API int vnc_check_update(VncReleaseInfo* info, char* err, size_t errLen);

/* 语义化版本比较：a<b 返回 -1，相等 0，a>b 返回 1。 */
VNC_API int vnc_compare_versions(const char* a, const char* b);

/* 下载 → 校验 → 静默安装更新版本。成功返回 0。
   checksumUrl 为空时直接拒绝（安全要求，不提供免校验安装）。 */
VNC_API int vnc_download_and_install(const char* url, const char* checksumUrl,
                                     const char* version,
                                     char* err, size_t errLen);

/* 下载进度回调。在原生下载线程里被反复调用（不保证在 UI 线程）。
   downloaded：已下载字节数；total：总字节数（服务器没给 Content-Length 时为 0）；
   phase：0=下载中，1=校验中，2=安装启动中。返回值不关心。 */
typedef void (*VncDownloadProgressFn)(unsigned long long downloaded,
                                      unsigned long long total, int phase,
                                      void* userdata);

/* 带进度的下载 → 校验 → 静默安装。其余行为和
   vnc_download_and_install 一致（同样拒绝不可信域名 / 空校验文件）。
   progress 为 NULL 时等价于 vnc_download_and_install。
   mirrorPrefix：可选的下载镜像前缀（如 "https://ghproxy.com/"），
   为空表示直连。镜像只用于加速下载，SHA-256 校验仍强制。 */
VNC_API int vnc_download_and_install_ex(const char* url, const char* checksumUrl,
                                        const char* version,
                                        const char* mirrorPrefix,
                                        VncDownloadProgressFn progress,
                                        void* userdata,
                                        char* err, size_t errLen);

/* 请求取消正在进行的下载/校验。可从任意线程调用。
   置位后下载循环在下一个数据块处停下并删除残缺安装包；
   校验通过、即将启动安装时取消同样有效（不会拉起安装）。
   安装脚本启动后再取消无效。
   取消成功时 vnc_download_and_install_ex 的 err 为 "CANCELLED"。 */
VNC_API void vnc_cancel_update();

/* 清除取消标志。开始一次新的下载前由 UI 调用——
   必须在起下载线程之前，否则会吞掉这期间的取消请求。 */
VNC_API void vnc_reset_update_cancel();

/* ========================================================================
 * 全局日志回调
 *
 * 原生核心（VncSession 等）的 vlog 是**全局单例**（core::LogWriter），
 * 不随会话走。默认没有绑定任何输出目标，所有 vlog 全部静默丢弃——
 * 结果就是用户只能看到托管层的 RunLog，连接握手失败、RTT 不可用、
 * 协议错误这些核心日志都看不到。
 *
 * vnc_set_log_callback 把一个托管回调挂上去，核心日志（ERROR/INFO/
 * DEBUG 按当前 level）统一转发过来，由前端写进同一份日志文件。
 *
 * 回调签名：ud 原样回传；level 是 LogWriter 级别（0=ERROR, 30=INFO,
 * 100=DEBUG）；name 是日志源名（如 "VncSession"）；msg 是 UTF-8 文本。
 * 可能从任意内部线程调用，前端必须自行切线程。
 *
 * 传 cb=NULL 取消回调。进程内只需设置一次（全局生效）。
 * ====================================================================== */
typedef void (*VncLogFn)(void* ud, int level, const char* name, const char* msg);

VNC_API void vnc_set_log_callback(VncLogFn cb, void* ud);

/* 设置核心日志级别：0=只 ERROR, 30=+INFO（默认）, 100=+DEBUG。
   必须在 vnc_set_log_callback 之后调用（也影响已有 LogWriter 实例）。 */
VNC_API void vnc_set_log_level(int level);

/* #82 补全：取累计接收字节数的 64 位原值（末尾追加，不改旧 ABI 签名）。
   不变量（可判定）：对同一会话连续读取，*bytes 单调不减；累计超过
   4GB（2^32 字节）后不钳位在 0xFFFFFFFF、不回绕清零。s 或 bytes 为
   NULL 时安全返回。vnc_get_stats 的 unsigned* bytes 为兼容旧 ABI
   保持 32 位，长会话的速率差分与累计流量必须改用本口。 */
VNC_API void vnc_get_total_bytes64(VncSession* s, unsigned long long* bytes);

#ifdef __cplusplus
}  /* extern "C" */
#endif

#endif  /* TUPIGVNC_VNCABI_H_ */
