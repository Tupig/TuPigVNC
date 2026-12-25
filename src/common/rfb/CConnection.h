/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011-2019 Pierre Ossman for Cendio AB
 * 
 * This is free software; you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation; either version 2 of the License, or
 * (at your option) any later version.
 * 
 * This software is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 * 
 * You should have received a copy of the GNU General Public License
 * along with this software; if not, write to the Free Software
 * Foundation, Inc., 59 Temple Place - Suite 330, Boston, MA  02111-1307,
 * USA.
 */
//
// CConnection——客户端侧代表「到服务端的连接」的类。派生类按需要
// 覆写相应方法。
//

#ifndef __RFB_CCONNECTION_H__
#define __RFB_CCONNECTION_H__

#include <map>
#include <atomic>
#include <type_traits>
#include <cstdint>
#include <functional>
#include <string>
#include <vector>

#include <core/Configuration.h>

#include <rfb/CMsgHandler.h>
#include <rfb/DecodeManager.h>
#include <rfb/PixelFormat.h>
#include <rfb/SecurityClient.h>
#include <rfb/ApplePasteboard.h>

namespace rdr {
  class InStream;
  class OutStream;
}

namespace rfb {

  class CMsgReader;
  class CMsgWriter;
  class CSecurity;

  class CConnection : public CMsgHandler {
  public:

    CConnection();
    virtual ~CConnection();

    // 控制连接的设置

    static core::BoolParameter noJpeg;

    // 初始化连接用的方法

    // setServerName() 给「我们连上的那个服务端」提供一个（基本）唯一
    // 的名字。比如它可能是 TcpSocket 上 getPeerEndpoint 的结果，也可能
    // 是 DNS 名字加端口。校验主机身份时会用到 serverName（见 RA2）。
    void setServerName(const char* name_);

    // setStreams() 设置这个连接要用的流。必须在调 initialiseProtocol()
    // 和 processMsg() 之前设好。CSecurity 对象可能再调一次 setStreams()，
    // 换成另一套流来跑 RFB 协议（也就是加密/解密流）。流的所有权仍在
    // 调用方手里（即 SConnection 不会删它们）。
    void setStreams(rdr::InStream* is, rdr::OutStream* os);

    // setShared 设置 shared 标志的值，初始化时会发给服务端。
    void setShared(bool s) { shared = s; }

    // setFramebuffer 配置 CConnection 把像素数据全部渲染进去的那个
    // PixelBuffer。注意 CConnection 会接管 PixelBuffer 的所有权，
    // 其他任何人都不许删它。再调一次 setFramebuffer 传 NULL 或别的
    // PixelBuffer，就会把前一个删掉。
    void setFramebuffer(ModifiablePixelBuffer* fb);

    // 流和安全类型都设好之后，应该调一次 initialiseProtocol()。
    // 之后只要 InStream 上有数据可读，就该调 processMsg()。
    void initialiseProtocol();

    // 只要 CConnection 当前的 InStream 上有数据可读，就该调
    // processMsg()。它最多处理一条 RFB 消息就返回。如果数据不够，
    // 它会返回 false，等有更多数据时再调一次。
    bool processMsg();

    // close() 优雅地关掉到服务端的连接。应该在断开底层网络连接
    // 之前调用。
    void close();

    // requestClipboard() 会向服务端发一个请求，要它把剪贴板数据传过来。
    // 数据准备好后会回调 handleClipboardData()。
    void requestClipboard();

    // announceClipboard() 把客户端剪贴板的变化告诉服务端。服务端之后
    // 可能通过 handleClipboardRequest() 来要剪贴板数据。
    void announceClipboard(bool available);

    // sendClipboardData() 把剪贴板数据传给服务端。服务端通过
    // handleClipboardRequest() 来要剪贴板时，就该调它。
    void sendClipboardData(const char* data);

    /// 发送 PNG 图片到 Apple 对端（实验性）：通道 Active 且是 Apple 对端
    /// 才真正发出，返回是否发出。非 Apple 对端返回 false（调用方回退）。
    bool sendAppleImage(const uint8_t* png, uint32_t len);

