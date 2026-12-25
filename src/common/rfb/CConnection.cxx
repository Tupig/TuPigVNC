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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <assert.h>
#include <stdio.h>
#include <string.h>

#include <algorithm>

#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>

#include <rfb/ClipboardDiag.h>
#include <rfb/Exception.h>
#include <rfb/clipboardTypes.h>
#include <rfb/fenceTypes.h>
#include <rfb/qemuTypes.h>
#include <rfb/screenTypes.h>
#include <rfb/CMsgReader.h>
#include <rfb/CMsgWriter.h>
#include <rfb/CSecurity.h>
#include <rfb/Cursor.h>
#include <rfb/Decoder.h>
#include <rfb/KeysymStr.h>
#include <rfb/PixelBuffer.h>
#include <rfb/ScreenSet.h>
#include <rfb/Security.h>
#include <rfb/SecurityClient.h>
#include <rfb/CConnection.h>

#include <chrono>

#define XK_MISCELLANY
#define XK_XKB_KEYS
#include <rfb/keysymdef.h>

#include <rdr/InStream.h>
#include <rdr/OutStream.h>

using namespace rfb;

static core::LogWriter vlog("CConnection");

/// 把一段字节拷成 vector（指纹计算用；避免指针范围写法散落各处）。
static std::vector<uint8_t> bytesOf(const char* p, size_t n)
{
  return std::vector<uint8_t>((const uint8_t*)p, (const uint8_t*)p + n);
}

/// 单调毫秒时钟（Apple 通道的超时判定用）。
/// 用 steady_clock：system_clock 会被用户改时间/校时影响，超时会误判。
static int64_t nowMs()
{
  using namespace std::chrono;
  return duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count();
}

// 我们跟每个服务端都要求的音频格式。查看器里没有任何地方会改它，
// 而「要声音系统碰巧偏好的那个格式」只是把重采样这一步从这头挪到
// 那头而已。
static const uint8_t audioSampleFormat = qemuAudioFormatS16;
static const uint8_t audioChannels = 2;
static const uint32_t audioFrequency = 48000;

core::BoolParameter
  CConnection::noJpeg("NoJPEG", _("禁用有损 JPEG 压缩"),
                      false);

CConnection::CConnection()
  : csecurity(nullptr),
    supportsLocalCursor(false), supportsCursorPosition(false),
    supportsDesktopResize(false), supportsLEDState(false),
    supportsAudio(false),
    is(nullptr), os(nullptr), reader_(nullptr), writer_(nullptr),
    shared(false),
    state_(RFBSTATE_UNINITIALISED),
    pendingPFChange(false), preferredEncoding(encodingTight),
    compressLevel(-1), qualityLevel(-1),
    formatChange(false), encodingChange(false),
    firstUpdate(true), pendingUpdate(false), continuousUpdates(false),
    forceNonincremental(true),
    framebuffer(nullptr), decoder(this),
    hasRemoteClipboard(false), hasLocalClipboard(false),
    diagClipboardCapsReceived(false), diagClipboardFirstUpdateSeen(false),
    diagClipboardCapsFlags(0), diagServerCutTextCount(0),
    diagClipboardNotifyCount(0), diagClipboardProvideCount(0), diagAppleGuardBlockedCount(0),
    audioRequested(false)
{
}

CConnection::~CConnection()
{
  close();
}

void CConnection::setServerName(const char* name_)
{
  if (name_ == nullptr)
    name_ = "";
  serverName = name_;
}

void CConnection::setStreams(rdr::InStream* is_, rdr::OutStream* os_)
{
  is = is_;
  os = os_;

  delete reader_;
  reader_ = new CMsgReader(this, is);
  delete writer_;
  writer_ = new CMsgWriter(&server, os);
}

void CConnection::setFramebuffer(ModifiablePixelBuffer* fb)
{
  decoder.flush();

  if (fb) {
    assert(fb->width() == server.width());
    assert(fb->height() == server.height());
  }

  if ((framebuffer != nullptr) && (fb != nullptr)) {
    core::Rect rect;

    const uint8_t* data;
    int stride;

    const uint8_t black[4] = { 0, 0, 0, 0 };

  // 拷贝还有效的区域

    rect = fb->getRect();
    rect = rect.intersect(framebuffer->getRect());
    data = framebuffer->getBuffer(framebuffer->getRect(), &stride);
    fb->imageRect(rect, data, stride);

  // 把新出现的区域涂黑

    if (fb->width() > framebuffer->width()) {
      rect.setXYWH(framebuffer->width(), 0,
                   fb->width() - framebuffer->width(),
                   fb->height());
      fb->fillRect(rect, black);
    }

    if (fb->height() > framebuffer->height()) {
      rect.setXYWH(0, framebuffer->height(),
                   fb->width(),
                   fb->height() - framebuffer->height());
      fb->fillRect(rect, black);
    }
  }

  delete framebuffer;
  framebuffer = fb;
}

void CConnection::initialiseProtocol()
{
  state_ = RFBSTATE_PROTOCOL_VERSION;

  /* 重连时必须把「上一轮协商出来的能力」全部清掉。
     只改 state_ 不够：同一个 CConnection 对象在 vnc_stop 之后可以
     再次 connectTo，而 continuousUpdates / firstUpdate 这些是**服务器
     能力**，属于旧连接。带着它们去连新服务器，会出现：
       · 旧服务器开了连续更新 → continuousUpdates=true，
         新服务器还没协商、也没收到 EnableContinuousUpdates 请求，
         而 requestNewUpdate() 里 `forceNonincremental || !continuousUpdates`
         判断为假 → **一个 FramebufferUpdateRequest 都不发**，
         双方互相等，画面永远不来。
       · firstUpdate=false 会让第一次 framebufferUpdateEnd 跳过
         「启用连续更新」的握手，行为和新连接不一致。
     这些都是「连上了但没画面」的经典死法，排查时完全看不出原因。 */
  firstUpdate = true;
  pendingUpdate = false;
  continuousUpdates = false;
  forceNonincremental = true;
  pendingPFChange = false;
  formatChange = false;
  encodingChange = false;
  audioRequested = false;

  /* 服务器声明的能力也必须重置：新服务器不一定支持光标、桌面尺寸、
     音频、连续更新，沿用旧值会让客户端发出对方不认的消息。 */
  supportsLocalCursor = false;
  supportsCursorPosition = false;
  supportsDesktopResize = false;
  supportsLEDState = false;
  supportsAudio = false;
  server.supportsQEMUAudio = false;
  server.supportsContinuousUpdates = false;

  /* 剪贴板状态同理：旧会话的内容不能带到新会话。 */
  lastAppleSentFingerprint_ = 0;
  hasRemoteClipboard = false;
  hasLocalClipboard = false;
  unsolicitedClipboardAttempt = false;
  serverClipboard.clear();

  /* 诊断计数也属于「当前这次连接」（见 CConnection.h 不变量 1）：
     重连不清零，第二次会话的汇总会把第一次的计数混进去。 */
  diagClipboardCapsReceived = false;
  diagClipboardFirstUpdateSeen = false;
  diagClipboardCapsFlags = 0;
  diagServerCutTextCount = 0;
  diagClipboardNotifyCount = 0;
  diagClipboardProvideCount = 0;
  appleChannel_ = ApplePasteboardChannel{};
  diagAppleChannelState.store(static_cast<unsigned>(appleChannel_.state()),
                              std::memory_order_relaxed);
}

void CConnection::checkAppleChannelTimeout()
{
  if (appleChannel_.checkTimeout(nowMs())) {
    diagAppleChannelState.store(static_cast<unsigned>(appleChannel_.state()),
                                std::memory_order_relaxed);
    vlog.info(_("Apple 私有剪贴板通道降级：%s；回退传统 RFB 路径"),
              appleChannel_.degradeReason());
  }
}

