/*
 * TuPigVNC · 原生核心会话（阶段 1）
 *
 * 把原 FLTK 客户端 CConn 的连接逻辑从 GUI 里剥出来，做成一个不依赖
 * FLTK 的纯 C++ 会话对象。它继承 rfb::CConnection，所有协议回调都转发
 * 给 C ABI 的回调表（VncCallbacks），供 C# WPF 前端 P/Invoke 使用。
 *
 * 线程模型：
 *   - connectTo() 在调用方线程同步建 TCP、挂流、初始化协议状态；
 *   - startLoop() 起一个内部线程跑 select() + processMsg()；
 *   - 所有网络回调（on_server_init / on_frame_update / ...）都在该
 *     内部线程上触发；
 *   - 输入/操作类方法（sendKey、sendPointer 等）由任意线程调用，内部
 *     只做「入队」，真正写 socket 由事件循环线程完成，避免多线程同时
 *     操作 rdr 缓冲区。
 */

#ifndef TUPIGVNC_VNCSESSION_H_
#define TUPIGVNC_VNCSESSION_H_

#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <exception>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include <core/Rect.h>

#include <rfb/CConnection.h>
#include <rfb/PixelFormat.h>
#include <rfb/ScreenSet.h>
#include <rfb/fenceTypes.h>

#include "VncAbi.h"
#include "FrameRequestSamples.h"

namespace network {
  class Socket;
}

namespace rfb {
  class ManagedPixelBuffer;
}

/* 音频播放后端（src/vncviewer/AudioOutput.h）。只前置声明，
   头文件依赖留在 .cxx 里。 */
class AudioOutput;

struct VncSession : public rfb::CConnection {
public:
  explicit VncSession(const VncCallbacks* cb);
  ~VncSession() override;

  /* ===== 对外操作（C ABI 适配层调用） ===== */

  /* 建 TCP 连接并初始化协议状态。阻塞；失败时把原因写进 error。 */
  bool connectTo(const char* host, int port, std::string* error);

  /* 监听模式：绑定端口，阻塞等待服务器反向连入，拿到连接后初始化协议。
     acceptTimeoutMs 为 0 表示一直等。失败时把原因写进 error。
     对照原版 vncviewer.cxx 的 listenMode 分支。 */
  bool listenAndAccept(int port, int acceptTimeoutMs, std::string* error);

  /* 启动内部事件循环线程（重复调用无副作用）。 */
  void startLoop();

  /* 当前线程是否就是事件循环线程。销毁这类对象必须走延迟路径。 */
  bool isOnEventLoopThread() const;

  /* 标记「退出事件循环后由循环自己 delete 自己」。
     只能在事件循环线程上调用。 */
  void markForDeferredDelete();

  /* 谁先把 destroyClaimed_ 翻成 true，谁负责最终 delete。
     返回 true 表示本线程拿到了所有权。 */
  bool claimDestroy()
  {
    return !destroyClaimed_.exchange(true, std::memory_order_acq_rel);
  }

  /* 延迟销毁的执行体：由一次性 reaper 线程运行——先 join 事件循环
     线程，再 delete this。绝不能在事件循环线程自己身上跑（会 join 自己）。 */
  void finishDeferredDelete();

  /* 请求停止事件循环并等待线程退出。 */
  void requestStop();

  /* 缝迁移第 3 步：事件循环的单轮执行体。
     把 runLoop 循环体抽成一个原子步骤，由托管侧（VncLoopDriver）
     逐轮驱动——循环的「所有权」在 C#，C++ 只提供原语。
     返回 false = 本轮发现终止条件（stop_ / 协议错误 / 队列分派失败），
     驱动方必须停止调用并走停止收尾（loopComplete）。
     timeoutMs 是 socket 等待上限（0 = 不等待），取值范围 [0, 1000]。
     不变量：pumpOnce 与 runLoop 循环体执行完全相同的四件事、
     相同的顺序（drain → flush → apple 超时 → socket 等待 → 网络处理），
     行为不得漂移——这是与基线对照的判据。 */
  bool pumpOnce(int timeoutMs);

