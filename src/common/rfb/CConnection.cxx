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

#define XK_MISCELLANY
#define XK_XKB_KEYS
#include <rfb/keysymdef.h>

#include <rdr/InStream.h>
#include <rdr/OutStream.h>

using namespace rfb;

static core::LogWriter vlog("CConnection");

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
    diagClipboardNotifyCount(0), diagClipboardProvideCount(0),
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
  case RFBSTATE_NORMAL:           return reader_->readMsg();         break;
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
      os->writeU8(secType);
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

  bool ret = decoder.decodeRect(r, encoding, pb);
  decoder.flush();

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
  return decoder.decodeRect(r, encoding, framebuffer);
}

void CConnection::setColourMapEntries(int /*firstColour*/,
                                      int /*nColours*/,
                                      uint16_t* /*rgbs*/)
{
  vlog.error(_("来自服务器的 SetColourMapEntries 无效！"));
}

void CConnection::serverCutText(const char* str)
{
  hasLocalClipboard = false;

  serverClipboard = str;
  hasRemoteClipboard = true;

  ++diagServerCutTextCount;
  vlog.debug("剪贴板诊断: 收到传统 ServerCutText（%llu 字节，累计 %u 条）",
             (unsigned long long)strlen(str),
             diagServerCutTextCount.load(std::memory_order_relaxed));

  handleClipboardAnnounce(true);
}

void CConnection::setLEDState(unsigned int state)
{
  server.setLEDState(state);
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
  }

  forceNonincremental = false;
}

// 按支持的解码器来请求编码。假定编码号越大越值得要。

void CConnection::updateEncodings()
{
  std::list<uint32_t> encodings;

  if (supportsLocalCursor) {
    encodings.push_back(pseudoEncodingCursorWithAlpha);
    encodings.push_back(pseudoEncodingVMwareCursor);
    encodings.push_back(pseudoEncodingCursor);
    encodings.push_back(pseudoEncodingXCursor);
  }
  if (supportsCursorPosition) {
    encodings.push_back(pseudoEncodingVMwareCursorPosition);
  }
  if (supportsDesktopResize) {
    encodings.push_back(pseudoEncodingDesktopSize);
    encodings.push_back(pseudoEncodingExtendedDesktopSize);
  }
  if (supportsLEDState) {
    encodings.push_back(pseudoEncodingLEDState);
    encodings.push_back(pseudoEncodingVMwareLEDState);
  }
  if (supportsAudio)
    encodings.push_back(pseudoEncodingQEMUAudio);

  encodings.push_back(pseudoEncodingDesktopName);
  encodings.push_back(pseudoEncodingLastRect);
  encodings.push_back(pseudoEncodingExtendedClipboard);
  encodings.push_back(pseudoEncodingContinuousUpdates);
  encodings.push_back(pseudoEncodingFence);
  encodings.push_back(pseudoEncodingQEMUKeyEvent);
  encodings.push_back(pseudoEncodingExtendedMouseButtons);

  if (Decoder::supported(preferredEncoding)) {
    if (!noJpeg || preferredEncoding != encodingJPEG)
      encodings.push_back(preferredEncoding);
  }

  encodings.push_back(encodingCopyRect);

  for (int i = encodingMax; i >= 0; i--) {
    if ((i != preferredEncoding) && Decoder::supported(i)) {
      if (noJpeg && i == encodingJPEG)
        continue;
      encodings.push_back(i);
    }
  }

  if (compressLevel >= 0 && compressLevel <= 9)
      encodings.push_back(pseudoEncodingCompressLevel0 + compressLevel);
// Tight JPEG 通过设置质量等级来启用
  if (!noJpeg) {
    if (qualityLevel >= 0 && qualityLevel <= 9)
      encodings.push_back(pseudoEncodingQualityLevel0 + qualityLevel);
  }

  writer()->writeSetEncodings(encodings);
}