    /// 发送 RTF 富文本到 Apple 对端（#48 双向）：通道 Active 且是 Apple
    /// 对端才真正发出。RTF 字节必须以 "{\rtf1" 开头，否则拒绝。
    bool sendAppleRtf(const uint8_t* rtf, uint32_t len);

    // sendKeyPress()/sendKeyRelease() 把键盘事件发给服务端
    void sendKeyPress(int systemKeyCode, uint32_t keyCode, uint32_t keySym);
    void sendKeyRelease(int systemKeyCode);

    // releaseAllKeys() 给「当前这个客户端所有按下的键」都发一遍抬起
    // 事件，免得按键卡住。客户端丢了键盘焦点，或者从系统那儿再也
    // 收不到键盘事件时，这个很有用。
    void releaseAllKeys();

    // sendPointerEvent() 把光标位置和按键状态的更新发给服务端
    void sendPointerEvent(const core::Point& pos, uint16_t buttonmask);

    // refreshFramebuffer() 强制把整个帧缓冲刷新一遍
    void refreshFramebuffer();

    // requestScreenLayout() 向服务端发请求，要求改帧缓冲的尺寸
    // 和/或屏幕布局
    void requestScreenLayout(int width, int height,
                             const ScreenSet& layout);

    // setPreferredEncoding()/getPreferredEncoding() 调整哪个编码排在最前，
    // 以此告诉服务端「这个是我首选」
    void setPreferredEncoding(int encoding);
    int getPreferredEncoding();
    // setCompressLevel()/setQualityLevel() 控制发给服务端的编码提示
    void setCompressLevel(int level);
    int getCompressLevel();
    void setQualityLevel(int level);
    int getQualityLevel();
    // setPF() 控制向服务端请求的像素格式。新格式生效后，
    // server.pf() 会自动跟着调整。
    void setPF(const PixelFormat& pf);

    rdr::InStream* getInStream() { return is; }
    rdr::OutStream* getOutStream() { return os; }

    // 供「能校验服务端身份」的 SSecurity 实现使用的访问方法，
    // 用来确定这个服务端（基本）唯一的名字。
    const char* getServerName() const { return serverName.c_str(); }

    bool isSecure() const;

    enum stateEnum {
      RFBSTATE_UNINITIALISED,
      RFBSTATE_PROTOCOL_VERSION,
      RFBSTATE_SECURITY_TYPES,
      RFBSTATE_SECURITY,
      RFBSTATE_SECURITY_RESULT,
      RFBSTATE_SECURITY_REASON,
      RFBSTATE_INITIALISATION,
      RFBSTATE_NORMAL,
      RFBSTATE_CLOSING,
      RFBSTATE_INVALID
    };

    stateEnum state() { return state_; }

    // SSecurity 类用到的方法

    // getUserPasswd() 取用户名和密码。中间可能弹对话框、调
    // getpass() 之类。user 缓冲指针可以是 null，那就不取用户名。
    virtual void getUserPasswd(std::string* user,
                               std::string* password) = 0;

    // verifyCertificate() 在收到服务端证书时调用。接受证书返回 true，
    // 拒绝返回 false。
    virtual bool verifyCertificate(unsigned int status,
                                   const uint8_t* certificate,
                                   size_t length) = 0;

    // verifyHostKey() 在收到服务端主机认证密钥时调用。接受密钥
    // 返回 true，拒绝返回 false。
    virtual bool verifyHostKey(const uint8_t* key, size_t length,
                               const char* fingerprint) = 0;

  protected:

    // 从 CMsgHandler 覆写的方法

    // 注意：任何派生类都必须调这些

    void setDesktopSize(int w, int h) override;
    void setExtendedDesktopSize(unsigned reason, unsigned result,
                                int w, int h,
                                const ScreenSet& layout) override;