bool CConnection::processMsg()
{
  switch (state_) {

  case RFBSTATE_PROTOCOL_VERSION: return processVersionMsg();        break;
  case RFBSTATE_SECURITY_TYPES:   return processSecurityTypesMsg();  break;
  case RFBSTATE_SECURITY:         return processSecurityMsg();       break;
  case RFBSTATE_SECURITY_RESULT:  return processSecurityResultMsg(); break;
  case RFBSTATE_SECURITY_REASON:  return processSecurityReasonMsg(); break;
  case RFBSTATE_INITIALISATION:   return processInitMsg();           break;
  case RFBSTATE_NORMAL:
    checkAppleChannelTimeout();
    return reader_->readMsg();
    break;
  case RFBSTATE_CLOSING:
    throw std::logic_error("CConnection::processMsg: Called while closing");
  case RFBSTATE_UNINITIALISED:
    throw std::logic_error("CConnection::processMsg: Not initialised yet?");
  default:
    throw std::logic_error("CConnection::processMsg: Invalid state");
  }
}

bool CConnection::processVersionMsg()
{
  char verStr[27]; // FIXME: gcc has some bug in format-overflow
  int majorVersion;
  int minorVersion;

  vlog.debug("Reading protocol version");

  if (!is->hasData(12))
    return false;

  is->readBytes((uint8_t*)verStr, 12);
  verStr[12] = '\0';

  if (sscanf(verStr, "RFB %03d.%03d\n",
             &majorVersion, &minorVersion) != 2) {
    state_ = RFBSTATE_INVALID;
    throw protocol_error(
      _("Reading version failed, not an RFB server?"));
  }

  server.setVersion(majorVersion, minorVersion);

  vlog.info(_("服务器支持 RFB 协议版本 %d.%d"),
            server.majorVersion, server.minorVersion);

// 目前官方 RFB 协议版本只有 3.3、3.7 和 3.8
  if (server.beforeVersion(3,3)) {
    vlog.error(_("Server gave unsupported RFB protocol version %d.%d"),
               server.majorVersion, server.minorVersion);
    state_ = RFBSTATE_INVALID;
    throw protocol_error(core::format(
      _("Server gave unsupported RFB protocol version %d.%d"),
      server.majorVersion, server.minorVersion));
  } else if (server.beforeVersion(3,7)) {
    server.setVersion(3,3);
  } else if (server.afterVersion(3,8)) {
    server.setVersion(3,8);
  }

  sprintf(verStr, "RFB %03d.%03d\n",
          server.majorVersion, server.minorVersion);
  os->writeBytes((const uint8_t*)verStr, 12);
  os->flush();

  state_ = RFBSTATE_SECURITY_TYPES;

  vlog.info(_("正在使用 RFB 协议版本 %d.%d"),
            server.majorVersion, server.minorVersion);

  return true;
}


bool CConnection::processSecurityTypesMsg()
{
  vlog.debug("Processing security types message");

  int secType = secTypeInvalid;

  std::list<uint8_t> secTypes;
  secTypes = security.GetEnabledSecTypes();

  if (server.isVersion(3,3)) {

  // 老的 3.3 服务端可能只提供「vnc 认证」或者「无认证」

    if (!is->hasData(4))
      return false;

    secType = is->readU32();
    if (secType == secTypeInvalid) {
      state_ = RFBSTATE_SECURITY_REASON;
      return true;
    } else if (secType == secTypeNone || secType == secTypeVncAuth) {
      if (std::find(secTypes.begin(), secTypes.end(),
                    secType) == secTypes.end())
        secType = secTypeInvalid;
    } else {
      vlog.error(_("Unknown 3.3 security type %d"), secType);
      throw protocol_error(_("Unknown 3.3 security type"));
    }

  } else {

    // >=3.7 server will offer us a list

    if (!is->hasData(1))
      return false;

    is->setRestorePoint();

    int nServerSecTypes = is->readU8();

    if (!is->hasDataOrRestore(nServerSecTypes))
      return false;
    is->clearRestorePoint();

    if (nServerSecTypes == 0) {
      state_ = RFBSTATE_SECURITY_REASON;
      return true;
    }

    for (int i = 0; i < nServerSecTypes; i++) {
      uint8_t serverSecType = is->readU8();
      vlog.debug("Server offers security type %s(%d)",
                 secTypeName(serverSecType), serverSecType);

      /* Apple Screen Sharing 对端识别（不变量：只在这里置位）。
         当前启发式只识别 31~36，不能据此证明对端一定是 Apple。

         为什么排除 30：本仓库 Security.h:51 把 30 定义为 `secTypeDH`,
         那是 TigerVNC 自己的 Diffie-Hellman 安全类型（Nettle 编进来时
         可用，config.h 有 HAVE_NETTLE）。把 30 算作 Apple 会让**任何
         支持 DH 的服务端**（TigerVNC/其他）被误判为 Apple，进而被禁掉
         全部扩展剪贴板——误伤真实用户（活 6 审核发现）。

         31~36 在本仓库未定义，但这不能排除其他实现使用这些编号。
         实测那台 Mac 提供 `30,33,36,31,32,2,35`，符合这一启发式；
         其他对端可能误判，需进一步核对协议依据。

         **不能用版本号**：Mac 报 `RFB 003.889`，但本函数返回后
         readProtocolVersion 的归一化会把 889 抹成 3.8，永远读不到原值。 */
      if (serverSecType >= 31 && serverSecType <= 36)
        server.setApplePeer(true);

      /*
  // 用服务端发来的、第一个和客户端类型匹配的类型。
  // 也就是说，服务端发的顺序就代表优先级。
       */
      if (secType == secTypeInvalid) {
        if (std::find(secTypes.begin(), secTypes.end(),
                      serverSecType) != secTypes.end())
          secType = serverSecType;
      }
    }

  // 把我们的决定告诉服务端
    if (secType != secTypeInvalid) {
      os->writeU8((uint8_t)secType);
      os->flush();
      vlog.info(_("正在选择安全类型 %s (%d)"),
                secTypeName(secType), secType);
    }
  }

  if (secType == secTypeInvalid) {
    state_ = RFBSTATE_INVALID;
    vlog.error(_("No matching security types"));
    throw protocol_error(_("No matching security types"));
  }

  state_ = RFBSTATE_SECURITY;
  csecurity = security.GetCSecurity(this, secType);

  return true;
}

bool CConnection::processSecurityMsg()
{
  vlog.debug("Processing security message");
  if (!csecurity->processMsg())
    return false;

  state_ = RFBSTATE_SECURITY_RESULT;

  return true;
}

bool CConnection::processSecurityResultMsg()
{
  vlog.debug("Processing security result message");
  int result;

  if (server.beforeVersion(3,8) && csecurity->getType() == secTypeNone) {
    result = secResultOK;
  } else {
    if (!is->hasData(4))
      return false;
    result = is->readU32();
  }

  switch (result) {
  case secResultOK:
    securityCompleted();
    return true;
  case secResultFailed:
    vlog.debug("Auth failed");
    break;
  case secResultTooMany:
    vlog.debug("Auth failed: Too many tries");
    break;
  default:
    throw protocol_error(_("Unknown security result from server"));
  }

  if (server.beforeVersion(3,8)) {
    state_ = RFBSTATE_INVALID;
    throw auth_error(_("Authentication failed"));
  }

  state_ = RFBSTATE_SECURITY_REASON;
  return true;
}

bool CConnection::processSecurityReasonMsg()
{
  vlog.debug("Processing security reason message");

  if (!is->hasData(4))
    return false;

  is->setRestorePoint();

  uint32_t len = is->readU32();
  if (!is->hasDataOrRestore(len))
    return false;
  is->clearRestorePoint();

  std::vector<char> reason(len + 1);
  is->readBytes((uint8_t*)reason.data(), len);
  reason[len] = '\0';

  state_ = RFBSTATE_INVALID;
  if (core::isValidUTF8(reason.data()))
    throw auth_error(reason.data());
  else
    throw auth_error(core::latin1ToUTF8(reason.data()));
}

bool CConnection::processInitMsg()
{
  vlog.debug("Reading server initialisation");
  return reader_->readServerInit();
}

void CConnection::securityCompleted()
{
  state_ = RFBSTATE_INITIALISATION;
  vlog.debug("Authentication success!");
  writer_->writeClientInit(shared);
}