  /* 驱动协议：起循环前调用（复位 stop_、标记 loopStarted_），
     返回 false 表示当前不能起（socket 未建 / 已在跑）。
     循环退出后调用 loopComplete 复位标志——它就是原 runLoop 尾部的
     收尾段（resetFrameSamples + loopStarted_/loopThreadId_ 复位 +
     deferred delete 处理），抽出复用，两条退出路径不漂移。 */
  bool loopPrepare();
  void loopComplete();
  /* #84 补全：所有取消写 true 的入口统一走这里——持专用叶子锁 stopMutex_
     （持它时绝不再去抢 loopMutex_/connectMutex_，无锁序环）写 stop_=true
     并递增取消代次 stopEpoch_，供 loopComplete 区分「本轮已兑现的取消」
     与「收尾期间新到的取消」。 */
  void signalStop() {
    std::lock_guard<std::mutex> lock(stopMutex_);
    stop_.store(true, std::memory_order_relaxed);
    stopEpoch_.fetch_add(1, std::memory_order_relaxed);
  }
  int copyFrame(uint8_t* data, size_t capacity, int stride,
                int* width, int* height);

  /* 只拷贝脏矩形 (rectX, rectY, rectW, rectH) 到目标缓冲。
     destStride 是目标行跨度（字节），(destX, destY) 是矩形在目标里的左上角。
     用于 4K 脏矩形合成：整帧 33MB 太贵，只搬变化的部分。
     尺寸非法或缓冲不够返回 -1；矩形完全在帧外返回 1（无数据）。 */
  int copyFrameRect(uint8_t* data, size_t capacity, int destStride,
                    int destX, int destY,
                    int rectX, int rectY, int rectW, int rectH);

  /* 设置 C# 侧的像素缓冲（非托管内存，DLL 不释放）。 */
  void setFramebuffer(uint8_t* data, int width, int height, int stride);

  /* 输入 / 剪贴板 / 编码 —— 内部入队，由事件循环线程真正发送。 */
  void sendKey(int systemKeyCode, uint32_t keyCode, uint32_t keySym);
  void sendKeyRelease(int systemKeyCode);
  void sendPointer(int x, int y, uint16_t buttonmask);
  void refresh();
  void requestClipboard();
  void announceClipboard(int available);
  void sendClipboard(const char* text);

  /* 发送 PNG 图片到 Apple 对端（实验性）。
     返回 true = 已接受入队（不阻塞，也不代表已写到网络）；
     返回 false = 签名非法 / 超过 64 MiB / 队列已关闭。
     连接状态在事件循环里复查，状态不对时丢弃该帧。 */
  bool sendAppleImage(const uint8_t* png, uint32_t len);

  /* 远端图片回调（实验性）：收到合法 PNG 时在事件循环线程触发。
     数据只在回调期间有效，实现必须立即拷贝。 */
  void setAppleImageHandler(std::function<void(const uint8_t*, size_t)> fn);

  /// 发送 RTF 富文本给 Apple 对端（#48 双向）。
  /// 返回 true = 已入队发出；false = 非 Apple 对端/通道未激活/RTF 头非法。
  bool sendAppleRtf(const uint8_t* rtf, uint32_t len);

  /// 设置远端 RTF 回调（#48）：Apple 对端发来 public.rtf 时触发。
  void setAppleRtfHandler(std::function<void(const uint8_t*, size_t)> fn);

  /// 设置远端 HTML 回调（#48）：Apple 对端发来 public.html 时触发。
  /// 回调收到的是**已转成 Windows CF_HTML 格式**的字节。
  void setAppleHtmlHandler(std::function<void(const uint8_t*, size_t)> fn);
  void setEncoding(int encoding);
  void setCompressLevel(int level);
  void setQualityLevel(int level);
  /* 是否共享会话。必须在 connect 之前调用：标志随 ClientInit 一起发出。 */
  void setSharedFlag(bool shared);
  /* 安全类型（逗号分隔的 TigerVNC 名字，如 "None,VncAuth"）。
     返回 0 成功；-1 表示有名字不认识，整份拒绝、不静默丢弃。
     必须在 connect 之前调用。 */
  int setSecurityTypes(const char* types);
  /* 本核心实际编译进去的安全类型（逗号分隔），供界面把不支持的项置灰。 */
  static std::string availableSecurityTypes();
  /* X.509 的 CA 证书 / 吊销列表路径。未编译 GnuTLS 时静默忽略。 */
  void setX509CA(const char* path);
  void setX509CRL(const char* path);
  /* 是否协商并播放服务器音频。必须在 connect 之前调用：
     能力位随 SetEncodings 一起发出，晚于初始化就收不到音频。 */
  void setAudioEnabled(bool enabled);
  /* 音频后端是否可用（没有声卡时为 false）。 */
  bool isAudioAvailable() const;