    void setCursor(int width, int height, const core::Point& hotspot,
                   const uint8_t* data) override;
    void setCursorPos(const core::Point& pos) override;

    void setName(const char* name) override;

    void fence(uint32_t flags, unsigned len, const uint8_t data[]) override;

    void endOfContinuousUpdates() override;

    void supportsQEMUKeyEvent() override;

    void supportsQEMUAudio() override;

    void supportsExtendedMouseButtons() override;

    void serverInit(int width, int height, const PixelFormat& pf,
                    const char* name) override;

    bool readAndDecodeRect(const core::Rect& r, int encoding,
                           const PixelFormat& pf,
                           ModifiablePixelBuffer* pb) override;

    void framebufferUpdateStart() override;
    void framebufferUpdateEnd() override;
    bool dataRect(const core::Rect& r, int encoding) override;

    void setColourMapEntries(int firstColour, int nColours,
                             uint16_t* rgbs) override;

    void serverCutText(const char* str) override;
    void cacheServerCutText(const char* str);

    /// Apple 私有消息（活 6）。MiscStatus 的 command=2 表示剪贴板变了。
    void appleMiscStatus(uint16_t command) override;
    void applePasteboardFormats(const uint8_t* raw, int rawLen) override;

    /// 文件粘贴能力（#47）：0=Unknown 1=Supported 2=NotSupported。
    /// 见 getFilePasteCapability()。
    ///
    /// protected：VncSession（子类）要读它做统计快照。
    int filePasteCapability_ = 0;

    /// 文件粘贴能力（#47 的能力探测）。
    ///
    /// 返回值：
    ///   0 = Unknown（还没探测到，或对端不是 Apple）
    ///   1 = Supported（对端在 promises 里声明了文件类 flavour）
    ///   2 = NotSupported（对端是 Apple，但没声明文件类 flavour）
    ///
    /// 不变量（可判定）：这是**只读探测**的结果——来自对端 promises
    /// 里声明的 flavour 名，本方法不发送任何消息、不改变连接状态。
    /// 未知时必须返回 Unknown（0），**不得乐观地返回 Supported**——
    /// 上层据此决定文案，乐观会让用户以为能传文件。
    int getFilePasteCapability() const { return filePasteCapability_; }
    void applePasteboard(const uint8_t* raw, int rawLen) override;

    void setLEDState(unsigned int state) override;

    void clipboardCaps(uint32_t flags,
                       const uint32_t* lengths) override;

    /*
     * 打一条剪贴板能力诊断汇总（**只记日志，不改行为**）。
     * `when` 说明是哪个时机打的（首次更新后 / 断开时）。
     *
     * 格式化逻辑在 rfb/ClipboardDiag.h（header-only 纯函数）——
     * 那边可测，且不用把 nettle/gmp 拖进测试。
     */
    void diagLogClipboardCapabilities(const char* when);

  protected:
    void clipboardRequest(uint32_t flags) override;
    void clipboardPeek() override;
    void clipboardNotify(uint32_t flags) override;
    void clipboardProvide(uint32_t flags, const size_t* lengths,
                          const uint8_t* const* data) override;

    void audioBegin() override;
    void audioEnd() override;
    void audioData(const uint8_t* data, size_t length) override;


    // 派生类要覆写的方法

    // 连接完全建立、能发标准消息时调 initDone()。它会在首次
    // FramebufferUpdateRequest 之前调用，给派生类改像素格式和设置的
    // 机会。派生类还必须保证：返回时已经提供了有效的帧缓冲。
    virtual void initDone() = 0;

    // 帧缓冲尺寸或屏幕布局一变就调 resizeFramebuffer()。子类必须
    // 保证这个调用返回时像素缓冲已经更新好了。
    virtual void resizeFramebuffer();

    // 服务端要求客户端把剪贴板数据发过去时调 handleClipboardRequest()。
    // 只有客户端先通过 announceClipboard() 报告过剪贴板变化，才会调它。
    virtual void handleClipboardRequest();