void CConnection::close()
{
  /* 断开时再打一条最终汇总，兜住「连了很久、一个剪贴板消息都没有」
     的情况——这类会话恰恰是排查时最需要证据的。
     幂等保护（CConnection.h 不变量 2）：~CConnection() 与
     VncSession::~VncSession() 都会调 close()，第二次进来不得再打。 */
  if (diagClipboardFirstUpdateSeen) {
    diagLogClipboardCapabilities("连接断开时");
    diagClipboardFirstUpdateSeen = false;  // 打过即清，保证至多一次
  }

  state_ = RFBSTATE_CLOSING;

  /*
  // 已经在关了，那就把挂起的解码器错误只记日志
   * problems
   */
  try {
    decoder.flush();
  } catch (std::exception& e) {
    vlog.error("%s", e.what());
  }

  setFramebuffer(nullptr);
  delete csecurity;
  csecurity = nullptr;
  delete reader_;
  reader_ = nullptr;
  delete writer_;
  writer_ = nullptr;
}

void CConnection::setDesktopSize(int w, int h)
{
  decoder.flush();

  server.setDimensions(w, h);

  if (continuousUpdates)
    writer()->writeEnableContinuousUpdates(true, 0, 0,
                                           server.width(),
                                           server.height());

  resizeFramebuffer();
  assert(framebuffer != nullptr);
  assert(framebuffer->width() == server.width());
  assert(framebuffer->height() == server.height());
}

void CConnection::setExtendedDesktopSize(unsigned reason,
                                         unsigned result,
                                         int w, int h,
                                         const ScreenSet& layout)
{
  decoder.flush();

  server.supportsSetDesktopSize = true;

  if ((reason != reasonClient) || (result == resultSuccess))
    server.setDimensions(w, h, layout);

  if ((reason == reasonClient) && (result != resultSuccess)) {
    vlog.error(_("调整远程会话大小失败：%d"), result);
    return;
  }

  if (continuousUpdates)
    writer()->writeEnableContinuousUpdates(true, 0, 0,
                                           server.width(),
                                           server.height());

  resizeFramebuffer();
  assert(framebuffer != nullptr);
  assert(framebuffer->width() == server.width());
  assert(framebuffer->height() == server.height());
}

void CConnection::setCursor(int width, int height,
                            const core::Point& hotspot,
                            const uint8_t* data)
{
  Cursor cursor(width, height, hotspot, data);
  server.setCursor(cursor);
}

void CConnection::setCursorPos(const core::Point& /*pos*/)
{
}

void CConnection::setName(const char* name)
{
  server.setName(name);
}

void CConnection::fence(uint32_t flags, unsigned len, const uint8_t data[])
{
  server.supportsFence = true;

  if (flags & fenceFlagRequest) {
  // FIXME: 我们是同步处理一切的，并且假定用我们的代码也这样，
  //        所以「等待格式切换」这种事天然就被处理掉了
    //        these flags
    flags = flags & (fenceFlagBlockBefore | fenceFlagBlockAfter);

    writer()->writeFence(flags, len, data);
    return;
  }
}

void CConnection::endOfContinuousUpdates()
{
  server.supportsContinuousUpdates = true;

  // 收到了格式切换的标记，那就把挂起的那个切换标记为
  // 正在进行
  // one active
  if (pendingPFChange) {
    server.setPF(pendingPF);
    pendingPFChange = false;

  // 可能还有另一个切换挂着
    if (formatChange)
      requestNewUpdate();
  }
}

void CConnection::supportsQEMUKeyEvent()
{
  server.supportsQEMUKeyEvent = true;
}

void CConnection::supportsQEMUAudio()
{
  server.supportsQEMUAudio = true;
}

void CConnection::supportsExtendedMouseButtons()
{
  server.supportsExtendedMouseButtons = true;
}

void CConnection::serverInit(int width, int height,
                             const PixelFormat& pf,
                             const char* name)
{
  server.setDimensions(width, height);
  server.setPF(pf);
  server.setName(name);

  state_ = RFBSTATE_NORMAL;
  vlog.debug("Initialisation done");

  initDone();
  assert(framebuffer != nullptr);
  assert(framebuffer->width() == server.width());
  assert(framebuffer->height() == server.height());

  // 得保证 SetEncodings 至少调过一次
  encodingChange = true;

  /* Apple 私有剪贴板通道启动（活 6）。
     **时机硬约束**：ViewerInfo 必须在 ServerInit **之后**发——早于它
     Mac 会直接掐断连接（V2 反向对照实测）。这里就是 ServerInit 处理
     完成点，满足约束。

     只有启发式识别为 Apple 对端才发（不变量 I1）：安全类型含 31~36。 */
  if (server.isApplePeer()) {
    appleChannel_.activate(nowMs());
    diagAppleChannelState.store(static_cast<unsigned>(appleChannel_.state()),
                                std::memory_order_relaxed);
    /* 防御性守卫：激活成功时应为 Active；若未来激活失败则不发消息。 */
    if (appleChannel_.maySendAppleMessage()) {
      writer()->writeAppleMessage(applePasteboard::buildViewerInfo());
      writer()->writeAppleMessage(applePasteboard::buildAutoPasteboard());
      // 对照实验（连接即取）：不等 MiscStatus 通知，连接建立就请求一次
      // 全量 pasteboard。若 Mac 剪贴板已有文字，能直接换回内容——把
      // 「通知触发」和「Mac 拒给内容」两种假设一次分开。
      writer()->writeAppleMessage(applePasteboard::buildFetchPasteboard(false));
      vlog.info(_("Apple 对端：已发送 ViewerInfo + AutoPasteboard + 全量 Fetch，私有剪贴板通道启动"));
    }
  }

  requestNewUpdate();

  // 这个初始更新请求是个边角情况，所以这儿得帮忙把格式设对
  if (pendingPFChange) {
    server.setPF(pendingPF);
    pendingPFChange = false;
  }
}

bool CConnection::readAndDecodeRect(const core::Rect& r, int encoding,
                                    const PixelFormat& pf,
                                    ModifiablePixelBuffer* pb)
{
  // 可能还有帧在用旧的像素格式
  // 必须在换格式**之前** flush：挂起的帧用的是旧格式。
  decoder.flush();

  // 像素格式守卫：构造时存当前格式，析构时无条件恢复。
  //
  // 为什么必须 RAII 而不是手工 setPF 回去：decodeRect 抛异常（矩形数据
  // 损坏、内存不足）时，手工恢复那行永远执行不到——server.pf() 就永久
  // 停在矩形自己的格式上，之后**所有**画面颜色都是错的，而且不会自愈
  // （后续矩形只 set 各自的临时格式）。异常路径退出本函数 → 守卫析构
  // → 格式必然还原，正常路径和异常路径走同一份恢复代码，不会漏。
  struct PFGuard {
    CConnection* conn;
    PixelFormat saved;
    PFGuard(CConnection* c, const PixelFormat& pf)
      : conn(c), saved(c->server.pf()) { c->server.setPF(pf); }
    ~PFGuard() { conn->server.setPF(saved); }
  } guard(this, pf);

  // 活 12 打点：热路径只做一次时间戳读取 + 一次原子加，无分配无锁。
  const auto decodeStart = std::chrono::steady_clock::now();
  bool ret = decoder.decodeRect(r, encoding, pb);
  decoder.flush();
  // 活 12：累加到**本帧增量**（非累计），由派生类在帧末一次性发布进快照，
  // 保证读侧拿到的 A/B/C 属于同一批已完成帧（审查指出单变量 atomic 做不到）。
  frameDecodeUs_ += static_cast<unsigned long long>(
      std::chrono::duration_cast<std::chrono::microseconds>(
          std::chrono::steady_clock::now() - decodeStart).count());

  return ret;
}

void CConnection::framebufferUpdateStart()
{
  assert(framebuffer != nullptr);

  // 注意：支持持续更新的话，这可能就不成立了
  pendingUpdate = false;

  requestNewUpdate();
}