  /* 把一条错误报告给托管侧（走 on_error 回调）。
     C ABI 适配层在启动事件循环失败等场景需要主动上报，不能静默。 */
  void reportFatalError(const std::string& msg) { reportError(msg, 1); }

  /* 网络统计快照（供会话窗口的迷你柱状图用）。
     对照原版 CConn::getUpdateCount / getPixelCount / getPosition。 */
    /* ABI 行车记录仪（缝迁移第 1 步）：每个会话一份，
     记录 ABI 调用与回调触发的次数。只增不减，诊断时整体导出。
     不变量：只在创建/销毁线程与事件循环线程上读写，
     全部用 relaxed 原子——计数允许短暂滞后，不允许 data race。 */
  struct AbiCounters
  {
    static constexpr unsigned kMaxNames = 64;
    AbiCounters()
    {
      for (unsigned i = 0; i < kMaxNames; i++)
        calls[i].store(0, std::memory_order_relaxed);
    }
    /* ABI 函数调用计数（下标经 abiSlot() 登记）。 */
    std::atomic<unsigned> calls[kMaxNames];
    std::atomic<unsigned> callbackFired{0};   /* 回调触发总数 */
    std::atomic<unsigned> callbackThrew{0};   /* 回调抛异常次数 */
    std::atomic<unsigned> enqueueTotal{0};    /* 入队总数 */
    std::atomic<unsigned> queuePeak{0};       /* 队列深度峰值 */
  };

struct Stats
  {
    unsigned updates;   /* 累计帧更新次数 */
    unsigned pixels;    /* 累计解码像素数 */
    unsigned bytes;     /* 累计从服务器收到的字节数 */
    unsigned long long bitsPerSecond;  /* 带宽估算（滑动平均） */
    /* 新增字段一律追加在末尾：C ABI 按位置读，插在中间会让
       旧版客户端读到错位的数据。 */
    unsigned rttMs;          /* 往返延迟（毫秒），0 表示还没测到 */
    unsigned lastFrameGapMs; /* 上一帧到这一帧的间隔（毫秒） */
    unsigned droppedFrames;  /* 应用层跳过的帧数（脏矩形过大时的整帧重画不算丢） */
    unsigned rttUnsupported; /* 1 = 服务器不回 fence，测不出延迟 */
    unsigned rttMeasured;    /* 1 = 至少成功测到过一次 RTT（0ms 也算测到） */
    /* 活 2（2026-12-14）：剪贴板接收诊断计数（来自 CConnection 的
       atomic 计数器，事件循环线程写、这里跨线程读——atomic 快照）。
       「未收到」判据=四个全 0（大脑审核②：只看 ServerCutText 会把
       扩展消息漏掉）。 */
    unsigned clipServerCutText; /* 传统 ServerCutText 条数 */
    unsigned clipNotify;        /* 扩展 clipboardNotify 条数 */
    unsigned clipProvide;       /* 扩展 clipboardProvide 条数 */
    unsigned clipCaps;          /* 服务器通告扩展能力的次数（0/1） */

    /* 活 6：Apple 私有剪贴板通道状态（追加在末尾，ABI 按位置读）。
       0=未启用（非 Apple 对端或未启动）、1=Active、2=Degraded。
       托管层据此区分「Apple 私有通道」与「标准扩展通道」——两者
       能力证据不同：Apple 通道下 clipCaps 恒为 0，**不能**据此
       判定「服务器不支持」（活 10 审核发现的文案缺陷）。 */
    unsigned appleChannelState;
    /* Apple 通道被守卫拦下的扩展剪贴板发送次数（诊断用）。 */
    unsigned appleGuardBlocked;

    /* #47：文件粘贴能力（追加在末尾，ABI 按位置读）。
       0=Unknown（还没探测到 / 对端不是 Apple）、1=Supported（对端在
       promises 里声明了文件类 flavour）、2=NotSupported（对端是 Apple
       但没声明文件类 flavour）。

       语义：这是**只读探测**的结论（对端声明了什么），不是「我们能不能
       传文件」的承诺——真正能不能传还取决于接收侧的实现。
       托管层用它区分「对端不支持文件」与「还没探测到」，避免对未知情况
       说「不支持」这种没依据的话。 */
    unsigned filePasteCapability;