    // handleClipboardAnnounce() 表示服务端那边的剪贴板变了。要拿实际
    // 数据就调 requestClipboard()。
    virtual void handleClipboardAnnounce(bool available);

    // 服务端因为之前调过 requestClipboard() 而把剪贴板数据发过来时，
    // 调 handleClipboardData()。注意：如果服务端收到请求时剪贴板数据
    // 已经没了，这个函数可能永远不会被调。
    virtual void handleClipboardData(const char* data);

    // 服务端开始和停止发音频时，分别调 handleAudioBegin() 和
    // handleAudioEnd()。一次会话里可能有很多段，因为服务端只会在
    // 有东西播放时才发音频。
    virtual void handleAudioBegin();
    virtual void handleAudioEnd();

    // handleAudioData() 会传进来一块采样数据，格式是之前商定好的。
    // 注意这块数据不保证按什么对齐，甚至可能是空的。
    virtual void handleAudioData(const uint8_t* data, size_t length);

  protected:
    CSecurity *csecurity;
    SecurityClient security;

  protected:
    CMsgReader* reader() { return reader_; }
    CMsgWriter* writer() { return writer_; }

    // 观察既有请求和连续更新状态；默认不改变协议行为。
    virtual void onFrameRequestSent() {}
    virtual void onContinuousUpdatesEnabled() {}

    void setState(stateEnum s) { state_ = s; }

    ModifiablePixelBuffer* getFramebuffer() { return framebuffer; }

    // 子类支持的话，应该把这些可选能力设成 true
    bool supportsLocalCursor;
    bool supportsCursorPosition;
    bool supportsDesktopResize;
    bool supportsLEDState;
    bool supportsAudio;

  private:
    bool processVersionMsg();
    bool processSecurityTypesMsg();
    bool processSecurityMsg();
    bool processSecurityResultMsg();
    bool processSecurityReasonMsg();
    bool processInitMsg();
    void throwAuthError();
    void securityCompleted();

    void requestAudio();
    void requestNewUpdate();
    void updateEncodings();

    rdr::InStream* is;
    rdr::OutStream* os;
    CMsgReader* reader_;
    CMsgWriter* writer_;
    bool deleteStreamsWhenDone;
    bool shared;
    stateEnum state_;

    std::string serverName;

    bool pendingPFChange;
    rfb::PixelFormat pendingPF;

    int preferredEncoding;
    int compressLevel;
    int qualityLevel;

    bool formatChange;
    rfb::PixelFormat nextPF;
    bool encodingChange;

    bool firstUpdate;
    bool pendingUpdate;
    bool continuousUpdates;

    bool forceNonincremental;

    ModifiablePixelBuffer* framebuffer;
    DecodeManager decoder;

    std::string serverClipboard;
    bool hasRemoteClipboard;
    bool hasLocalClipboard;
    bool unsolicitedClipboardAttempt;