void CConnection::framebufferUpdateEnd()
{
  decoder.flush();

  // 格式切换已经排好，现在我们用旧格式的那个更新也过去了。
  // 该启用新的了。
  if (pendingPFChange && !continuousUpdates) {
    server.setPF(pendingPF);
    pendingPFChange = false;
  }

  if (firstUpdate) {
    if (server.supportsContinuousUpdates) {
      vlog.info(_("正在启用连续更新"));
      continuousUpdates = true;
      onContinuousUpdatesEnabled();
      writer()->writeEnableContinuousUpdates(true, 0, 0,
                                             server.width(),
                                             server.height());
    }

    firstUpdate = false;

    /* 此刻能力协商已完成（SetEncodings 早发过、服务器该通告的
       能力伪编码也都在第一次更新里到了）。打一条剪贴板能力汇总，
       把「什么没收到」也记下来——否则「Mac 剪贴板不通」这类问题
       只能靠猜。 */
    diagClipboardFirstUpdateSeen = true;
    diagLogClipboardCapabilities("首次画面更新后");
  }

  // 服务端发一个带那个伪编码的矩形，就是在告诉我们它能发音频，
  // 所以这是最早能安全开口要它的时机
  if (server.supportsQEMUAudio && supportsAudio && !audioRequested)
    requestAudio();
}

void CConnection::requestAudio()
{
  assert(!audioRequested);

  // 不管答不答应，只问一次。一个「本来能发音频、结果被拒了」的
  // 服务端不会再提第二次。
  audioRequested = true;

  vlog.info(_("正在请求音频（格式 %d，%d 声道，%d Hz）"),
            (int)audioSampleFormat, (int)audioChannels,
            (int)audioFrequency);

  writer()->writeQEMUAudioSetFormat(audioSampleFormat, audioChannels,
                                    audioFrequency);
  writer()->writeQEMUAudioEnable(true);
}

void CConnection::audioBegin()
{
  // 从来没被要过音频的服务端没理由发这个
  // sending any
  if (!server.supportsQEMUAudio)
    throw protocol_error(_("意外的音频消息"));

  handleAudioBegin();
}

void CConnection::audioEnd()
{
  if (!server.supportsQEMUAudio)
    throw protocol_error(_("意外的音频消息"));

  handleAudioEnd();
}

void CConnection::audioData(const uint8_t* data, size_t length)
{
  if (!server.supportsQEMUAudio)
    throw protocol_error(_("意外的音频消息"));

  handleAudioData(data, length);
}

bool CConnection::dataRect(const core::Rect& r, int encoding)
{
  // 活 12 打点：直解路径（无 PixelFormat 转换），同样只做一次时间戳 + 一次原子加。
  const auto decodeStart = std::chrono::steady_clock::now();
  const bool ret = decoder.decodeRect(r, encoding, framebuffer);
  // 活 12：累加到**本帧增量**（非累计），由派生类在帧末一次性发布进快照，
  // 保证读侧拿到的 A/B/C 属于同一批已完成帧（审查指出单变量 atomic 做不到）。
  frameDecodeUs_ += static_cast<unsigned long long>(
      std::chrono::duration_cast<std::chrono::microseconds>(
          std::chrono::steady_clock::now() - decodeStart).count());
  return ret;
}

void CConnection::setColourMapEntries(int /*firstColour*/,
                                      int /*nColours*/,
                                      uint16_t* /*rgbs*/)
{
  vlog.error(_("来自服务器的 SetColourMapEntries 无效！"));
}

void CConnection::serverCutText(const char* str)
{
  cacheServerCutText(str);
  handleClipboardAnnounce(true);
}

void CConnection::cacheServerCutText(const char* str)
{
  // 不变量：接受不同正文后，旧发送指纹不再阻挡随后重新复制的相同文字。
  lastAppleSentFingerprint_ = 0;
  hasLocalClipboard = false;

  serverClipboard = str;
  hasRemoteClipboard = true;

  ++diagServerCutTextCount;
  vlog.debug("剪贴板诊断: 收到传统 ServerCutText（%llu 字节，累计 %u 条）",
             (unsigned long long)strlen(str),
             diagServerCutTextCount.load(std::memory_order_relaxed));
}

void CConnection::setLEDState(unsigned int state)
{
  server.setLEDState(state);
}

void CConnection::appleMiscStatus(uint16_t command)
{
  /* 收到任何 Apple 消息都算「对端认我们」——重置降级定时器（不变量 I2）。 */
  appleChannel_.noteResponse();

  if (command != appleMiscCommandPasteboardChanged)
    return;   /* 状态类通知（实测 27.2.1 恒发 command=12），不是剪贴板变更 */

  /* command=2：剪贴板变了 → 要 promises 拿格式列表（PR#88 的流程）。 */
  vlog.info(_("Apple 对端报告剪贴板变更，请求格式列表"));
  if (appleChannel_.maySendAppleMessage())
    writer()->writeAppleMessage(applePasteboard::buildFetchPasteboard(true));
}

void CConnection::applePasteboardFormats(const uint8_t* raw, int rawLen)
{
  appleChannel_.noteResponse();
  // 不变量：仅在 Apple 通道活跃且列表含 UTF-8 文本或 public.png 时
  // 请求一次正文；两者都没有（例如纯图片其它格式）不拉。
  if (!server.isApplePeer() || !appleChannel_.maySendAppleMessage())
    return;

  const std::vector<uint8_t> data(raw, raw + rawLen);

  /* #47-A 只读探测：把 promises 里声明的全部 flavour 名记进日志。
     动机：文件传输只有 Apple 私有 flavour 这条路可走（Mac 从不发
     ClipboardCaps、不用扩展剪贴板协议），而文件类 flavour 的 UTI
     组包没有公开规范可抄——先确认 Mac **到底会不会列文件 flavour**，
     才知道这条路存不存在。

     不变量：本探测**只读**——不发任何消息、不请求正文。往 Apple 对端
     发 TigerVNC 扩展剪贴板消息会直接断连（实测），探针必须无副作用。 */
  {
    std::vector<std::string> names;
    bool hasFile = false;
    applePasteboard::listFlavourNames(data, &names, &hasFile);
    std::string joined;
    for (size_t i = 0; i < names.size(); i++) {
      if (i) joined += ", ";
      joined += names[i];
    }
    vlog.info(_("Apple Pasteboard：promises 声明的格式：%s"),
              joined.empty() ? "(空)" : joined.c_str());
    vlog.info(_("Apple Pasteboard：%s"),
              hasFile ? _("对端声明了文件类格式（文件传输有此可能）")
                      : _("对端未声明文件类格式"));

    /* 记成能力状态（#47）。只读探测的结果，供上层决定文案。
       不变量：探测到就定死（后续 promises 不会推翻）——同一会话里
       对端声明过的 flavour 集合是稳定的，反复改写会让状态抖动。 */
    if (filePasteCapability_ == 0)
      filePasteCapability_ = hasFile ? 1 : 2;
  }

  /* #38：只看「声明了哪些格式」，不看数据长度。promises 阶段数据段为空，
     用 extractUtf8Text 判断会把「声明了文本」误判成「没有文本」。 */
  /* #48：RTF 也算「有内容」——macOS 带格式的文本会同时声明
     public.rtf，只看文本会让「声明了 RTF 但正文没拉」，富文本到不了。 */
  /* #48：HTML 也要算「有内容」——Mac 上「从网页复制」声明的是 public.html，
     **不是** public.rtf。原来只认 RTF，网页复制的富格式就永远拉不下来。
     真机实测（2026-12-25）：promises 里有 public.html，客户端只收到纯文本。 */
  if (applePasteboard::hasUtf8TextFlavour(data) ||
      applePasteboard::hasImageFlavour(data) ||
      applePasteboard::hasRtfFlavour(data) ||
      applePasteboard::hasHtmlFlavour(data))
    writer()->writeAppleMessage(applePasteboard::buildFetchPasteboard(false));
}