    /* 活 12：帧请求写出到下一帧开始的时间差估算（追加在末尾，ABI 按位置读）。
       与 rttMs 口径不同：起点不含写出前的客户端排队，且 RFB 无请求 ID，
       不保证该时间差对应本次请求（服务端可能合并响应或主动推帧）。
       continuous 为 1 时前两项恒为 0——连续更新模式下不采样。 */
    unsigned frameRequestMedianMs;
    unsigned frameRequestSampleCount;
    unsigned frameRequestUnavailableContinuous;

    /* #79：因事件队列满而被丢弃的操作数（追加在末尾，ABI 按位置读）。
       队列上限 1000；满了直接丢弃且**不报错**——发送方以为发出去了，
       其实被扔在门口。没有这个计数就无法区分「客户端丢了」与
       「对端响应幅度小」。 */
    unsigned droppedQueuedEvents;

    /* 活 12 分段打点（累计微秒，追加在末尾）。只用于定位，UI 暂不显示。

       ⚠️ **口径经过源码逐行核查，比直觉更弱，别当成互斥分段**：
       - diagFrameUs（区间 A）：CMsgReader 在消息头后调 framebufferUpdateStart、
         最后矩形后调 End，所以这是**墙钟总时间**，含「读网络 + 等待 + 提交
         解码 + 等待异步解码 + 拷贝」。**消息头之后像素仍会分批到达**，
         不能说「网络在收到帧之前就结束了」。
       - diagDecodeUs（区间 B）：只含 `decoder.decodeRect` 这个**调用**的耗时。
         实际解码由 DecodeManager 工作线程异步执行，CConnection.cxx:745 的
         `decoder.flush()` 等待它完成的部分**不计入**这里。
         → 它是「提交+解析调用」耗时，**不是纯解码 CPU 时间**。
       - diagCopyUs（区间 C）：copyToExternal 全程（锁外计时）。

       **正确用法**：三个值分别报告每帧平均（A / B / C 各一个数）。
       **错误用法**：A - B - C 当「其它」——B 和 C 是 A 内的主线程子区间，
       但 A 里还含异步解码等待，拆出来的「其它」既不是 CPU 时间也不可命名；
       服务端生成与 A 可重叠，更不能相加做占比。
       要判断 CPU 瓶颈需要另做 profiling（采样器），这三个计数器只能回答
       「客户端从收到帧消息头到帧尾花了多久」和「提交/拷贝各占多少主线程时间」。 */
    unsigned long long diagDecodeUs;
    unsigned long long diagCopyUs;
    unsigned long long diagFrameUs;
    /* 与上面三个值对应的**已完成帧数**：三者都是累计到这一帧为止的值。
       读侧必须用它做分母，不能用 statUpdates（两者递增时机不同）。 */
    unsigned long long diagCompletedFrames;
  };
  Stats copyStats() const;
  /* 行车记录仪快照：ABI 调用/回调计数导成一行日志文本
     （缝迁移第 1 步的基线判据）。 */
  /* ABI 打点入口（缝迁移第 1 步）：VncAbi.cxx 的 abiGuard 调用它们，
     必须是 public。数据成员 abi_/abiMutex_/abiNames_ 留在 private 区。 */
  unsigned abiSlot(const char* name);
  void abiCall(const char* name);
  void abiCallbackFired(bool threw);

  std::string abiSnapshot() const;

  /* 测试钩子：直接写入 RTT 统计。只给回归测试用，
     验证「0ms 也是已测到」——真实网络无法稳定复现 0ms 往返。 */
  void testSetRttStats(unsigned rttMs, bool measured)
  {
    rttMs_.store(rttMs, std::memory_order_relaxed);
    rttMeasured_.store(measured, std::memory_order_relaxed);
  }

  /* 发一个 fence 测往返延迟。异步——结果写进 stats.rttMs，
     调用方下次 copyStats() 就能看到。 */
  void measureRtt();

  /* 测试钩子：RTT 测量实际发给服务器的 fence flags。
     回归用——曾把 fenceFlagRequest 误写成 1u（BlockBefore 位），
     CConnection::fence 的 (flags & fenceFlagRequest) 判断为假，
     消息压根没发出去，2 秒后误判「不支持」。断言这个值等于
     fenceFlagRequest 就能在编译期外锁死它。 */
  static uint32_t testRttFenceFlags() { return rfb::fenceFlagRequest; }