    /*
     * 剪贴板能力诊断（**只记日志，不改行为**）。
     *
     * 为什么需要：macOS 屏幕共享这类服务器**一个剪贴板消息都不发**，
     * 而现有日志只记「收到了什么」，不记「什么没收到」——排查时只能靠猜
     * （交付表那条「Mac 剪贴板不通、根因未定位」就是这么挂着的）。
     *
     * 这里记几件否定性证据：
     *   · 服务器到底通告没通告扩展剪贴板能力（clipboardCaps）
     *   · 收到过几条传统 ServerCutText / 扩展 clipboardNotify / clipboardProvide
     *   · 第一次画面更新后（此时能力协商早已完成）打一条汇总
     *   · 断开时（close）再打一条最终汇总，兜住「连了很久都没有任何剪贴板消息」
     *
     * ⚠️ 这些只是计数，**不参与任何分支判断**。
     *
     * 不变量 1：这些计数只描述**当前这一次连接**——对任意一次
     *   initialiseProtocol() 之后的会话，所有 diag 计数必须从 0 开始；
     *   重连不清零则第二次会话的诊断汇总混入第一次的计数，日志误导排查。
     * 不变量 2：close() 幂等——对同一个对象无论调多少次 close()，
     *   「连接断开时」汇总**至多打一次**（~CConnection 与
     *   VncSession::~VncSession 都会调 close，重复打是日志噪音）。
     */
  protected:
    /* protected 而非 private：不变量属性测试（tmp/tests/unit/
       cconnection-diag.cxx）需要置位/读回这些计数器；它们本来就是
       「子类流程写入」的计数，不涉密封。 */
    /* 不变量 3（活 2，2026-12-14；措辞 2026-12-15 订正）：诊断计数器只在
       事件循环线程写、UI 线程经 vnc_get_extended_stats 读——跨线程访问。
       必须保持 std::atomic：普通 unsigned 的并发读写是 C++ 数据竞争，
       属未定义行为（UB），不是「x86-64 上恰好不撕裂」就安全——atomic 在
       此保证单对象原子性与无数据竞争（relaxed 序足够：每个计数独立，
       无顺序依赖；它不提供跨字段同步）。
       行为测试（x86-64 变异探底）抓不住 atomic→unsigned 退化，这层约束
       由下方 static_assert 编译期锁定——类型退化直接编译失败。 */
    std::atomic<bool> diagClipboardCapsReceived;
    std::atomic<bool> diagClipboardFirstUpdateSeen;
    std::atomic<uint32_t> diagClipboardCapsFlags;
    std::atomic<unsigned> diagServerCutTextCount;
    std::atomic<unsigned> diagClipboardNotifyCount;
    std::atomic<unsigned> diagClipboardProvideCount;

    /* Apple 通道诊断（活 6）：**扩展剪贴板消息被 Apple 守卫拦下的次数**。
       测试用它做行为级断言（「向 Apple 对端发扩展消息必须被拦」），
       而不是靠读源码文本——源码断言在 CRLF 工作区/重构后容易失效
       （K-37）。 */
    std::atomic<unsigned> diagAppleGuardBlockedCount;

    /* 活 12 分段打点：累计微秒数。**只追加在末尾**（C ABI 按位置读）。
       为什么用 unsigned long long 微秒：毫秒精度在 1080p 单帧上只有几十毫秒，
       分不出「解码 vs 拷贝」各占多少；微秒才能给出可信占比。
       为什么放 CConnection（基类）而不是 VncSession：解码段在 rfb 库，
       拷贝段在 Core 库，派生类可直接读基类的 protected 成员。 */

    /* 本帧增量（只在事件循环线程上读写，不需要原子）：
       解码累加 here，帧末由派生类发布进快照后清零。
       为什么不用原子：它只被事件循环线程碰，加原子是多余开销且避免不了
       「三个值不同帧」的问题——那个问题靠派生类的锁内发布解决。 */
    unsigned long long frameDecodeUs_ = 0;
    unsigned long long frameCopyUs_ = 0;
    // 事件循环写入快照，其他线程只读取原子值，不访问状态机。
    std::atomic<unsigned> diagAppleChannelState{0};

  public:
    void checkAppleChannelTimeout();
  protected:

    /* 编译期类型约束（2026-12-15，atomic 探底批）：上述诊断计数器必须
       保持 std::atomic 包装——谁把它改成普通整型，下面任一断言立即
       编译失败（行为测试在 x86-64 抓不住该退化，见 cconnection-diag.cxx）。
       is_always_lock_free：这些计数器跨线程读写，若某平台 atomic 实现
       需要锁（非无锁），vnc_get_extended_stats 的批量读取可能引入意外
       延迟——本项目的目标平台（x86-64/ARM64 Windows）全部满足无锁，
       编译期锁死不放宽。 */
    static_assert(std::is_same_v<decltype(diagClipboardCapsReceived), std::atomic<bool>> &&
                  std::is_same_v<decltype(diagClipboardFirstUpdateSeen), std::atomic<bool>> &&
                  std::is_same_v<decltype(diagClipboardCapsFlags), std::atomic<uint32_t>> &&
                  std::is_same_v<decltype(diagServerCutTextCount), std::atomic<unsigned>> &&
                  std::is_same_v<decltype(diagClipboardNotifyCount), std::atomic<unsigned>> &&
                  std::is_same_v<decltype(diagClipboardProvideCount), std::atomic<unsigned>> &&
                  std::atomic<unsigned>::is_always_lock_free &&
                  std::atomic<unsigned long long>::is_always_lock_free,
                  "诊断计数器必须保持 std::atomic（跨线程读写，普通类型是数据竞争/UB）；"
                  "若确要改动，先读 CConnection.h 本注释与 tmp/tests/unit/cconnection-diag.cxx 的探底结论");