void CConnection::applePasteboard(const uint8_t* raw, int rawLen)
{
  appleChannel_.noteResponse();

  const std::vector<uint8_t> data(raw, raw + rawLen);

  /* 诊断（#48）：把正文包里实际存在的 flavour 名逐个记下来。
     目的：网页复制的包（58 KB）里 promises 声明了 public.rtf 与 public.html，
     但正文包里提不到它们——需要看清包里到底有哪些 flavour、名字叫什么、
     解析在哪一步断掉。

     不变量：本诊断**只读**——遍历 flavour 包、只记名字，不改数据、
     不发任何消息。 */
  {
    std::vector<std::string> names;
    applePasteboard::listFlavourNames(data, &names, nullptr);
    std::string joined;
    for (size_t i = 0; i < names.size(); i++) {
      if (i) joined += ", ";
      joined += names[i];
    }
    vlog.info(_("Apple Pasteboard：正文包的 flavour：%s（包长 %d 字节）"),
              joined.empty() ? "(解析中断，无 flavour)" : joined.c_str(),
              (int)data.size());
  }

  /* 文本路径（不变量 I4 回环防护：口径两端都是「提取出来的 UTF-8 文本」）。 */
  std::string text;
  if (applePasteboard::extractUtf8Text(data, &text)) {
    const std::vector<uint8_t> textBytes(bytesOf(text.data(), text.size()));
    if (lastAppleSentFingerprint_ != 0 &&
        applePasteboard::fingerprint(textBytes) == lastAppleSentFingerprint_) {
      vlog.debug("Apple Pasteboard：内容与刚发出的相同，判定回环，忽略");
      return;
    }
    vlog.info(_("Apple Pasteboard：收到远端文本 %d 字节"),
              (int)text.size());
    // 同一包中的富格式先于文本上报，由文本回调统一触发写入。
  }

  /* 图片路径（实验性）：PNG flavour 命中且签名合法才上报。
     不变量：落到本机剪贴板的图片字节必须以 PNG 魔数开头——
     extractPngImage 已校验，这里指纹比对防回环后走专用回调。

     两类指纹必须分开（#36）：lastAppleSentFingerprint_ 记的是「最近一次发出的
     文本」指纹，appleSentPngFingerprint_ 记的是「最近一次发出的图片」指纹。
     拿图片去比文本指纹，会在文本与图片交替时误判（图片永远不会等于文本哈希，
     于是回环照收），也会把收到的图片误记成「我们发过的图片」，导致下一次
     真正发送同一张图时被当成回环丢掉。 */
  /* 图片路径（#48 多格式）：macOS 截图默认是 TIFF，网页复制常是
     PNG/JPEG/GIF——只认 PNG 会让「Mac 上截的图粘不出来」。
     提取时保留 flavour 名，托管侧据此选解码器（转成 PNG 再写本机剪贴板）。

     不变量：交给托管侧的字节必须是 flavour 包里**原样**的 data 段——
     原生层不做转码（没有编解码器），转码在托管侧做。
     回环防护：与「刚发出的图片」比指纹（同类型比较）——图片指纹
     与文本/RTF 各自独立，不能混用。 */
  std::vector<uint8_t> image;
  const char* flavourName = nullptr;
  if (text.empty() && applePasteboard::extractImage(data, &image, &flavourName)) {
    const uint64_t imageFingerprint = applePasteboard::fingerprint(image);
    if (appleSentPngFingerprint_ != 0 &&
        imageFingerprint == appleSentPngFingerprint_) {
      vlog.debug("Apple Pasteboard：图片与刚发出的相同，判定回环，忽略");
      return;
    }
    vlog.info(_("Apple Pasteboard：收到远端图片 %d 字节（flavour=%s）"),
              (int)image.size(), flavourName != nullptr ? flavourName : "?");
    if (appleImageHandler_)
      appleImageHandler_(image.data(), image.size());
    return;
  }

  /* RTF 路径（#48）：macOS 剪贴板里带格式的文本同时提供
     public.utf8-plain-text 和 public.rtf。纯文本已经被上面那条
     路径取走了（serverCutText），这里再把 RTF 原样上报，
     让本机剪贴板能同时拿到纯文本和富格式。

     不变量：上报的字节必须是 flavour 包里 public.rtf 的**原样**
     data 段——不转码不截断。RTF 头 "{\rtf1" 是解析器的格式判据，
     动了 Word/浏览器就解析失败。

     回环防护：和文本/图片各自独立地比指纹——刚发出去的 RTF
     再收到时不重复上报（否则用户会看到「粘回来的是我刚发的」）。 */
  std::vector<uint8_t> rtf;
  if (applePasteboard::extractRtf(data, &rtf)) {
    const uint64_t rtfFingerprint = applePasteboard::fingerprint(rtf);
    if (appleSentRtfFingerprint_ != 0 &&
        rtfFingerprint == appleSentRtfFingerprint_) {
      vlog.debug("Apple Pasteboard：RTF 与刚发出的相同，判定回环，忽略");
    } else {
      vlog.info(_("Apple Pasteboard：收到远端 RTF %d 字节"), (int)rtf.size());
      if (appleRtfHandler_)
        appleRtfHandler_(rtf.data(), rtf.size());
    }
  }

  /* HTML 路径（#48）：Mac 网页复制声明 public.html，裸 HTML 要转成
     Windows 的 CF_HTML 格式再上报（macOS 给的是标准 UTI，没有版本头）。

     不变量：上报的字节必须是**合法的 CF_HTML**——头部五个偏移量逐个等于
     实际字节位置。偏移错了 Word/浏览器会解析失败（粘出来是空白）。

     回环防护：与文本/图片/RTF 各自独立地比指纹。 */
  std::vector<uint8_t> html;
  if (applePasteboard::extractHtml(data, &html)) {
    const std::vector<uint8_t> cfHtml = applePasteboard::toCfHtml(html);
    if (cfHtml.empty()) {
      vlog.error("Apple Pasteboard：HTML 转 CF_HTML 失败，回退纯文本");
    } else {
      vlog.info(_("Apple Pasteboard：收到远端 HTML %d 字节（转 CF_HTML 后 %d 字节）"),
                (int)html.size(), (int)cfHtml.size());
      if (appleHtmlHandler_)
        appleHtmlHandler_(cfHtml.data(), cfHtml.size());
    }
  }
  // 不变量：同包富格式回调先于文本；转换失败也不能丢弃纯文本。
  if (!text.empty())
    serverCutText(text.c_str());
}

bool CConnection::isExtensionClipboardSuppressed() const
{
  /* 对 Apple 对端**无论通道处于什么状态**，一律禁止一切 TigerVNC 扩展
     剪贴板消息（Caps/Notify/Provide/Request/Peek）。

     为什么不能「只在 Active 时压制」：对 Mac 发扩展消息实测会**直接断连**
     （B6）。如果降级后解除压制，降级这个动作本身就会把连接踢掉——
     降级本该是保护，反而变成伤害（活 6 审核发现）。

     降级后的正确行为：只走**传统 RFB**（ClientCutText/ServerCutText），
     Mac 是否理这条路由它自己决定——我们不声称一定可用。

     只有「非 Apple 对端」才走扩展路径。 */
  return server.isApplePeer();
}