  /* 测试钩子：伪造「服务器是否通告 SetDesktopSize 能力」。
     真实服务器（比如 macOS 屏幕共享）不会通告，本地又没法稳定
     模拟它的握手，只能直接改这个协商标志来验证行为。
     注意：这里必须写 server 成员本身——生产代码的 try-catch 会在
     writeSetDesktopSize 里读它；只改一个镜像标志测不到真实路径。 */
  void testSetSupportsSetDesktopSize(bool supported)
  {
    server.supportsSetDesktopSize = supported;
  }

  /* 测试钩子：当前输入队列里排着多少待处理操作。
     用来断言「无论服务器是否支持，resize 请求都必须入队」——
     提前 return 会把「支持」的服务器也一起禁掉，退化成
     「拖窗口不重连但也永远不自适应」。 */
  size_t testQueuedEventCount()
  {
    std::lock_guard<std::mutex> lock(queueMutex_);
    return queue_.size();
  }

  /* 测试钩子：清空输入队列（丢弃待处理操作，不执行）。 */
  void testClearQueue()
  {
    std::lock_guard<std::mutex> lock(queueMutex_);
    queue_.clear();
  }

  /* 是否按实测带宽自动调整 JPEG 质量（原版 autoSelect 的行为）。
     必须在 connect 之前调用。 */
  void setAutoSelectQuality(bool enabled);
  void requestScreenLayout(int width, int height,
                           const int* screens, int count);

  /* ---- 富格式剪贴板 ---- */

  /* 取某个格式的数据副本（线程安全）。没有数据返回空。
     formatFlag 是位标志 VNC_CLIPBOARD_*（1<<0..4，和 rfb 一致），
     内部再换算成下标访问数组。 */
  std::vector<uint8_t> getRemoteClipboard(int formatFlag) const;
  uint32_t getRemoteClipboardMask() const;

  /* 用扩展剪贴板的 Provide 动作发送指定格式数据。
     formatFlag 是单个格式位（1<<0..4）。写操作投到事件循环线程执行，
     避免和键鼠/帧请求交错破坏协议流。返回 false 表示服务器不支持
     （应回退纯文本）或参数非法。 */
  bool sendExtendedClipboard(int formatFlag, const uint8_t* data, size_t len);

private:
  /* ===== 事件循环 ===== */

  void runLoop();
  bool processNetwork();
  bool drainInput();
  bool flushOutput() noexcept;

  /* 返回 false 表示队列已满、事件被丢弃。调用方若在此之前置了
     「等待中」之类的状态位，必须在 false 时回滚，否则该状态会一直
     悬着（RTT 的 rttPending_ 就是这么泄漏的，导致统计卡 2 秒）。 */
  bool enqueue(std::function<void()> fn);
  void reportError(const std::string& msg, int fatal);

  /* 调用托管回调并吞掉所有异常。托管侧随时可能抛（Dispatcher 取消、
     OutOfMemory 等），异常穿透 C++ 栈会破坏协议状态甚至 terminate 进程。
     返回 false 表示回调抛了异常，调用方按「拒绝 / 中止」处理。 */
  template <typename Fn>
  bool safeCallback(const char* name, Fn&& fn);

  /* 每帧结束时更新带宽估算，必要时按滞回带调整 JPEG 质量。 */
  void updateBandwidthEstimate();

  /* ===== CConnection / CMsgHandler 回调 ===== */

  void getUserPasswd(std::string* user, std::string* password) override;
  bool verifyCertificate(unsigned int status,
                         const uint8_t* certificate,
                         size_t length) override;
  bool verifyHostKey(const uint8_t* key, size_t length,
                     const char* fingerprint) override;

  void initDone() override;

  void setExtendedDesktopSize(unsigned reason, unsigned result,
                              int w, int h,
                              const rfb::ScreenSet& layout) override;
  void setCursor(int width, int height, const core::Point& hotspot,
                 const uint8_t* data) override;
  void setCursorPos(const core::Point& pos) override;
  void setName(const char* name) override;
  void bell() override;

  void fence(uint32_t flags, unsigned len, const uint8_t data[]) override;
  void endOfContinuousUpdates() override;