  private:
    bool audioRequested;

    struct DownKey {
        uint32_t keyCode;
        uint32_t keySym;
    };
    typedef std::map<int, DownKey> DownMap;
    DownMap downKeys;

  public:
    /// Apple 私有剪贴板通道（活 6）。**当前接线未完成**：
    /// 通道恒为 Disabled，所以三处扩展剪贴板守卫（clipboardCaps /
    /// announceClipboard / sendClipboardData）里的
    /// `isExtensionClipboardSuppressed()` 恒为 false → 行为与改动前一致。
    ///
    /// TODO(活6): 通道接线完成（ServerInit 后发 ViewerInfo/AutoPasteboard、
    /// CMsgReader 分发 0x14/0x1f、超时调度）后，Apple 对端的通道会进入
    /// Active，那时守卫条件在 Apple 对端上恒为真，可简化为
    /// `server.isApplePeer()`。**不要以为现在这个条件是永久设计。**
    bool isExtensionClipboardSuppressed() const;

    /// 供接线与测试用的通道访问器（当前只有状态机，未接入网络层）。
    ApplePasteboardChannel& appleChannel() { return appleChannel_; }
    const ApplePasteboardChannel& appleChannel() const { return appleChannel_; }

  private:
    ApplePasteboardChannel appleChannel_;

    /// 最近一次「本机→Apple 对端」发出的内容指纹（不变量 I4 回环判定）。
    /// 0 表示尚未发过。
    uint64_t lastAppleSentFingerprint_ = 0;

  public:
    /// 远端图片回调（实验性）：收到合法 PNG 时触发（事件循环线程）。
    /// 数据只在回调期间有效，调用方须立即拷贝。
    using AppleImageFn = std::function<void(const uint8_t*, size_t)>;
    void setAppleImageHandler(AppleImageFn fn) { appleImageHandler_ = std::move(fn); }

    /// 远端 RTF 回调：收到 public.rtf flavour 时触发（事件循环线程）。
    /// 数据只在回调期间有效，调用方须立即拷贝。
    using AppleRtfFn = std::function<void(const uint8_t*, size_t)>;
    void setAppleRtfHandler(AppleRtfFn fn) { appleRtfHandler_ = std::move(fn); }

    /// 远端 HTML 回调：收到 public.html flavour 时触发（事件循环线程，#48）。
    /// 数据是**已转成 Windows CF_HTML 格式**的字节（含版本头与字节偏移），
    /// 只在回调期间有效，调用方须立即拷贝。
    using AppleHtmlFn = std::function<void(const uint8_t*, size_t)>;
    void setAppleHtmlHandler(AppleHtmlFn fn) { appleHtmlHandler_ = std::move(fn); }

  private:
    AppleImageFn appleImageHandler_;
    /// 最近发送图片的指纹（发→收同图防回环）。
    uint64_t appleSentPngFingerprint_ = 0;
    AppleRtfFn appleRtfHandler_;
    /// 最近发送 RTF 的指纹（发→收同 RTF 防回环，#48）。
    uint64_t appleSentRtfFingerprint_ = 0;
    AppleHtmlFn appleHtmlHandler_;
    /// 最近发送 HTML 的指纹（发→收同 HTML 防回环，#48）。
    uint64_t appleSentHtmlFingerprint_ = 0;
  };
}
#endif