void CConnection::clipboardCaps(uint32_t flags, const uint32_t* lengths)
{
  int i;
  uint32_t sizes[] = { 0 };

  diagClipboardCapsReceived = true;
  diagClipboardCapsFlags = flags;
  vlog.debug("Got server clipboard capabilities: flags=0x%08x", flags);
  for (i = 0;i < 16;i++) {
    if (flags & (1 << i)) {
      const char *type;

      switch (1 << i) {
        case clipboardUTF8:
          type = "Plain text";
          break;
        case clipboardRTF:
          type = "Rich text";
          break;
        case clipboardHTML:
          type = "HTML";
          break;
        case clipboardDIB:
          type = "Images";
          break;
        case clipboardFiles:
          type = "Files";
          break;
        default:
          vlog.debug("    Unknown format 0x%x", 1 << i);
          continue;
      }

      if (lengths[i] == 0)
        vlog.debug("    %s (only notify)", type);
      else {
        vlog.debug("    %s (automatically send up to %s)",
                   type, core::iecPrefix(lengths[i], "B").c_str());
      }
    }
  }

  server.setClipboardCaps(flags, lengths);

  /* 不变量 I3（Apple 对端绝不断连的硬约束）：**绝不能对 Apple Screen
     Sharing 对端回写 TigerVNC 扩展剪贴板 caps**——实测发出去直接 TCP
     断连（B6 实测，logs/apple-raw-20261215.log 同源）。Apple 对端走
     私有 pasteboard 通道（ApplePasteboard.h），标准扩展在这条路上不可用。

     注意：这里只是**不回写 caps**，不影响标准 RFB 的 ClientCutText /
     ServerCutText 路径（Mac 两条都无视，但至少不会断连）。 */
  /* 不变量 I3：对 Apple 对端发 TigerVNC 扩展剪贴板消息会直接断连（实测）。
     但**只在私有通道真的 Active 时才跳过**——通道未接线时恒为 Disabled，
     此时跳过等于让 Mac 的剪贴板彻底不通（比改动前更差）。
     TODO(活6): 通道接线完成后此条件在 Apple 对端上恒为真。 */
  if (isExtensionClipboardSuppressed()) {
    ++diagAppleGuardBlockedCount;
    vlog.debug("Apple 通道已启用：跳过 TigerVNC 扩展剪贴板 caps 回写（实测会断连）");
    return;
  }

  writer()->writeClipboardCaps(rfb::clipboardUTF8 |
                               rfb::clipboardRequest |
                               rfb::clipboardPeek |
                               rfb::clipboardNotify |
                               rfb::clipboardProvide,
                               sizes);
}

void CConnection::clipboardRequest(uint32_t flags)
{
  if (!(flags & rfb::clipboardUTF8)) {
    vlog.debug("Ignoring clipboard request for unsupported formats 0x%x", flags);
    return;
  }
  if (!hasLocalClipboard) {
    vlog.debug("Ignoring unexpected clipboard request");
    return;
  }
  handleClipboardRequest();
}

void CConnection::clipboardPeek()
{
  /* Apple 对端禁止一切扩展消息（实测断连，见 isExtensionClipboardSuppressed）。 */
  if (isExtensionClipboardSuppressed())
    return;
  if (server.clipboardFlags() & rfb::clipboardNotify)
    writer()->writeClipboardNotify(hasLocalClipboard ? rfb::clipboardUTF8 : 0);
}

void CConnection::clipboardNotify(uint32_t flags)
{
  hasRemoteClipboard = false;

  ++diagClipboardNotifyCount;
  vlog.debug("剪贴板诊断: 收到扩展 clipboardNotify flags=0x%08x（累计 %u 条）",
             flags, diagClipboardNotifyCount.load(std::memory_order_relaxed));

  if (flags & rfb::clipboardUTF8) {
    hasLocalClipboard = false;
    handleClipboardAnnounce(true);
  } else {
    handleClipboardAnnounce(false);
  }
}

void CConnection::clipboardProvide(uint32_t flags,
                                   const size_t* lengths,
                                   const uint8_t* const* data)
{
  if (!(flags & rfb::clipboardUTF8)) {
    vlog.debug("Ignoring clipboard provide with unsupported formats 0x%x", flags);
    return;
  }

  // FIXME: 这段转换魔法应该挪到 CMsgReader 里
  if (!core::isValidUTF8((const char*)data[0], lengths[0])) {
    vlog.error(_("剪贴板中的 UTF-8 序列无效"));
    return;
  }
  serverClipboard = core::convertLF((const char*)data[0], lengths[0]);
  hasRemoteClipboard = true;
  ++diagClipboardProvideCount;
  vlog.debug("clipboardProvide: 收到远端剪贴板 %llu 字节（累计 %u 条）",
             (unsigned long long)lengths[0],
             diagClipboardProvideCount.load(std::memory_order_relaxed));

  // FIXME: 大概该校验一下这份数据是不是真的被请求过
  handleClipboardData(serverClipboard.c_str());
}

void CConnection::initDone()
{
}

void CConnection::resizeFramebuffer()
{
  assert(false);
}

void CConnection::diagLogClipboardCapabilities(const char* when)
{
  /* 格式化逻辑抽在 rfb/ClipboardDiag.h 里（header-only 纯函数）——
     诊断日志本身写进 vlog 没法断言，而「什么算没收到」「怎么措辞」
     才是会出错的地方，单独测得到。 */
  ClipboardDiag d;
  /* atomic → 普通类型快照：diagLog 本身在事件循环线程调用（close 前或
     首帧检查点），读到的值与日志行天然一致；load 是撕裂安全的。 */
  d.capsReceived = diagClipboardCapsReceived.load(std::memory_order_relaxed);
  d.capsFlags = diagClipboardCapsFlags.load(std::memory_order_relaxed);
  d.serverCutTextCount = diagServerCutTextCount.load(std::memory_order_relaxed);
  d.notifyCount = diagClipboardNotifyCount.load(std::memory_order_relaxed);
  d.provideCount = diagClipboardProvideCount.load(std::memory_order_relaxed);

  for (const std::string& line : rfb::formatClipboardCapabilities(d, when))
    vlog.info("%s", line.c_str());
}

void CConnection::handleClipboardRequest()
{
}

void CConnection::handleClipboardAnnounce(bool /*available*/)
{
}

void CConnection::handleClipboardData(const char* /*data*/)
{
}

void CConnection::handleAudioBegin()
{
}

void CConnection::handleAudioEnd()
{
}

void CConnection::handleAudioData(const uint8_t* /*data*/,
                                  size_t /*length*/)
{
}

void CConnection::requestClipboard()
{
  /* 不变量（#45，可判定）：请求剪贴板内容时，**必须真的去取**，不能拿旧缓存顶替。

     改前的顺序是「缓存命中 → 直接返回」，于是 Mac 主动报告剪贴板变了以后，
     我们反复把**上一次**的内容回给界面，永远拿不到新的。真机日志证据
     （logs/mac-probe/core-log.txt）：
       [30] Apple 对端报告剪贴板变更，请求格式列表
       [100] requestClipboard: 用已缓存的远端内容     ← 拿旧缓存顶替
     Mac 明明发来了 1229163 / 524651 字节的新内容，我们却没取。

     正确顺序：
       ① Apple 对端 → 走私有 pasteboard 通道取正文（buildFetchPasteboard）
       ② 传统服务器且已缓存 → 用缓存（传统 RFB 只有 ServerCutText 主动发，
          没有「请求」消息，缓存是唯一来源）
       ③ 传统服务器未缓存 → 按服务器通告的能力发请求 */
  if (isExtensionClipboardSuppressed()) {
    /* Apple 对端：禁止一切扩展消息（实测断连），但私有通道可用。
       通道未激活时不能发私有消息——此时无路可走，只能等对端再通知。 */
    ++diagAppleGuardBlockedCount;
    if (appleChannel_.maySendAppleMessage()) {
      vlog.debug("requestClipboard: Apple 通道取正文");
      writer()->writeAppleMessage(applePasteboard::buildFetchPasteboard(false));
    } else {
      vlog.debug("requestClipboard: Apple 通道未激活，等对端再次通知");
    }
    return;
  }

  /* 排查剪贴板不同步时看这条：flags=0 表示服务器没通告任何扩展
     剪贴板能力，此时不会发请求，只能等服务端主动发传统 CutText。 */
  if (hasRemoteClipboard) {
    vlog.debug("requestClipboard: 用已缓存的远端内容");
    handleClipboardData(serverClipboard.c_str());
    return;
  }

  if (server.clipboardFlags() & rfb::clipboardRequest) {
    vlog.debug("requestClipboard: 发送扩展 ClipboardRequest");
    writer()->writeClipboardRequest(rfb::clipboardUTF8);
  } else {
    vlog.debug("requestClipboard: 服务器未通告 Request 能力（flags=0x%08x），"
               "不发请求，等待传统 ServerCutText",
               server.clipboardFlags());
  }
}