  void serverInit(int width, int height, const rfb::PixelFormat& pf,
                  const char* name) override;
  bool readAndDecodeRect(const core::Rect& r, int encoding,
                         const rfb::PixelFormat& pf,
                         rfb::ModifiablePixelBuffer* pb) override;

  void onFrameRequestSent() override;
  void onContinuousUpdatesEnabled() override;
  void framebufferUpdateStart() override;
  void framebufferUpdateEnd() override;
  bool dataRect(const core::Rect& r, int encoding) override;

  void setColourMapEntries(int firstColour, int nColours,
                           uint16_t* rgbs) override;
  void serverCutText(const char* str) override;

  void setLEDState(unsigned int state) override;

  void clipboardCaps(uint32_t flags, const uint32_t* lengths) override;
  void clipboardRequest(uint32_t flags) override;
  void clipboardPeek() override;
  void clipboardNotify(uint32_t flags) override;
  void clipboardProvide(uint32_t flags, const size_t* lengths,
                        const uint8_t* const* data) override;

  /* 扩展剪贴板的三个业务钩子。基类里是空实现，这里转给托管侧。
     没有它们，新版 TigerVNC / Xvnc 走扩展协议时剪贴板完全不通——
     旧版 ServerCutText 只是兼容路径。 */
  void handleClipboardRequest() override;
  void handleClipboardAnnounce(bool available) override;
  void handleClipboardData(const char* data) override;

  /* ---- 富格式剪贴板 ---- */

  /* 远端最近一次 offer 的各格式数据。按 VNC_CLIPBOARD_* 位索引。
     只在事件循环线程写，C ABI 读。 */
  struct ClipboardFormat
  {
    std::vector<uint8_t> data[5];   /* UTF8/RTF/HTML/DIB/Files */
    uint32_t mask = 0;             /* 哪些格式有数据 */
    mutable std::mutex lock;       /* 保护上面两个字段 */
  };
  ClipboardFormat remoteClipboard_;

  /* 服务器剪贴板能力位的原子快照。
     ServerParams::clipFlags 是普通 uint32_t，由事件循环线程在
     clipboardCaps 消息里写；而 sendExtendedClipboard 会被 UI 线程
     （剪贴板 WndProc）调用去预检「服务器支不支持 provide」。
     直接读 server.clipboardFlags() 是一读一写的数据竞争。事件循环
     线程处理 caps 时同步存进这个原子，UI 线程只读它。 */
  std::atomic<uint32_t> serverClipboardFlags_{0};

  /* 协议层的音频消息（CMsgHandler 纯虚）。转发到 handleAudio*，
     由子类决定是否真的播放。 */
  void audioBegin() override;
  void audioEnd() override;
  void audioData(const uint8_t* data, size_t length) override;

  /* 真正播放音频。只有开启音频且后端可用时才会被调用。
     对照原版 CConn::handleAudioBegin/End/Data。 */
  void handleAudioBegin() override;
  void handleAudioEnd() override;
  void handleAudioData(const uint8_t* data, size_t length) override;

  void resizeFramebuffer() override;

  /* 把内部解码结果逐行拷进 C# 提供的缓冲。 */
  void copyToExternal();

private:
  VncCallbacks cb_{};                 /* 回调表副本 */
  network::Socket* sock_ = nullptr;   /* 拥有：析构时释放 */

  /* 音频播放后端。只在 setAudioEnabled(true) 且后端可用时创建；
     回调运行在系统音频线程上，play 本身是线程安全的。

     红线：setAudioEnabled() / ~VncSession 之外的任何地方都不得写
     audio_。可用性必须在 startLoop() 之前定好——线程创建构成同步
     边界，之后再赋值就是和事件循环线程的数据竞态。 */
  AudioOutput* audio_ = nullptr;
  /* 托管侧（UI 线程）写、事件循环线程读：必须原子，否则是数据竞态。 */
  std::atomic<bool> audioEnabled_{false};

  /* 网络统计。只在事件循环线程上写，任意线程可读。 */
  std::atomic<unsigned> statUpdates_{0};
  /* #79：因事件队列满而被丢弃的操作数（诊断用，只增不减）。 */
  std::atomic<unsigned> droppedQueuedEvents_{0};
  /* 行车记录仪（缝迁移第 1 步）。abiMutex_ 只保护名字登记表
     （首次调用时登记，之后全是原子读）；计数本身无锁。 */
  AbiCounters abi_;
  mutable std::mutex abiMutex_;   /* const 快照方法也要锁登记表 */
  std::vector<std::string> abiNames_;
  std::atomic<unsigned> statPixels_{0};
  /* 累计收到字节数。必须在事件循环线程里累加：
     跨线程读 FdInStream::pos() 是数据竞态，而且 unsigned 会在大流量下回绕。 */
  std::atomic<unsigned long long> statBytes_{0};

