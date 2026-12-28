/*
 * TuPigVNC · 原生核心 C ABI 实现（阶段 1 完整版）
 *
 * 所有 extern "C" 入口都做异常边界：任何 C++ 异常都在 DLL 内部
 * 转成错误码 / 静默吞掉，绝不跨越 C ABI 边界（否则会直接终止进程）。
 */

#include "VncAbi.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <exception>
#include <string>
#include <string_view>

/* 版本号由 CMake 注入；单独编译本文件时给个兜底，避免宏未定义 */
#ifndef TUPIGVNC_VERSION_STRING
#  define TUPIGVNC_VERSION_STRING "0.0.0"
#endif

#include <core/Logger.h>
#include <core/LogWriter.h>
#include <core/UpdateChecker.h>

#include "VncSession.h"

namespace {

/* 把字符串写进 C 风格缓冲（保证 '\0' 结尾，超长截断）。
   错误缓冲和结构体里的定长字符串共用这一份实现。

   ⚠ 参数必须是 std::string_view，不能是 const std::string&。
   本函数的调用点几乎全在 catch 块里，传进去的是 e.what()（const char*）
   和字面量——若形参是 const std::string&，编译器会在这时**构造临时
   std::string**，那是会分配内存、会抛 bad_alloc 的操作。异常处理器
   本身再抛异常，异常就直接冲出 C ABI 边界（MSVC 上是 std::terminate）。
   string_view 的构造是 noexcept 的，从根上堵死这条路径。 */
void copyError(char* dest, size_t capacity, std::string_view message)
{
  if (dest == nullptr || capacity == 0)
    return;

  const size_t n = (message.size() < capacity - 1) ? message.size() : capacity - 1;
  std::memcpy(dest, message.data(), n);
  dest[n] = '\0';
}

/* ---- 全局日志转发 ----
   核心的 vlog 是全局单例（core::LogWriter），没有绑定 Logger 时
   write() 直接返回，日志全丢。这里实现一个 Logger 子类把日志转发
   到托管回调，前端就能在一份文件里看到握手/RTT/协议错误等全部细节。

   为什么用全局单例而不是塞进 VncCallbacks：vlog 是进程级静态对象，
   不属于某个会话；而且日志需要在 vnc_create 之前就能工作。 */
/* 为什么是 atomic 而不是普通全局变量：
   vnc_set_log_callback 在 UI 线程写，而 write() 在**任意**内部线程
   （网络线程、事件循环线程）读，两者并发就是 C++ 意义上的 data race，
   标准规定是未定义行为——编译器完全可以把读提升/重排，或者把
   「先读 cb 再读 ud」优化成读到不一致的一对。实际崩溃形态是拿着
   新 cb 配旧 ud（或反过来），回调进一个已经失效的上下文。

   ⚠ 写入顺序必须是「先 ud 后 cb」，读取顺序「先 cb 后 ud」：
   release/acquire 配对保证读到非空 cb 时，本次设置的 ud 一定可见。
   反过来先写 cb 的话，另一个线程可能看到新 cb 配旧 ud（nullptr）。 */
std::atomic<VncLogFn> g_logCb{nullptr};
std::atomic<void*> g_logUd{nullptr};

class ForwardingLogger : public core::Logger {
public:
  ForwardingLogger() : core::Logger("core") {}

  void write(int level, const char* logname, const char* message) override
  {
    /* acquire 读：保证下面的 g_logUd 读到的不是「cb 已更新、ud 还没写」
       的中间状态。 */
    VncLogFn cb = g_logCb.load(std::memory_order_acquire);
    if (cb == nullptr)
      return;
    void* ud = g_logUd.load(std::memory_order_relaxed);

    /* 必须兜住所有异常。
       这是个 C++ 虚函数，但回调进的是托管代码——托管侧一旦抛
       （RunLog 写盘失败、磁盘满、权限不足等），异常会穿回 C++
       再穿回 C ABI 边界，那是未定义行为（在 MSVC 上通常是
       直接 terminate）。
       当前 VncLogSink → RunLog.Write 内部吞了所有异常所以没炸，
       但那是**隐式契约**——RunLog 哪天改了一个 catch 就变成崩溃。
       日志写不进去绝不能让整个程序挂掉。 */
    try {
      cb(ud, level, logname, message);
    } catch (...) {
      // 日志回调失败静默忽略，不影响主流程。
    }
  }
};

/* 函数内静态，保证只构造一次；registerLogger 在第一次 set 时做。 */
ForwardingLogger& forwardingLogger()
{
  static ForwardingLogger logger;
  return logger;
}

}  // namespace

/* ============ ABI 行车记录仪（缝迁移第 1 步） ============
 * 每个入口调用 s->abiCall(name) 记一次数；perf 日志周期性导出
 * abiSnapshot()，作为后续缝迁移各步骤的「行为未漂移」基线。
 * 不变量：打点绝不能改变原函数的语义——判空在打点之后、
 * 打点本身不抛（atomic relaxed + mutex），任何失败只影响计数精度。 */
static void abiGuard(VncSession* s, const char* name)
{
  if (s != nullptr)
    s->abiCall(name);
}