void CConnection::announceClipboard(bool available)
{
  hasLocalClipboard = available;
  unsolicitedClipboardAttempt = false;

  /* 不变量 I3：Apple 对端不走 TigerVNC 扩展剪贴板路径（实测断连）。
     本机剪贴板变化由 Apple 私有通道处理（发送 pasteboard 消息），
     不在此处发任何扩展消息。 */
  if (isExtensionClipboardSuppressed()) {
    ++diagAppleGuardBlockedCount;
    /* Apple 通道：不发任何 TigerVNC 扩展消息（实测断连），但**必须触发
       内容回调**——托管层正是通过 handleClipboardRequest() 把本机文本
       交下来、再由 sendClipboardData() 走 pasteboard(0x1f) 发出去。
       这里直接 return 会让整条发送链路断掉（活 6 审核发现）。

       只对 available 触发：撤消通告（available=false）时没有内容要发，
       调下去反而会让托管层白读一次剪贴板。空内容由托管层自己拦
       （PushLocalClipboardCore 的空文本分支），原生层不重复判。 */
    vlog.debug("Apple 通道：跳过扩展剪贴板通告，直接走内容回调");
    if (available)
      handleClipboardRequest();
    return;
  }

  // 想试试没被要求的传输？
  if (available &&
      (server.clipboardSize(rfb::clipboardUTF8) > 0) &&
      (server.clipboardFlags() & rfb::clipboardProvide)) {
    vlog.debug("Attempting unsolicited clipboard transfer...");
    unsolicitedClipboardAttempt = true;
    handleClipboardRequest();
    return;
  }

  if (server.clipboardFlags() & rfb::clipboardNotify) {
    writer()->writeClipboardNotify(available ? rfb::clipboardUTF8 : 0);
    return;
  }

  if (available)
    handleClipboardRequest();
}

void CConnection::sendClipboardData(const char* data)
{
  /* 不变量 I3：Apple 对端不走扩展剪贴板路径（Provide/Notify 实测断连）。
     发到 Mac 的剪贴板内容走 ApplePasteboard 的 pasteboard(0x1f) 消息，
     由 Apple 通道负责；这里直接返回，避免任何扩展消息落到线路上。 */
  if (isExtensionClipboardSuppressed()) {
    ++diagAppleGuardBlockedCount;
    /* 不变量：Apple 对端通道非 Active 时不得发送私有消息；文本改发
       标准 ClientCutText。这里只影响 Apple 对端，不保证对方处理该消息。 */
    if (!appleChannel_.maySendAppleMessage()) {
      writer()->writeClientCutText(data);
      return;
    }
    /* Apple 通道已启用：改走私有 pasteboard 消息（不变量 I3）。
       记指纹用于回环判定（I4）——**口径必须与接收端一致**：
       两端都算「提取出来的 UTF-8 文本」，不能一端算纯文本、
       另一端算 flavour 包（那样永远不相等，回环防护形同虚设；
       活 6 审核发现）。 */
    const std::vector<uint8_t> text(bytesOf(data, strlen(data)));
    lastAppleSentFingerprint_ = applePasteboard::fingerprint(text);
    writer()->writeAppleMessage(applePasteboard::buildPasteboardText(data));
    vlog.debug("Apple 通道：已发送 pasteboard 文本 %d 字节",
               (int)strlen(data));
    return;
  }

  if (server.clipboardFlags() & rfb::clipboardProvide) {
  // FIXME: 这段转换魔法应该挪到 CMsgWriter 里
    std::string filtered(core::convertCRLF(data));
    size_t sizes[1] = { filtered.size() + 1 };
    const uint8_t* datas[1] = { (const uint8_t*)filtered.c_str() };

    if (unsolicitedClipboardAttempt) {
      unsolicitedClipboardAttempt = false;
      if (sizes[0] > server.clipboardSize(rfb::clipboardUTF8)) {
        vlog.debug("Clipboard was too large for unsolicited clipboard transfer");
        if (server.clipboardFlags() & rfb::clipboardNotify)
          writer()->writeClipboardNotify(rfb::clipboardUTF8);
        return;
      }
    }

    writer()->writeClipboardProvide(rfb::clipboardUTF8, sizes, datas);
  } else {
    writer()->writeClientCutText(data);
  }
}

bool CConnection::sendAppleImage(const uint8_t* png, uint32_t len)
{
  // 不变量：只有 Apple 对端且通道 Active 才发私有图片消息；
  // PNG 字节必须以魔数开头，否则拒绝（防把任意字节标成图片）。
  static const uint8_t kPngSig[8] = {0x89, 'P', 'N', 'G', 0x0d, 0x0a, 0x1a, 0x0a};
  if (png == nullptr || len < sizeof(kPngSig) || len > applePasteboard::kMaxPasteboardBytes)
    return false;
  if (memcmp(png, kPngSig, sizeof(kPngSig)) != 0)
    return false;
  if (!server.isApplePeer() || !appleChannel_.maySendAppleMessage())
    return false;

  appleSentPngFingerprint_ = applePasteboard::fingerprint(
    std::vector<uint8_t>(png, png + len));
  writer()->writeAppleMessage(applePasteboard::buildPasteboardPng(png, len));
  vlog.info("Apple 通道：已发送 pasteboard 图片 %u 字节", (unsigned)len);
  return true;
}

bool CConnection::sendAppleRtf(const uint8_t* rtf, uint32_t len)
{
  /* 不变量：只有 Apple 对端且通道 Active 才发私有 RTF 消息；
     RTF 字节必须以 "{\rtf1" 开头，否则拒绝（Mac 端解析器会丢弃）。 */
  if (rtf == nullptr || len < 6)
    return false;
  if (rtf[0] != '{' || rtf[1] != '\\' ||
      rtf[2] != 'r' || rtf[3] != 't' || rtf[4] != 'f')
    return false;
  if (len > applePasteboard::kMaxPasteboardBytes)
    return false;
  if (!server.isApplePeer() || !appleChannel_.maySendAppleMessage())
    return false;

  /* RTF 指纹独立于文本/图片（#48）：Mac 端把我们发的 RTF 再发回来时
     要判定为回环。用同一个指纹会跟文本指纹撞——文本和 RTF 长度不同
     但指纹相同就会误判回环，把真正的新内容也丢掉。 */
  appleSentRtfFingerprint_ = applePasteboard::fingerprint(
    std::vector<uint8_t>(rtf, rtf + len));
  writer()->writeAppleMessage(applePasteboard::buildPasteboardRtf(rtf, len));
  vlog.info("Apple 通道：已发送 pasteboard RTF %u 字节", (unsigned)len);
  return true;
}

void CConnection::sendKeyPress(int systemKeyCode,
                               uint32_t keyCode, uint32_t keySym)
{
  // 早些年，Windows 的键该映射到 X11 的哪个键，一直没个好共识。
  // 所以我们得帮点忙，把所有变体都映射到同一个键……
  switch (keySym) {
  case XK_Hyper_L:
    keySym = XK_Super_L;
    break;
  case XK_Hyper_R:
    keySym = XK_Super_R;
    break;
  // Shift-Tab 这些年来有好几个变体。
  // RFB 规定我们必须始终发普通的 tab。
  case XK_ISO_Left_Tab:
    keySym = XK_Tab;
    break;
  }

#ifdef __APPLE__
  // OS X 上的 Alt 行为更像其他系统上的 AltGr，为了让行为正常，
  // 我们应该按那种方式翻译再发给远端 VNC 服务端。但这样一来就
  // 没法把 Alt 当快捷键修饰键用了。照 RealVNC 的做法，劫持左边
  // 的 command 键当 Alt 的替代。
  switch (keySym) {
  case XK_Super_L:
    keySym = XK_Alt_L;
    break;
  case XK_Super_R:
    keySym = XK_Super_L;
    break;
  case XK_Alt_L:
    keySym = XK_Mode_switch;
    break;
  case XK_Alt_R:
    keySym = XK_ISO_Level3_Shift;
    break;
  }
#endif

  // 键盘这东西的机制决定了，我们没法保证松开时拿到的符号和按下
  // 时一样。但这破坏了 VNC 协议，所以得记牢每个键_码_按下时生成了
  // 哪个 keysym，松开时发同一个。
  downKeys[systemKeyCode].keyCode = keyCode;
  downKeys[systemKeyCode].keySym = keySym;

  vlog.debug("Key pressed: %d => 0x%02x / XK_%s (0x%04x)",
             systemKeyCode, keyCode, KeySymName(keySym), keySym);

  writer()->writeKeyEvent(keySym, keyCode, true);
}