  /* 带宽估算（指数滑动平均，单位 bit/s）。逐条对照原版
     CConn::framebufferUpdateEnd 里的 bpsEstimate 算法。 */
  std::atomic<unsigned long long> bpsEstimate_{20000000ULL};
  unsigned long long updateStartPos_ = 0;
  std::chrono::steady_clock::time_point updateStartTime_;
  std::atomic<bool> autoSelectQuality_{false};

  /* ---- 性能浮层用的扩展统计 ---- */

  /* 往返延迟（毫秒）。用 Fence 测：发一条带时间戳的 fence，
     服务器原样返回，收到时算差值。
     只在事件循环线程写，任意线程读。
     注意：0 是合法的 RTT（本地/局域网连接 < 1ms 取整就是 0）。
     判断「测没测到」不能看这个值，要看 rttMeasured_。 */
  std::atomic<unsigned> rttMs_{0};

  /* 是否至少成功测到过一次 RTT。
     本地连接 RTT 取整为 0ms，若用 rttMs_ > 0 判断「测到没」，
     UI 会永远显示「测量中…」——这是真实踩过的坑。 */
  std::atomic<bool> rttMeasured_{false};

  /* 上一帧到这一帧的间隔（毫秒）。 */
  std::atomic<unsigned> frameGapMs_{0};

  /* 应用层丢帧数：解码失败或尺寸不自洽跳过的帧。
     注意这不是网络丢包——VNC 走 TCP，丢包由协议栈重传，
     应用层看不到。 */
  std::atomic<unsigned> droppedFrames_{0};

  /* RTT 测量：发 fence 时记时间戳，收到回应时算差值。
     用 pendingRtt_ 标志保证同一时间只有一条测量在路上，
     避免高频调用时互相覆盖。
     时间戳用毫秒计数存（原子），不存 time_point：measureRtt 在 UI
     线程写、fence 回调在事件循环线程读，跨线程访问必须原子。 */
  std::atomic<bool> rttPending_{false};
  std::atomic<long long> rttSentMs_{0};

  /* 服务器是否支持 Fence 扩展。很多 VNC 服务器（macOS 自带、部分
     RealVNC 老版本）根本不回 fence，rttMs_ 会永远是 0。发出去超过
     2 秒没回应就置 true，UI 据此显示「不支持」而不是无限「测量中」。 */
  std::atomic<bool> rttUnsupported_{false};
  /* 帧间隔的上一帧时间。 */
  std::chrono::steady_clock::time_point lastFrameTime_;

  // 只短暂持锁读写固定数组；排序在复制快照后锁外完成。
  mutable std::mutex frameSamplesMutex_;

  /* 活 12 计时快照：**每帧末在锁内一次性发布**（A/B/C 累计 + 对应的已完成帧数）。
     为什么要锁：读侧如果分别读三个 atomic，会读到「A 已加、B 还没加」的
     半帧状态；单变量 atomic 保证不了三个值属于同一帧（审查指出）。
     热路径代价：每帧一次 lock/unlock，无分配，量级可忽略（B4 会实测）。
     语义：completedFrames 与它前面的 A/B/C 严格对应同一批已完成帧。 */
  struct FrameTimingSnapshot {
    unsigned long long decodeUs = 0;
    unsigned long long copyUs = 0;
    unsigned long long frameUs = 0;
    unsigned long long completedFrames = 0;
  };
  mutable std::mutex frameTimingMutex_;
  FrameTimingSnapshot frameTimingSnapshot_;
  FrameRequestSamples frameSamples_;
  bool frameSamplesContinuous_ = false;
  void resetFrameSamples();