/* 无会话参数的全局入口（更新检查等）打点：挂在一个进程级计数器上。 */
static std::atomic<unsigned>& globalAbiCounter()
{
  static std::atomic<unsigned> counter{0};
  return counter;
}
static void abiGlobalCall(const char* /*name*/)
{
  globalAbiCounter().fetch_add(1, std::memory_order_relaxed);
}

extern "C" {

//////////////////////////// 会话生命周期 ////////////////////////////

VNC_API VncSession* vnc_create(const VncCallbacks* cb)
{
  abiGlobalCall("vnc_create");
  try {
    return new VncSession(cb);
  } catch (...) {
    return nullptr;
  }
}

VNC_API int vnc_connect(VncSession* s, const char* host, int port,
                        char* err, size_t errLen)
{
  abiGuard(s, "vnc_connect");
  try {
    if (s == nullptr || host == nullptr || *host == '\0' ||
        port <= 0 || port > 65535) {
      copyError(err, errLen, "invalid argument");
      return -1;
    }

    std::string message;
    if (!s->connectTo(host, port, &message)) {
      copyError(err, errLen, message);
      /* #39：用户主动取消不能报成网络错误，单独给一个结果码，
         界面据此走「已取消」而不是弹错误框。 */
      if (message == "CANCELLED")
        return -6;
      return -2;
    }

    return 0;
  } catch (const std::exception& e) {
    copyError(err, errLen, e.what());
    return -5;
  } catch (...) {
    copyError(err, errLen, "unknown exception");
    return -5;
  }
}

VNC_API void vnc_start_loop(VncSession* s)
{
  abiGuard(s, "vnc_start_loop");
  try {
    if (s != nullptr)
      s->startLoop();
  } catch (const std::exception& e) {
    /* 线程起不来时事件循环完全不动，必须让调用方知道，
       否则界面会一直停在「连接中」。

       catch 块里的异常不会被兄弟 catch 接住，会直接冲出 C ABI 边界。
       拼字符串可能 bad_alloc、reportFatalError 里也可能抛，再包一层。 */
    try {
      s->reportFatalError(std::string("failed to start event loop: ") +
                          e.what());
    } catch (...) {
    }
  } catch (...) {
    try {
      s->reportFatalError("failed to start event loop: unknown exception");
    } catch (...) {
    }
  }
}

VNC_API void vnc_request_stop(VncSession* s)
{
  /* signalStop() 会碰条件变量 / 互斥量，理论上可能抛异常；
     异常一旦越过 C ABI 边界就是直接终止进程，必须在这里兜住。 */
  if (s == nullptr)
    return;
  abiGuard(s, "vnc_request_stop");
  try {
    s->signalStop();
  } catch (...) {
    /* 停止请求是「尽力而为」：失败也不该让宿主进程崩掉 */
  }
}

VNC_API int vnc_copy_frame(VncSession* s, uint8_t* data, size_t capacity,
                           int stride, int* width, int* height)
{
  abiGuard(s, "vnc_copy_frame");
  try { return s ? s->copyFrame(data, capacity, stride, width, height) : -1; }
  catch (...) { return -5; }
}

VNC_API int vnc_copy_frame_rect(VncSession* s, uint8_t* data, size_t capacity,
                                 int destStride, int destX, int destY,
                                 int rectX, int rectY, int rectW, int rectH)
{
  abiGuard(s, "vnc_copy_frame_rect");
  try {
    return s ? s->copyFrameRect(data, capacity, destStride,
                                destX, destY, rectX, rectY, rectW, rectH) : -1;
  } catch (...) { return -5; }
}

VNC_API void vnc_stop(VncSession* s)
{
  abiGuard(s, "vnc_stop");
  try {
    if (s != nullptr)
      s->requestStop();
  } catch (...) {
  }
}

/* ==== 缝迁移第 3 步：托管驱动事件循环 ==== */

VNC_API int vnc_loop_prepare(VncSession* s)
{
  abiGuard(s, "vnc_loop_prepare");
  try {
    if (s != nullptr)
      return s->loopPrepare() ? 1 : 0;
  } catch (...) {
  }
  return 0;
}

VNC_API int vnc_pump_once(VncSession* s, int timeoutMs)
{
  abiGuard(s, "vnc_pump_once");
  if (s == nullptr)
    return 0;
  /* 越界钳制：负数和超大值都按默认 100ms 处理，驱动方 bug 不放大成
     忙转（0 反而是合法值——不等待直接轮询）。 */
  if (timeoutMs < 0 || timeoutMs > 1000)
    timeoutMs = 100;
  try {
    return s->pumpOnce(timeoutMs) ? 1 : 0;
  } catch (const std::exception& e) {
    try {
      s->reportFatalError(std::string("pump failed: ") + e.what());
    } catch (...) {
    }
  } catch (...) {
    try {
      s->reportFatalError("pump failed: unknown exception");
    } catch (...) {
    }
  }
  return 0;
}

VNC_API void vnc_loop_complete(VncSession* s)
{
  abiGuard(s, "vnc_loop_complete");
  try {
    if (s != nullptr)
      s->loopComplete();
  } catch (...) {
  }
}

VNC_API void vnc_destroy(VncSession* s)
{
  if (s == nullptr)
    return;

  /* 关键：绝不能在事件循环线程里 delete 会话。
     那会析构一个仍然 joinable 的 std::thread（标准规定直接 std::terminate），
     就算侥幸不崩，runLoop 还在读已释放的 this，是明确的 use-after-free。
     C# 侧最自然的写法就是「收到致命错误回调 → 销毁会话」，正好踩中。

     这里退化成「只请求停止 + 标记待销毁」，由事件循环线程退出前自己释放。
     宁可晚一点释放，也不能崩进程。

     requestStop() 内部会 join 事件循环线程，join() 是可抛的
     （std::system_error），所以整段都必须包在 try 里——
     异常一旦越过 C ABI 边界就是 std::terminate。 */
  abiGuard(s, "vnc_destroy");
  try {
    if (s->isOnEventLoopThread()) {
      s->requestStop();
      s->markForDeferredDelete();
      return;
    }

    /* 非循环线程：先仲裁所有权，赢了才 delete。
       「循环线程已 claim」和「reaper 已经起来」之间没有窗口——
       claimDestroy() 与起 reaper 在同一个 if 表达式里同步完成，
       所以抢输时一定有人负责释放，不会泄漏。
       反过来若不仲裁，双方各 delete 一次就是双重释放。 */
    if (!s->claimDestroy())
      return;
    delete s;
  } catch (...) {
    /* 销毁失败也绝不能把异常放出去 */
  }
}

//////////////////////////// 帧缓冲 ////////////////////////////

VNC_API void vnc_set_framebuffer(VncSession* s, uint8_t* data,
                                 int width, int height, int stride)
{
  abiGuard(s, "vnc_set_framebuffer");
  try {
    if (s != nullptr)
      s->setFramebuffer(data, width, height, stride);
  } catch (...) {
  }
}

//////////////////////////// 输入 ////////////////////////////

VNC_API void vnc_send_key(VncSession* s, int systemKeyCode,
                          uint32_t keyCode, uint32_t keySym)
{
  abiGuard(s, "vnc_send_key");
  try {
    if (s != nullptr)
      s->sendKey(systemKeyCode, keyCode, keySym);
  } catch (...) {
  }
}

VNC_API void vnc_send_key_release(VncSession* s, int systemKeyCode)
{
  abiGuard(s, "vnc_send_key_release");
  try {
    if (s != nullptr)
      s->sendKeyRelease(systemKeyCode);
  } catch (...) {
  }
}

VNC_API void vnc_send_pointer(VncSession* s, int x, int y,
                              uint16_t buttonmask)
{
  abiGuard(s, "vnc_send_pointer");
  try {
    if (s != nullptr)
      s->sendPointer(x, y, buttonmask);
  } catch (...) {
  }
}

VNC_API void vnc_refresh(VncSession* s)
{
  abiGuard(s, "vnc_refresh");
  try {
    if (s != nullptr)
      s->refresh();
  } catch (...) {
  }
}

//////////////////////////// 剪贴板 ////////////////////////////

VNC_API void vnc_request_clipboard(VncSession* s)
{
  abiGuard(s, "vnc_request_clipboard");
  try {
    if (s != nullptr)
      s->requestClipboard();
  } catch (...) {
  }
}

VNC_API void vnc_announce_clipboard(VncSession* s, int available)
{
  abiGuard(s, "vnc_announce_clipboard");
  try {
    if (s != nullptr)
      s->announceClipboard(available);
  } catch (...) {
  }
}

VNC_API void vnc_send_clipboard(VncSession* s, const char* text)
{
  abiGuard(s, "vnc_send_clipboard");
  try {
    if (s != nullptr)
      s->sendClipboard(text);
  } catch (...) {
  }
}

VNC_API size_t vnc_get_clipboard_data(VncSession* s, int format,
                                       uint8_t* buf, size_t capacity)
{
  abiGuard(s, "vnc_get_clipboard_data");
  try {
    /* format 是位标志（VNC_CLIPBOARD_* = 1<<0..4），不是下标。
       校验范围是 1..16；具体是否是单个 2 的幂由 getRemoteClipboard
       内部再判。 */
    if (s == nullptr || format <= 0 || format > (1 << 4))
      return 0;
    const std::vector<uint8_t> data = s->getRemoteClipboard(format);
    if (data.empty())
      return 0;
    /* buf 为 NULL 只查长度。 */
    if (buf == nullptr)
      return data.size();
    const size_t copy = std::min(capacity, data.size());
    std::memcpy(buf, data.data(), copy);
    return copy;
  } catch (...) {
    return 0;
  }
}

VNC_API unsigned vnc_get_clipboard_formats(VncSession* s)
{
  abiGuard(s, "vnc_get_clipboard_formats");
  try {
    return s != nullptr ? s->getRemoteClipboardMask() : 0u;
  } catch (...) {
    return 0;
  }
}

VNC_API int vnc_send_clipboard_data(VncSession* s, int format,
                                     const uint8_t* data, size_t len)
{
  abiGuard(s, "vnc_send_clipboard_data");
  try {
    if (s == nullptr || data == nullptr || len == 0)
      return 0;
    /* format 是位标志（1<<0..4），不是下标。 */
    if (format <= 0 || format > (1 << 4))
      return 0;
    return s->sendExtendedClipboard(format, data, len) ? 1 : 0;
  } catch (...) {
    return 0;
  }
}

/* Apple 图片剪贴板（实验性）：发送 PNG 到 Apple 对端。
   返回 1=已发出，0=未发出（非 Apple 对端/通道未激活/签名非法/队列满）。
   调用方据此决定是否回退文本提示。 */
VNC_API int vnc_send_apple_image(VncSession* s, const uint8_t* png, size_t len)
{
  abiGuard(s, "vnc_send_apple_image");
  try {
    if (s == nullptr || png == nullptr || len == 0 || len > 0xFFFFFFFFull)
      return 0;
    return s->sendAppleImage(png, (uint32_t)len) ? 1 : 0;
  } catch (...) {
    return 0;
  }
}

/* Apple 图片剪贴板（实验性）：注册远端 PNG 回调。
   fn(user, data, len) 在事件循环线程触发，data 只在回调期间有效。
   fn 可为 null（取消）。 */
VNC_API void vnc_set_apple_image_callback(
  VncSession* s,
  void (*fn)(void* ud, const uint8_t* data, size_t len),
  void* ud)
{
  abiGuard(s, "vnc_set_apple_image_callback");
  try {
    if (s == nullptr)
      return;
    if (fn == nullptr) {
      s->setAppleImageHandler(nullptr);
      return;
    }
    s->setAppleImageHandler([fn, ud](const uint8_t* data, size_t len) {
      fn(ud, data, len);
    });
  } catch (...) {
  }
}

/* Apple RTF 剪贴板（#48 双向）：发送 RTF 给 Apple 对端。 */
VNC_API int vnc_send_apple_rtf(VncSession* s, const uint8_t* rtf, uint32_t len)
{
  abiGuard(s, "vnc_send_apple_rtf");
  try {
    if (s == nullptr || rtf == nullptr || len == 0)
      return 0;
    return s->sendAppleRtf(rtf, len) ? 1 : 0;
  } catch (...) {
    return 0;
  }
}

/* Apple RTF 剪贴板（#48）：注册远端 RTF 回调。
   fn(user, data, len) 在事件循环线程触发，data 只在回调期间有效。
   fn 可为 null（取消）。 */
VNC_API void vnc_set_apple_rtf_callback(
  VncSession* s,
  void (*fn)(void* ud, const uint8_t* data, size_t len),
  void* ud)
{
  abiGuard(s, "vnc_set_apple_rtf_callback");
  try {
    if (s == nullptr)
      return;
    if (fn == nullptr) {
      s->setAppleRtfHandler(nullptr);
      return;
    }
    s->setAppleRtfHandler([fn, ud](const uint8_t* data, size_t len) {
      fn(ud, data, len);
    });
  } catch (...) {
  }
}

//////////////////////////// 会话选项 ////////////////////////////
/* 监听模式：绑定端口等服务器反向连入。阻塞；超时或失败返回负值，
   原因写进 err 缓冲。对照原版 -listen。 */

/* Apple HTML 剪贴板（#48）：注册远端 HTML 回调。
   fn(user, data, len) 在事件循环线程触发，data 只在回调期间有效。
   fn 可为 null（取消）。 */
VNC_API void vnc_set_apple_html_callback(
  VncSession* s,
  void (*fn)(void* ud, const uint8_t* data, size_t len),
  void* ud)
{
  abiGuard(s, "vnc_set_apple_html_callback");
  try {
    if (s == nullptr)
      return;
    if (fn == nullptr) {
      s->setAppleHtmlHandler(nullptr);
      return;
    }
    s->setAppleHtmlHandler([fn, ud](const uint8_t* data, size_t len) {
      fn(ud, data, len);
    });
  } catch (...) {
  }
}

VNC_API int vnc_listen(VncSession* s, int port, int acceptTimeoutMs,
                       char* err, size_t errLen)
{
  abiGuard(s, "vnc_listen");
  try {
    /* 负超时没有意义，当参数错误拒绝，别让它变成「永远等」。 */
    if (s == nullptr || port <= 0 || port > 65535 || acceptTimeoutMs < 0) {
      copyError(err, errLen, "invalid port or timeout");
      return -1;
    }
    std::string message;
    if (!s->listenAndAccept(port, acceptTimeoutMs, &message)) {
      copyError(err, errLen, message);
      return -2;
    }
    return 0;
  } catch (const std::exception& e) {
    copyError(err, errLen, e.what());
    return -5;
  } catch (...) {
    copyError(err, errLen, "unknown exception");
    return -5;
  }
}

VNC_API void vnc_set_shared(VncSession* s, int shared)
{
  abiGuard(s, "vnc_set_shared");
  try {
    if (s != nullptr)
      s->setSharedFlag(shared != 0);
  } catch (...) {
  }
}

//////////////////////////// 安全类型 ////////////////////////////

VNC_API int vnc_set_security_types(VncSession* s, const char* types)
{
  abiGuard(s, "vnc_set_security_types");
  try {
    if (s == nullptr || types == nullptr)
      return -1;
    return s->setSecurityTypes(types);
  } catch (...) {
    return -1;
  }
}

VNC_API void vnc_set_x509_ca(VncSession* s, const char* path)
{
  abiGuard(s, "vnc_set_x509_ca");
  try {
    if (s != nullptr)
      s->setX509CA(path);
  } catch (...) {
  }
}

VNC_API void vnc_set_x509_crl(VncSession* s, const char* path)
{
  abiGuard(s, "vnc_set_x509_crl");
  try {
    if (s != nullptr)
      s->setX509CRL(path);
  } catch (...) {
  }
}

//////////////////////////// 音频 ////////////////////////////

VNC_API void vnc_set_audio_enabled(VncSession* s, int enabled)
{
  abiGuard(s, "vnc_set_audio_enabled");
  try {
    if (s != nullptr)
      s->setAudioEnabled(enabled != 0);
  } catch (...) {
  }
}

VNC_API int vnc_audio_available(VncSession* s)
{
  abiGuard(s, "vnc_audio_available");
  try {
    return (s != nullptr && s->isAudioAvailable()) ? 1 : 0;
  } catch (...) {
    return 0;
  }
}

//////////////////////////// 网络统计 ////////////////////////////

VNC_API void vnc_get_stats(VncSession* s, unsigned* updates,
                           unsigned* pixels, unsigned* bytes,
                           unsigned long long* bitsPerSecond)
{
  abiGuard(s, "vnc_get_stats");
  try {
    if (s == nullptr)
      return;
    const VncSession::Stats stats = s->copyStats();
    if (updates != nullptr) *updates = stats.updates;
    if (pixels != nullptr) *pixels = stats.pixels;
    if (bytes != nullptr) *bytes = stats.bytes;
    if (bitsPerSecond != nullptr) *bitsPerSecond = stats.bitsPerSecond;
  } catch (...) {
  }
}

VNC_API void vnc_get_extended_stats(VncSession* s, unsigned* rttMs,
                                    unsigned* lastFrameGapMs,
                                    unsigned* droppedFrames,
                                    unsigned* rttUnsupported)
{
  abiGuard(s, "vnc_get_extended_stats");
  try {
    if (s == nullptr)
      return;
    const VncSession::Stats stats = s->copyStats();
    if (rttMs != nullptr) *rttMs = stats.rttMs;
    if (lastFrameGapMs != nullptr) *lastFrameGapMs = stats.lastFrameGapMs;
    if (droppedFrames != nullptr) *droppedFrames = stats.droppedFrames;
    if (rttUnsupported != nullptr) *rttUnsupported = stats.rttUnsupported;
  } catch (...) {
  }
}

/* 活 2（2026-12-14）：剪贴板接收诊断计数查询口。
   ⚠ C ABI 按位置读：新字段只许追加在参数表末尾，不许插中间——
   否则旧托管侧二进制读到错位数据。 */
VNC_API void vnc_get_clipboard_reception(VncSession* s,
                                         unsigned* serverCutTextCount,
                                         unsigned* notifyCount,
                                         unsigned* provideCount,
                                         unsigned* capsReceived)
{
  abiGuard(s, "vnc_get_clipboard_reception");
  try {
    if (s == nullptr)
      return;
    const VncSession::Stats stats = s->copyStats();
    if (serverCutTextCount != nullptr) *serverCutTextCount = stats.clipServerCutText;
    if (notifyCount != nullptr) *notifyCount = stats.clipNotify;
    if (provideCount != nullptr) *provideCount = stats.clipProvide;
    if (capsReceived != nullptr) *capsReceived = stats.clipCaps;
  } catch (...) {
  }
}

/* 活 6：Apple 私有剪贴板通道状态。
   0=未启用 1=Active 2=Degraded；guardBlocked=被守卫拦下的扩展发送次数。
   托管层用 channelState 区分「Apple 私有通道」与「标准扩展通道」——
   Apple 通道下扩展能力通告(capsReceived)恒为 0，不能据此说「不支持」。 */
VNC_API void vnc_get_apple_channel(VncSession* s,
                                   unsigned* channelState,
                                   unsigned* guardBlocked)
{
  abiGuard(s, "vnc_get_apple_channel");
  try {
    if (s == nullptr)
      return;
    const VncSession::Stats stats = s->copyStats();
    if (channelState != nullptr) *channelState = stats.appleChannelState;
    if (guardBlocked != nullptr) *guardBlocked = stats.appleGuardBlocked;
  } catch (...) {
  }
}

/* #47：文件粘贴能力（只读探测结论）。
   0=Unknown、1=Supported、2=NotSupported。
   托管层据此区分「对端不支持文件」与「还没探测到」——对未知情况说
   「不支持」是没有依据的。 */
VNC_API void vnc_get_file_paste_capability(VncSession* s,
                                           unsigned* capability)
{
  abiGuard(s, "vnc_get_file_paste_capability");
  try {
    if (s == nullptr)
      return;
    const VncSession::Stats stats = s->copyStats();
    if (capability != nullptr) *capability = stats.filePasteCapability;
  } catch (...) {
  }
}

/* #79：因事件队列满而被丢弃的操作数（诊断用）。 */
VNC_API void vnc_get_dropped_queued_events(VncSession* s,
                                        unsigned* dropped)
{
  abiGuard(s, "vnc_get_dropped_queued_events");
  try {
    if (s == nullptr)
      return;
    const VncSession::Stats stats = s->copyStats();
    if (dropped != nullptr) *dropped = stats.droppedQueuedEvents;
  } catch (...) {
  }
}

/* 行车记录仪快照（缝迁移第 1 步）。 */
VNC_API size_t vnc_get_abi_snapshot(VncSession* s, char* buf, size_t cap)
{
  try {
    if (s == nullptr)
      return 0;
    const std::string snap = s->abiSnapshot();
    if (buf == nullptr)
      return snap.size() + 1;
    const size_t n = std::min(cap - 1, snap.size());
    std::memcpy(buf, snap.c_str(), n);
    buf[n] = '\0';
    return n + 1;
  } catch (...) {
    return 0;
  }
}

VNC_API void vnc_get_frame_timing(VncSession* s, unsigned long long* decodeUs,
                                  unsigned long long* copyUs,
                                  unsigned long long* frameUs,
                                  unsigned long long* completedFrames)
{
  if (decodeUs) *decodeUs = 0;
  if (copyUs) *copyUs = 0;
  if (frameUs) *frameUs = 0;
  if (completedFrames) *completedFrames = 0;
  abiGuard(s, "vnc_get_frame_timing");
  try {
    if (!s) return;
    const auto stats = s->copyStats();
    if (decodeUs) *decodeUs = stats.diagDecodeUs;
    if (copyUs) *copyUs = stats.diagCopyUs;
    if (frameUs) *frameUs = stats.diagFrameUs;
    if (completedFrames) *completedFrames = stats.diagCompletedFrames;
  } catch (...) { }
}

VNC_API void vnc_get_frame_request_samples(VncSession* s, unsigned* medianMs,
                                           unsigned* count, unsigned* continuous)
{
  if (medianMs) *medianMs = 0;
  if (count) *count = 0;
  if (continuous) *continuous = 0;
  abiGuard(s, "vnc_get_frame_request_samples");
  try {
    if (!s) return;
    const auto stats = s->copyStats();
    if (medianMs) *medianMs = stats.frameRequestMedianMs;
    if (count) *count = stats.frameRequestSampleCount;
    if (continuous) *continuous = stats.frameRequestUnavailableContinuous;
  } catch (...) { }
}

VNC_API int vnc_rtt_measured(VncSession* s)
{
  abiGuard(s, "vnc_rtt_measured");
  try {
    if (s == nullptr)
      return 0;
    const VncSession::Stats stats = s->copyStats();
    return stats.rttMeasured != 0 ? 1 : 0;
  } catch (...) {
    return 0;
  }
}

VNC_API void vnc_measure_rtt(VncSession* s)
{
  abiGuard(s, "vnc_measure_rtt");
  try {
    if (s != nullptr)
      s->measureRtt();
  } catch (...) {
  }
}

VNC_API void vnc_set_auto_select_quality(VncSession* s, int enabled)
{
  abiGuard(s, "vnc_set_auto_select_quality");
  try {
    if (s != nullptr)
      s->setAutoSelectQuality(enabled != 0);
  } catch (...) {
  }
}

/* 本核心编译进去的安全类型，写进调用方缓冲。返回写入的字节数（不含结尾 '\0'），
   缓冲不够时截断并返回 -1。 */
VNC_API int vnc_security_types(char* buffer, size_t capacity)
{
  abiGlobalCall("vnc_security_types");
  try {
    const std::string types = VncSession::availableSecurityTypes();

    /* 缓冲不够时**什么都不写**，直接返回 -1。
       原实现先截断写入再报错，调用方拿到的是一份被截断的类型串，
       照着它去协商会漏掉类型——这类「看起来成功」的失败必须避免。 */
    if (buffer == nullptr || capacity == 0 || types.size() >= capacity)
      return -1;

    copyError(buffer, capacity, types);
    return static_cast<int>(types.size());
  } catch (...) {
    return -1;
  }
}

//////////////////////////// 编码 / 画质 ////////////////////////////

VNC_API void vnc_set_encoding(VncSession* s, int encoding)
{
  abiGuard(s, "vnc_set_encoding");
  try {
    if (s != nullptr)
      s->setEncoding(encoding);
  } catch (...) {
  }
}

VNC_API void vnc_set_compress_level(VncSession* s, int level)
{
  abiGuard(s, "vnc_set_compress_level");
  try {
    if (s != nullptr)
      s->setCompressLevel(level);
  } catch (...) {
  }
}

VNC_API void vnc_set_quality_level(VncSession* s, int level)
{
  abiGuard(s, "vnc_set_quality_level");
  try {
    if (s != nullptr)
      s->setQualityLevel(level);
  } catch (...) {
  }
}

//////////////////////////// 多显示器 ////////////////////////////

VNC_API void vnc_request_screen_layout(VncSession* s, int width, int height,
                                        const int* screens, int count)
{
  abiGuard(s, "vnc_request_screen_layout");
  try {
    if (s != nullptr)
      s->requestScreenLayout(width, height, screens, count);
  } catch (...) {
  }
}

/* 把远程桌面设成单个指定尺寸的屏幕。供「窗口变化时同步远程分辨率」用。
   服务器不支持 SetDesktopSize 时核心会忽略——调用方不能假装成功。 */
VNC_API void vnc_request_remote_size(VncSession* s, int width, int height)
{
  abiGuard(s, "vnc_request_remote_size");
  try {
    if (s == nullptr || width <= 0 || height <= 0)
      return;
    /* 单个屏幕，从 (0,0) 铺满 width×height。 */
    const int screen[4] = { 0, 0, width, height };
    s->requestScreenLayout(width, height, screen, 1);
  } catch (...) {
  }
}

//////////////////////////// 测试 / 元信息 ////////////////////////////

VNC_API void vnc_test_set_rtt_stats(VncSession* s, unsigned rttMs, int measured)
{
  abiGuard(s, "vnc_test_set_rtt_stats");
  try {
    if (s != nullptr)
      s->testSetRttStats(rttMs, measured != 0);
  } catch (...) {
  }
}

VNC_API int vnc_test_add(int a, int b)
{
  abiGlobalCall("vnc_test_add");
  try {
    /* 用 unsigned 相加再转回：有符号 int 溢出是 UB（编译器可做
       任意优化），而 ABI 是公开边界，测试钩子也不该留 UB。
       unsigned 回绕是良定义的，转回 int 时按位截断。 */
    return static_cast<int>(static_cast<unsigned>(a) + static_cast<unsigned>(b));
  } catch (...) {
    return -5;
  }
}

/* 伪造服务器「是否通告 SetDesktopSize 能力」，供回归测试用。
   真实服务器（macOS 屏幕共享等）不会通告，本地没法稳定复现握手。 */
VNC_API void vnc_test_set_supports_desktop_size(VncSession* s, int supported)
{
  abiGuard(s, "vnc_test_set_supports_desktop_size");
  try {
    if (s != nullptr)
      s->testSetSupportsSetDesktopSize(supported != 0);
  } catch (...) {
  }
}

/* 当前输入队列里排着多少待处理操作。
   用来断言「服务器不支持 SetDesktopSize 时请求根本不该入队」。 */
VNC_API int vnc_test_queued_event_count(VncSession* s)
{
  abiGuard(s, "vnc_test_queued_event_count");
  try {
    return s != nullptr ? static_cast<int>(s->testQueuedEventCount()) : -1;
  } catch (...) {
    return -1;
  }
}

/* 清空输入队列（丢弃，不执行）。 */
VNC_API void vnc_test_clear_queue(VncSession* s)
{
  abiGuard(s, "vnc_test_clear_queue");
  try {
    if (s != nullptr)
      s->testClearQueue();
  } catch (...) {
  }
}

/* RTT 测量实际使用的 fence flags（回归用）。 */
VNC_API unsigned vnc_test_rtt_fence_flags(void)
{
  abiGlobalCall("vnc_test_rtt_fence_flags");
  try {
    return VncSession::testRttFenceFlags();
  } catch (...) {
    return 0;
  }
}

VNC_API const char* vnc_version(void)
{
  /* 静态字符串，调用方只读，不涉及所有权。
     版本号来自 CMake 注入的 TUPIGVNC_VERSION_STRING，不在源码里硬编码。 */
  return "TuPigVNCCore " TUPIGVNC_VERSION_STRING " (stage 1)";
}

//////////////////////////// 自动更新 ////////////////////////////

VNC_API int vnc_check_update(VncReleaseInfo* info, char* err, size_t errLen)
{
  if (info == nullptr) {
    copyError(err, errLen, "release info buffer is null");
    return -1;
  }

  abiGlobalCall("vnc_check_update");
  try {
    core::ReleaseInfo release;
    std::string error;
    if (!core::UpdateChecker::fetchLatestRelease(&release, &error)) {
      /* 三目运算符里一边是 const char*、一边是 std::string，整个表达式
         会推导成 std::string——照样构造临时、照样可能抛 bad_alloc。
         必须显式转成 string_view，让它全程不分配。 */
      copyError(err, errLen, error.empty()
          ? std::string_view("failed to check for updates")
          : std::string_view(error));
      return -2;
    }

    copyError(info->version, sizeof(info->version), release.version);
    copyError(info->name, sizeof(info->name), release.name);
    copyError(info->publishedAt, sizeof(info->publishedAt), release.publishedAt);
    copyError(info->htmlUrl, sizeof(info->htmlUrl), release.htmlUrl);
    copyError(info->downloadUrl, sizeof(info->downloadUrl), release.downloadUrl);
    copyError(info->checksumUrl, sizeof(info->checksumUrl), release.checksumUrl);
    info->size = release.size;

    /* 发行说明用调用方给的可变缓冲，长度由它自己定。 */
    if (info->notes != nullptr && info->notesCapacity > 0) {
      const size_t len = release.notes.size() < info->notesCapacity - 1
                             ? release.notes.size()
                             : info->notesCapacity - 1;
      memcpy(info->notes, release.notes.data(), len);
      info->notes[len] = '\0';
    }
    return 0;
  } catch (const std::exception& e) {
    copyError(err, errLen, e.what());
    return -5;
  } catch (...) {
    copyError(err, errLen, "unknown error while checking for updates");
    return -5;
  }
}

VNC_API int vnc_compare_versions(const char* a, const char* b)
{
  abiGlobalCall("vnc_compare_versions");
  try {
    return core::UpdateChecker::compareVersions(a != nullptr ? a : "",
                                                b != nullptr ? b : "");
  } catch (...) {
    /* 比较失败不能崩，双方各不相同就当相等。 */
    return 0;
  }
}

VNC_API int vnc_download_and_install(const char* url, const char* checksumUrl,
                                     const char* version,
                                     char* err, size_t errLen)
{
  if (url == nullptr || *url == '\0') {
    copyError(err, errLen, "download url is empty");
    return -1;
  }

  abiGlobalCall("vnc_download_and_install");
  try {
    std::string error;
    /* 原生实现自己会做域名白名单、版本号合法性、checksumUrl 为空的拒绝。 */
    if (!core::UpdateChecker::downloadAndInstall(
            url, checksumUrl != nullptr ? checksumUrl : "",
            version != nullptr ? version : "", &error)) {
      copyError(err, errLen, error.empty()
          ? std::string_view("update failed")
          : std::string_view(error));
      return -2;
    }
    return 0;
  } catch (const std::exception& e) {
    copyError(err, errLen, e.what());
    return -5;
  } catch (...) {
    copyError(err, errLen, "unknown error while installing update");
    return -5;
  }
}

VNC_API int vnc_download_and_install_ex(const char* url,
                                        const char* checksumUrl,
                                        const char* version,
                                        const char* mirrorPrefix,
                                        VncDownloadProgressFn progress,
                                        void* userdata, char* err,
                                        size_t errLen)
{
  if (url == nullptr || *url == '\0') {
    copyError(err, errLen, "download url is empty");
    return -1;
  }

  abiGlobalCall("vnc_download_and_install_ex");
  try {
    std::string error;
    core::UpdateChecker::ProgressFn cb;
    if (progress != nullptr) {
      cb = [progress, userdata](unsigned long long downloaded,
                                unsigned long long total, int phase) {
        /* 回调在下载线程里调用，异常绝不能穿回原生下载循环。 */
        try {
          progress(downloaded, total, phase, userdata);
        } catch (...) {
        }
      };
    }
    if (!core::UpdateChecker::downloadAndInstall(
            url, checksumUrl != nullptr ? checksumUrl : "",
            version != nullptr ? version : "",
            mirrorPrefix != nullptr ? mirrorPrefix : "", cb, &error)) {
      copyError(err, errLen, error.empty()
          ? std::string_view("update failed")
          : std::string_view(error));
      return -2;
    }
    return 0;
  } catch (const std::exception& e) {
    copyError(err, errLen, e.what());
    return -5;
  } catch (...) {
    copyError(err, errLen, "unknown error while installing update");
    return -5;
  }
}

/* 请求取消正在进行的下载/校验。可从任意线程调用（通常 UI 线程）。
   置位后下载循环在下一个数据块处停下，残缺安装包会被删除；
   已通过校验、即将启动安装时取消同样有效（不会拉起安装）。
   安装脚本启动后再取消无效。 */
VNC_API void vnc_cancel_update()
{
  /* 当前实现只是 atomic::store（noexcept），但文件头约定所有 C ABI
     入口都做异常边界——将来实现变化也不能让异常穿出边界（std::terminate）。 */
  abiGlobalCall("vnc_cancel_update");
  try { core::UpdateChecker::requestCancel(); } catch (...) {}
}

/* 清除取消标志。开始一次新的下载前由 UI 调用——
   必须在起下载线程之前，否则会吞掉这期间的取消请求。 */
VNC_API void vnc_reset_update_cancel()
{
  abiGlobalCall("vnc_reset_update_cancel");
  try { core::UpdateChecker::resetCancel(); } catch (...) {}
}

//////////////////////////// 全局日志 ////////////////////////////

VNC_API void vnc_set_log_callback(VncLogFn cb, void* ud)
{
  abiGlobalCall("vnc_set_log_callback");
  try {
    /* 顺序不能反：先写 ud，再用 release 写 cb。
       读取侧先 acquire 读 cb、非空才读 ud，这样「看到新 cb」必然
       「看到配套的 ud」。反过来写的话，正在写日志的线程可能拿到
       新 cb 配旧 ud——回调进一个已经失效的上下文。 */
    g_logUd.store(ud, std::memory_order_relaxed);
    g_logCb.store(cb, std::memory_order_release);

    if (cb == nullptr)
      return;

    /* 首次挂回调时把转发 Logger 注册进全局链，并把所有
       LogWriter 的日志目标指向它。level 由 vnc_set_log_level 控制，
       默认 DEBUG(100)：全项目日志级别统一 debug（2026-12-17 定），
       协议细节全程可查；日志按天切有清理（RunLog RetainDays=14），不会写满盘。 */
    auto& logger = forwardingLogger();
    logger.registerLogger();
    core::LogWriter::setLogParams("*:core:100");
  } catch (...) {
    /* 日志初始化失败不能影响主流程。 */
  }
}

VNC_API void vnc_set_log_level(int level)
{
  abiGlobalCall("vnc_set_log_level");
  try {
    /* setLogParams("*:core:<level>") 会遍历所有 LogWriter 统一设
       logger 目标和级别——m_next 是 private，只能走这个公开入口。 */
    char params[64];
    std::snprintf(params, sizeof(params), "*:core:%d", level);
    core::LogWriter::setLogParams(params);
  } catch (...) {
  }
}

}  // extern "C"