void CConnection::sendKeyRelease(int systemKeyCode)
{
  DownMap::iterator iter;

  iter = downKeys.find(systemKeyCode);
  if (iter == downKeys.end()) {
  // 这种消息出现得挺频繁，所以除非把日志级别调高，就别刷屏了
    vlog.debug("Unexpected release of key code %d", systemKeyCode);
    return;
  }

  vlog.debug("Key released: %d => 0x%02x / XK_%s (0x%04x)",
             systemKeyCode, iter->second.keyCode,
             KeySymName(iter->second.keySym), iter->second.keySym);

  writer()->writeKeyEvent(iter->second.keySym,
                          iter->second.keyCode, false);

  downKeys.erase(iter);
}

void CConnection::releaseAllKeys()
{
  while (!downKeys.empty())
    sendKeyRelease(downKeys.begin()->first);
}

void CConnection::sendPointerEvent(const core::Point& pos,
                                   uint16_t buttonMask)
{
  writer()->writePointerEvent(pos, buttonMask);
}

void CConnection::refreshFramebuffer()
{
  forceNonincremental = true;

  // 没有持续更新的话，得保证同时只有一个更新在飞，所以刷新
  // 得等着
  if (continuousUpdates)
    requestNewUpdate();
}

void CConnection::requestScreenLayout(int width, int height,
                                      const ScreenSet& layout)
{
  vlog.debug("Requesting framebuffer resize from %dx%d to %dx%d",
             server.width(), server.height(), width, height);
  vlog.debug("%s", layout.print().c_str());

  writer()->writeSetDesktopSize(width, height, layout);
}

void CConnection::setPreferredEncoding(int encoding)
{
  if (preferredEncoding == encoding)
    return;

  preferredEncoding = encoding;
  encodingChange = true;
}

int CConnection::getPreferredEncoding()
{
  return preferredEncoding;
}

void CConnection::setCompressLevel(int level)
{
  if (compressLevel == level)
    return;

  compressLevel = level;
  encodingChange = true;
}

int CConnection::getCompressLevel()
{
  return compressLevel;
}

void CConnection::setQualityLevel(int level)
{
  if (qualityLevel == level)
    return;

  qualityLevel = level;
  encodingChange = true;
}

int CConnection::getQualityLevel()
{
  return qualityLevel;
}

void CConnection::setPF(const PixelFormat& pf)
{
  if (server.beforeVersion(3, 8)) {
  // TightVNC 1.2.9 的 Xvnc 会「异步」地发带光标的
  // FramebufferUpdate。如果这正好撞上像素格式切换，服务端会用
  // 旧格式编码光标，而客户端却按新格式去解，结果就是崩溃。
  // 所以对老服务端我们不允许自动切格式。
    return;
  }

  if (server.pf() == pf && !formatChange)
    return;

  nextPF = pf;
  formatChange = true;
}

bool CConnection::isSecure() const
{
  return csecurity ? csecurity->isSecure() : false;
}

// requestNewUpdate() 在把格式和编码都设好之后，向服务端请求一次更新。
void CConnection::requestNewUpdate()
{
  if (formatChange && !pendingPFChange) {
  // 拦一下错误的 requestNewUpdate 调用
    assert(!pendingUpdate || continuousUpdates);

  // 得保证在一个安全的时机切内部格式。用持续更新的话，我们临时
  // 关掉更新，等一条 EndOfContinuousUpdates 消息来确认什么时候切。
  // 用经典更新的话，这个函数被调之前刚收到一个更新，所以得先把它
  // 处理完才能切。

    pendingPFChange = true;
    pendingPF = nextPF;

    if (continuousUpdates)
      writer()->writeEnableContinuousUpdates(false, 0, 0, 0, 0);

    writer()->writeSetPixelFormat(pendingPF);

    if (continuousUpdates)
      writer()->writeEnableContinuousUpdates(true, 0, 0,
                                             server.width(),
                                             server.height());

    formatChange = false;
  }

  if (encodingChange) {
    updateEncodings();
    encodingChange = false;
  }

  if (forceNonincremental || !continuousUpdates) {
    pendingUpdate = true;
    writer()->writeFramebufferUpdateRequest({0, 0,
                                             server.width(),
                                             server.height()},
                                            !forceNonincremental);
    onFrameRequestSent();
  }

  forceNonincremental = false;
}

// 按支持的解码器来请求编码。假定编码号越大越值得要。

void CConnection::updateEncodings()
{
  std::list<uint32_t> encodings;

  /*
   * ⚠️ 这里的显式转换**保持原语义**（2026-12-24 修 /W4 警告）：
   *
   * pseudoEncodingXXX 是 `const int`，而且**大部分是负数**
   * （-240 / -239 / -316 …）。协议里伪编码就是用 32 位无符号传的
   * 补码表示，所以原来的隐式转换（int → uint32_t，模 2^32）
   * 是**有意为之**的行为——负数变 0xFFFFFF10 之类。
   *
   * 写成 (uint32_t) 是同一个模 2^32 转换，值完全一致。
   *
   * ⚠️ 不能改成不转换的版本，也不能改这些常量的类型：
   * 那会让服务端收到不同的编码号，编码协商直接坏掉。
   */
  if (supportsLocalCursor) {
    encodings.push_back((uint32_t)pseudoEncodingCursorWithAlpha);
    encodings.push_back((uint32_t)pseudoEncodingVMwareCursor);
    encodings.push_back((uint32_t)pseudoEncodingCursor);
    encodings.push_back((uint32_t)pseudoEncodingXCursor);
  }
  if (supportsCursorPosition) {
    encodings.push_back((uint32_t)pseudoEncodingVMwareCursorPosition);
  }
  if (supportsDesktopResize) {
    encodings.push_back((uint32_t)pseudoEncodingDesktopSize);
    encodings.push_back((uint32_t)pseudoEncodingExtendedDesktopSize);
  }
  if (supportsLEDState) {
    encodings.push_back((uint32_t)pseudoEncodingLEDState);
    encodings.push_back((uint32_t)pseudoEncodingVMwareLEDState);
  }
  if (supportsAudio)
    encodings.push_back((uint32_t)pseudoEncodingQEMUAudio);

  encodings.push_back((uint32_t)pseudoEncodingDesktopName);
  encodings.push_back((uint32_t)pseudoEncodingLastRect);
  encodings.push_back((uint32_t)pseudoEncodingExtendedClipboard);
  encodings.push_back((uint32_t)pseudoEncodingContinuousUpdates);
  encodings.push_back((uint32_t)pseudoEncodingFence);
  encodings.push_back((uint32_t)pseudoEncodingQEMUKeyEvent);
  encodings.push_back((uint32_t)pseudoEncodingExtendedMouseButtons);

  if (Decoder::supported(preferredEncoding)) {
    if (!noJpeg || preferredEncoding != encodingJPEG)
      encodings.push_back(preferredEncoding);
  }

  encodings.push_back(encodingCopyRect);

  for (int i = encodingMax; i >= 0; i--) {
    if ((i != preferredEncoding) && Decoder::supported(i)) {
      if (noJpeg && i == encodingJPEG)
        continue;
      encodings.push_back((uint32_t)i);
    }
  }

  if (compressLevel >= 0 && compressLevel <= 9)
      encodings.push_back((uint32_t)(pseudoEncodingCompressLevel0 + compressLevel));
// Tight JPEG 通过设置质量等级来启用
  if (!noJpeg) {
    if (qualityLevel >= 0 && qualityLevel <= 9)
      encodings.push_back((uint32_t)(pseudoEncodingQualityLevel0 + qualityLevel));
  }

  writer()->writeSetEncodings(encodings);
}