  /* loopThread_ 会被两个线程碰：调用方（vnc_start_loop）赋值创建、
     vnc_stop / vnc_destroy 里 joinable()/join()。std::thread 对象本身
     不是线程安全的，必须用锁串行化，否则是标准未定义行为。
     loopStarted_ 跟随同一把锁读写，保证「先看标志再动线程」是原子的。 */
  std::mutex loopMutex_;
  std::thread loopThread_;
  std::atomic<bool> stop_{false};
  /* #84 补全：取消写锁与取消代次（单调递增、永不回退）。
     只由 signalStop() 和 loopComplete() 的清残留临界区使用。 */
  std::mutex stopMutex_;
  std::atomic<unsigned long long> stopEpoch_{0};
  std::atomic<bool> loopStarted_{false};

  /* 销毁仲裁：deferredDelete 路径会起一个 reaper 线程 join 本线程后
     delete；此时若另一个线程也在 vnc_destroy，两边都 delete 就是双重
     释放。谁先把 destroyClaimed_ 从 false 翻成 true，谁负责 delete。 */
  std::atomic<bool> destroyClaimed_{false};

  /* 建连期间（connectTo / listenAndAccept）全程持有。
     没有这把锁时，另一个线程的 vnc_destroy 会直接 delete 掉建连线程
     正在用的 sock_ 和 &stop_（UAF）。析构函数在 requestStop() 置位
     stop_ 之后抢这把锁，等建连线程以错误返回、清理完 sock_ 再往下走。 */
  std::mutex connectMutex_;
  /* 事件循环线程自己的 id。isOnEventLoopThread() 从别的线程调用，
     不能直接读 loopThread_（std::thread 对象非线程安全，且 runLoop
     退出时会对它 detach()，并发读是 UB）。runLoop 进入时写入、退出时
     清空（default id），isOnEventLoopThread 只读这个原子。
     std::atomic<std::thread::id> 是 C++20 的合法特化。 */
  std::atomic<std::thread::id> loopThreadId_{};
  /* 事件循环线程请求「退出后自己 delete 自己」。
     用于「在回调线程里销毁会话」这条危险路径。 */
  std::atomic<bool> deferredDelete_{false};

  /* 内部解码用帧缓冲；所有权交给 rfb::CConnection::setFramebuffer，
   * 这里只保留裸指针用于拷贝。 */
  rfb::ManagedPixelBuffer* internalFb_ = nullptr;

  /* 发布给 UI 的快照。三者必须一起改、一起读，全部由 fbMutex_ 保护；
     声明成 private 是为了让「忘了加锁」在编译期就暴露出来。 */
  std::vector<uint8_t> snapshot_;
  int snapshotWidth_ = 0;
  int snapshotHeight_ = 0;

public:
  /* 诊断：快照缓冲的**实际占用字节数**（capacity，不是 size）。
     活 13 用：验证「分辨率缩小时多余容量会归还」这条不变量。
     必须读 capacity —— size 永远等于当前尺寸的字节数，看不出是否
     还挂着大缓冲。 */
  /* 非 const：要拿 fbMutex_ 锁，const 方法里 mutex 是 const 的锁不了。 */
  size_t snapshotCapacityBytes() {
    std::lock_guard<std::mutex> lock(fbMutex_);
    return snapshot_.capacity();
  }

  /* #82 补全：累计接收字节数的 64 位原值直读口。
     不变量（可判定）：返回值等于 statBytes_ 原值（只增不减），
     累计超过 4GB 后不钳位、不回绕；UI 速率差分与累计流量显示
     必须用它，不能用被钳到 32 位的 Stats.bytes。 */
  unsigned long long totalBytes64() const {
    return statBytes_.load(std::memory_order_relaxed);
  }

private:

  /* 本帧累积的脏矩形（事件循环线程独占，不需要锁）。
     7680×1440 整帧 44MB，每帧全量 memcpy 单核能吃掉一半 CPU。
     只为真正变化的矩形更新快照，静止区域一个字节都不碰。
     framebufferUpdateStart 清空，readAndDecodeRect 累积，
     copyToExternal 消费。 */
  std::vector<core::Rect> dirtyRects_;

  /* C# 提供的像素缓冲（非托管，不释放）。 */
  uint8_t* fb_ = nullptr;
  int fbWidth_ = 0;
  int fbHeight_ = 0;
  int fbStride_ = 0;                  /* 字节步长 */
  std::mutex fbMutex_;

  /* 输入队列：任意线程入队，事件循环线程消费。 */
  std::mutex queueMutex_;
  std::deque<std::function<void()>> queue_;

  std::string host_;
  int port_ = 0;
};

#endif  /* TUPIGVNC_VNCSESSION_H_ */
