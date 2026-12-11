/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2009-2019 Pierre Ossman for Cendio AB
 * Copyright 2018 Peter Astrand for Cendio AB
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

#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>
#include <core/time.h>

#include <rdr/FdInStream.h>
#include <rdr/FdOutStream.h>

#include <network/TcpSocket.h>

#include <rfb/ComparingUpdateTracker.h>
#include <rfb/Encoder.h>
#include <rfb/Exception.h>
#include <rfb/KeyRemapper.h>
#include <rfb/KeysymStr.h>
#include <rfb/Security.h>
#include <rfb/ServerCore.h>
#include <rfb/SMsgWriter.h>
#include <rfb/VNCServerST.h>
#include <rfb/VNCSConnectionST.h>
#include <rfb/encodings.h>
#include <rfb/screenTypes.h>
#include <rfb/fenceTypes.h>
#include <rfb/ledStates.h>
#define XK_LATIN1
#define XK_MISCELLANY
#define XK_XKB_KEYS
#include <rfb/keysymdef.h>

using namespace rfb;

static core::LogWriter vlog("VNCSConnST");

static Cursor emptyCursor(0, 0, {0, 0}, nullptr);

VNCSConnectionST::VNCSConnectionST(VNCServerST* server_, network::Socket *s,
                                   bool reverse, AccessRights ar)
  : SConnection(s, ar),
    reverseConnection(reverse),
    inProcessMessages(false),
    pendingSyncFence(false), syncFence(false), fenceFlags(0),
    fenceDataLen(0), fenceData(nullptr), congestionTimer(this),
    losslessTimer(this), server(server_),
    updateRenderedCursor(false), removeRenderedCursor(false),
    continuousUpdates(false), encodeManager(this), idleTimer(this),
    pointerEventTime(0), clientHasCursor(false)
{
}


VNCSConnectionST::~VNCSConnectionST()
{
  // 走到这里说明 VNCServerST 正在删掉我们！
  if (!closeReason.empty())
    vlog.info(_("Closing %s: %s"), getPeerEndpoint(),
              closeReason.c_str());

  // 释放客户端还按着的所有按键
  while (!pressedKeys.empty()) {
    uint32_t keysym, keycode;

    keysym = pressedKeys.begin()->second;
    keycode = pressedKeys.begin()->first;
    pressedKeys.erase(pressedKeys.begin());

    vlog.debug("Releasing key 0x%04x / XK_%s (0x%04x) on client disconnect",
               keycode, KeySymName(keysym), keysym);
    server->keyEvent(keysym, keycode, false);
  }

  delete [] fenceData;
}


// SConnection 的方法

bool VNCSConnectionST::accessCheck(AccessRights ar) const
{
  // 反向连接由用户主动发起，因此隐式允许绕过查询
  if (reverseConnection)
    ar &= ~AccessNoQuery;

  return SConnection::accessCheck(ar);
}

void VNCSConnectionST::close(const char* reason)
{
  // 只关掉 socket 并把状态标成正在关闭。稍后调用方会调
  // VNCServerST 的 removeSocket() 方法，那时我们才被删掉。
  SConnection::close(reason);

  // 记录关闭原因
  if (closeReason.empty())
    closeReason = reason;
  else
    vlog.debug("Second close: %s (%s)", getPeerEndpoint(), reason);
}


// 由 VNCServerST 调用的方法

bool VNCSConnectionST::init()
{
  try {
    initialiseProtocol();
  } catch (std::exception& e) {
    close(e.what());
    return false;
  }
  return true;
}


void VNCSConnectionST::processSocketReadEvent()
{
  // 是不是正在把剩下的入站数据刷完？
  if (state() == RFBSTATE_CLOSING) {
    assert(getSock()->isShutdownWrite());

    // 读完之后本来不该再被调用，但这里放宽一点
    if (getSock()->isShutdownRead())
      return;

    // 优雅关闭：等对端先关它那一头
    while (true) {
      try {
        getInStream()->skip(getInStream()->avail());
        if (!getInStream()->hasData(1))
          break;
      } catch (std::exception&) {
        // 优雅关闭和连接重置都按这里处理
        getSock()->shutdownRead();
        break;
      }
    }

    return;
  }

  try {
    inProcessMessages = true;

    // 让底层传输层把多个小响应攒成大包再发。
    getOutStream()->cork(true);

    while (true) {
      if (pendingSyncFence)
        syncFence = true;

      if (!processMsg())
        break;

      if (syncFence) {
        writer()->writeFence(fenceFlags, fenceDataLen, fenceData);
        syncFence = false;
        pendingSyncFence = false;
      }
    }

    // 全部刷出去，免得之后空闲下来还有残留。
    getOutStream()->cork(false);

    inProcessMessages = false;

    // 如果有需要发更新，就在这里发。拖到现在才发是为了合并多个响应，
    // 同时让键盘、鼠标这类用户操作优先。
    writeFramebufferUpdate();
  } catch (rdr::end_of_stream&) {
    close(_("Clean disconnection"));
  } catch (std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::processSocketWriteEvent()
{
  if (state() == RFBSTATE_CLOSING) return;
  try {
    getSock()->outStream().flush();
    // 刷 socket 可能会放行之前因拥塞而延迟的更新。
    if (!getSock()->outStream().hasBufferedData())
      writeFramebufferUpdate();
  } catch (std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::pixelBufferChange()
{
  try {
    if (state() != RFBSTATE_NORMAL)
      return;
    if (client.width() && client.height() &&
        (server->getPixelBuffer()->width() != client.width() ||
         server->getPixelBuffer()->height() != client.height()))
    {
      // 下一次更新需要裁到新尺寸，变大的部分也要补上。要做到精确的话，
      // 得像下面注释掉的代码那样写；目前直接整块按新尺寸更新。不过
      // damagedCursorRegion 必须裁掉，因为 writeFramebufferUpdate() 里
      // 它可能会被并进更新。

      //updates.intersect(server->pb->getRect());
      //
      //if (server->pb->width() > client.width())
      //  updates.add_changed({client.width(), 0, server->pb->width(),
      //                       server->pb->height()});
      //if (server->pb->height() > client.height())
      //  updates.add_changed({0, client.height(), client.width(),
      //                       server->pb->height()});

      damagedCursorRegion.assign_intersect(server->getPixelBuffer()->getRect());

      client.setDimensions(server->getPixelBuffer()->width(),
                           server->getPixelBuffer()->height(),
                           server->getScreenLayout());
      if (state() == RFBSTATE_NORMAL) {
        if (!client.supportsDesktopSize()) {
          close(_("Client does not support resizing the desktop"));
          return;
        }
        writer()->writeDesktopSize(reasonServer);
      }

      // 丢掉已经跑到帧缓冲外面的有损跟踪记录
      encodeManager.pruneLosslessRefresh(server->getPixelBuffer()->getRect());
    }
    // 暂时直接整屏更新——懒得算到底哪块变了。
    updates.clear();
    updates.add_changed(server->getPixelBuffer()->getRect());
    writeFramebufferUpdate();
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::writeFramebufferUpdateOrClose()
{
  try {
    writeFramebufferUpdate();
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::screenLayoutChangeOrClose(uint16_t reason)
{
  try {
    screenLayoutChange(reason);
    writeFramebufferUpdate();
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::bellOrClose()
{
  try {
    if (state() == RFBSTATE_NORMAL) writer()->writeBell();
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::setDesktopNameOrClose(const char *name)
{
  try {
    setDesktopName(name);
    writeFramebufferUpdate();
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::setCursorOrClose()
{
  try {
    setCursor();
    writeFramebufferUpdate();
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::setLEDStateOrClose(unsigned int state)
{
  try {
    setLEDState(state);
    writeFramebufferUpdate();
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::requestClipboardOrClose()
{
  try {
    if (state() != RFBSTATE_NORMAL) return;
    requestClipboard();
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::announceClipboardOrClose(bool available)
{
  try {
    if (state() != RFBSTATE_NORMAL) return;
    announceClipboard(available);
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::sendClipboardDataOrClose(const char* data)
{
  try {
    if (state() != RFBSTATE_NORMAL) return;
    sendClipboardData(data);
  } catch(std::exception& e) {
    close(e.what());
  }
}

void VNCSConnectionST::desktopReadyOrClose()
{
  try {
    if (state() != RFBSTATE_CLIENT_READY) return;
    desktopReady();
  } catch(std::exception& e) {
    close(e.what());
  }
}

bool VNCSConnectionST::getComparerState()
{
  // 压缩级别低说明客户端宁可多耗 CPU 也要省带宽，因此关掉
  // 对比式更新跟踪器。
  return (client.compressLevel == -1) || (client.compressLevel > 1);
}


// 服务端渲染的光标形状或位置变化时会调 renderedCursorChange()。
// 它保证下一次更新清掉旧光标，必要时再画上新光标。

void VNCSConnectionST::renderedCursorChange()
{
  if (state() != RFBSTATE_NORMAL) return;
  // 是不是在客户端光标和服务端光标之间切换？
  if (clientHasCursor == needRenderedCursor())
    setCursorOrClose();
  bool hasRenderedCursor = !damagedCursorRegion.is_empty();
  if (hasRenderedCursor)
    removeRenderedCursor = true;
  if (needRenderedCursor()) {
    updateRenderedCursor = true;
    writeFramebufferUpdateOrClose();
  }
}

// 服务端把光标挪了位置会调 cursorPositionChange()。若客户端支持
// 接收这类通知，就安排把新光标位置发给它。

void VNCSConnectionST::cursorPositionChange()
{
  setCursorPos();
}

// 若该客户端需要服务端渲染的光标，needRenderedCursor() 返回 true。
// 原因可能是它不支持本地光标，或者当前光标位置不是这个客户端设的。
// 麻烦的是我们没法确知光标位置到底是不是这个客户端设的。只能靠猜：
// 当前光标位置和该客户端最近一次指针事件相同时，或者距它上次指针
// 事件的时间极短（一秒以内）时，就认为是它设的。
// [ 理想情况下这里该做更精细的计时并把时间做成可配置，
//   不过我觉得没那么重要。 ]

bool VNCSConnectionST::needRenderedCursor()
{
  if (state() != RFBSTATE_NORMAL)
    return false;

  if (!client.supportsLocalCursor())
    return true;
  if ((server->getCursorPos() != pointerEventPos) &&
      (time(nullptr) - pointerEventTime) > 0)
    return true;

  return false;
}

void VNCSConnectionST::desktopReady()
{
  if (state() != RFBSTATE_CLIENT_READY)
    return;

  // - 把连接参数设好
  client.setDimensions(server->getPixelBuffer()->width(),
                       server->getPixelBuffer()->height(),
                       server->getScreenLayout());
  client.setName(server->getName());
  client.setLEDState(server->getLEDState());
  
  // - 设置默认像素格式
  client.setPF(server->getPixelBuffer()->getPF());
  char buffer[256];
  client.pf().print(buffer, 256);
  vlog.info(_("Server default pixel format: %s"), buffer);

  // - 把整块显示区标成"脏"
  updates.add_changed(server->getPixelBuffer()->getRect());

  SConnection::desktopReady();
}


void VNCSConnectionST::approveConnectionOrClose(bool accept,
                                                const char* reason)
{
  try {
    approveConnection(accept, reason);
  } catch (std::exception& e) {
    close(e.what());
  }
}



// -=- 来自 SConnection 的回调

void VNCSConnectionST::authSuccess()
{
  if (rfb::Server::idleTimeout)
    idleTimer.start(core::secsToMillis(rfb::Server::idleTimeout));
}

void VNCSConnectionST::queryConnection()
{
  server->queryConnection(this);
}

void VNCSConnectionST::clientReady(bool shared)
{
  if (rfb::Server::idleTimeout)
    idleTimer.start(core::secsToMillis(rfb::Server::idleTimeout));

  if (rfb::Server::alwaysShared || reverseConnection) shared = true;
  if (!accessCheck(AccessNonShared)) shared = true;
  if (rfb::Server::neverShared) shared = false;
  server->clientReady(this, shared);

  if (server->isDesktopReady())
    desktopReady();
}

void VNCSConnectionST::setPixelFormat(const PixelFormat& pf)
{
  SConnection::setPixelFormat(pf);
  char buffer[256];
  pf.print(buffer, 256);
  vlog.info(_("Client pixel format: %s"), buffer);
  setCursor();
  encodeManager.forceRefresh(server->getPixelBuffer()->getRect());
}

void VNCSConnectionST::pointerEvent(const core::Point& pos,
                                    uint16_t buttonMask)
{
  if (rfb::Server::idleTimeout)
    idleTimer.start(core::secsToMillis(rfb::Server::idleTimeout));
  pointerEventTime = time(nullptr);
  if (!accessCheck(AccessPtrEvents)) return;
  pointerEventPos = pos;
  server->pointerEvent(this, pointerEventPos, buttonMask);
}


class VNCSConnectionSTShiftPresser {
public:
  VNCSConnectionSTShiftPresser(VNCServerST* server_)
    : server(server_), pressed(false) {}
  ~VNCSConnectionSTShiftPresser() {
    if (pressed) {
      vlog.debug("Releasing fake Shift_L");
      server->keyEvent(XK_Shift_L, 0x2a, false);
    }
  }
  void press() {
    vlog.debug("Pressing fake Shift_L");
    server->keyEvent(XK_Shift_L, 0x2a, true);
    pressed = true;
  }
  VNCServerST* server;
  bool pressed;
};

// keyEvent() - 把按下的键记进 pressedKeys。允许重复的按下事件
// （自动重复），但抬起事件只认一次。
void VNCSConnectionST::keyEvent(uint32_t keysym, uint32_t keycode, bool down) {
  uint32_t lookup;

  if (rfb::Server::idleTimeout)
    idleTimer.start(core::secsToMillis(rfb::Server::idleTimeout));
  if (!accessCheck(AccessKeyEvents)) return;
  // TODO: 这个检查其实不是必需的，但没有它会打出大量
  //       让人摸不着头脑的调试日志
  if (!rfb::Server::acceptKeyEvents) return;

  if (down)
    vlog.debug("Key pressed: 0x%04x / XK_%s (0x%04x)",
               keycode, KeySymName(keysym), keysym);
  else
    vlog.debug("Key released: 0x%04x / XK_%s (0x%04x)",
               keycode, KeySymName(keysym), keysym);

  // 不知道服务端状态时，别碰锁定键
  if ((server->getLEDState() == ledUnknown) &&
      ((keysym == XK_Caps_Lock) ||
       (keysym == XK_Num_Lock))) {
    vlog.debug("Ignoring lock key (e.g. caps lock)");
    return;
  }

  // 锁定键的启发式判断
  // （只对不支持 LED 状态扩展的客户端做）
  if (!client.supportsLEDState()) {
    if (down && (server->getLEDState() != ledUnknown)) {
      // CapsLock 同步启发式
      // （前提是 CapsLock、Shift 键和普通字符之间是标准交互）
      if (((keysym >= XK_A) && (keysym <= XK_Z)) ||
          ((keysym >= XK_a) && (keysym <= XK_z))) {
        bool uppercase, shift, lock;

        uppercase = (keysym >= XK_A) && (keysym <= XK_Z);
        shift = isShiftPressed();
        lock = server->getLEDState() & ledCapsLock;

        if (lock == (uppercase == shift)) {
          vlog.debug("Inserting fake CapsLock to get in sync with client");
          server->keyEvent(XK_Caps_Lock, 0x3a, true);
          server->keyEvent(XK_Caps_Lock, 0x3a, false);
        }
      }

      // NumLock 同步启发式
      // （这个更保守，因为 Unix、Windows 和 macOS 之间行为有差异）
      if (((keysym >= XK_KP_Home) && (keysym <= XK_KP_Delete)) ||
          ((keysym >= XK_KP_0) && (keysym <= XK_KP_9)) ||
          (keysym == XK_KP_Separator) || (keysym == XK_KP_Decimal)) {
        bool number, shift, lock;

        number = ((keysym >= XK_KP_0) && (keysym <= XK_KP_9)) ||
                  (keysym == XK_KP_Separator) || (keysym == XK_KP_Decimal);
        shift = isShiftPressed();
        lock = server->getLEDState() & ledNumLock;

        if (shift) {
          // 我们不知道 Shift 被按下时 NumLock 该是什么状态，
          // 可能是下面这几种情况：
          //
          // a) Unix 客户端：Shift 会反转 NumLock
          //
          // b) Windows 客户端：Shift 只是取消 NumLock
          //
          // c) macOS 客户端：Shift 没有任何作用
          //
        } else if (lock == (number == shift)) {
          vlog.debug("Inserting fake NumLock to get in sync with client");
          server->keyEvent(XK_Num_Lock, 0x45, true);
          server->keyEvent(XK_Num_Lock, 0x45, false);
        }
      }
    }
  }

  // 把 ISO_Left_Tab 转成带 Shift 的 Tab。
  VNCSConnectionSTShiftPresser shiftPresser(server);
  if (keysym == XK_ISO_Left_Tab) {
    if (!isShiftPressed())
      shiftPresser.press();
    keysym = XK_Tab;
  }

  // 得能跟踪按键，所以没给 keycode 时造一个假索引
  if (keycode == 0)
    lookup = 0x80000000 | keysym;
  else
    lookup = keycode;

  // 已经按下的键强制沿用同一个 keysym，免得状态错乱
  if (pressedKeys.find(lookup) != pressedKeys.end())
    keysym = pressedKeys[lookup];

  if (down) {
    pressedKeys[lookup] = keysym;
  } else {
    if (!pressedKeys.erase(lookup))
      return;
  }

  server->keyEvent(keysym, keycode, down);
}

void VNCSConnectionST::framebufferUpdateRequest(const core::Rect& r,
                                                bool incremental)
{
  core::Rect safeRect;

  if (!accessCheck(AccessView)) return;

  SConnection::framebufferUpdateRequest(r, incremental);

  // 检查客户端是不是在发垃圾请求
  if (!r.enclosed_by({0, 0, client.width(), client.height()})) {
    vlog.error(_("Update request %dx%d at %d,%d exceeds "
                 "framebuffer %dx%d"),
               r.width(), r.height(), r.tl.x, r.tl.y,
               client.width(), client.height());
    safeRect = r.intersect({0, 0, client.width(), client.height()});
  } else {
    safeRect = r;
  }

  // 只更新请求的区域。
  // 帧缓冲更新稍后再发，见 processMessages()。
  core::Region reqRgn(safeRect);
  if (!incremental || !continuousUpdates)
    requested.assign_union(reqRgn);

  if (!incremental) {
    // 非增量更新——就当成请求的区域已经变了
    updates.add_changed(reqRgn);

    // 顺便把屏幕布局发给客户端（跟帧缓冲尺寸不一样，
    // 客户端在初始化阶段拿不到这个）
    if (client.supportsEncoding(pseudoEncodingExtendedDesktopSize))
      writer()->writeDesktopSize(reasonServer);

    // 我们不发 DesktopSize，因为它只含帧缓冲尺寸（客户端早该知道了），
    // 而且有些客户端处理不了多余的 DesktopSize 事件。
  }
}

void VNCSConnectionST::setDesktopSize(int fb_width, int fb_height,
                                      const ScreenSet& layout)
{
  unsigned int result;

  vlog.debug("Got request for framebuffer resize to %dx%d",
             fb_width, fb_height);
  vlog.debug("%s", layout.print().c_str());

  if (!accessCheck(AccessSetDesktopSize)) {
    vlog.debug("Rejecting unauthorized framebuffer resize request");
    result = resultProhibited;
  } else {
    result = server->setDesktopSize(this, fb_width, fb_height, layout);
  }

  writer()->writeDesktopSize(reasonClient, result);
}

void VNCSConnectionST::fence(uint32_t flags, unsigned len, const uint8_t data[])
{
  uint8_t type;

  if (flags & fenceFlagRequest) {
    if (flags & fenceFlagSyncNext) {
      pendingSyncFence = true;

      fenceFlags = flags & (fenceFlagBlockBefore | fenceFlagBlockAfter | fenceFlagSyncNext);
      fenceDataLen = len;
      delete [] fenceData;
      fenceData = nullptr;
      if (len > 0) {
        fenceData = new uint8_t[len];
        memcpy(fenceData, data, len);
      }

      return;
    }

    // 所有东西都是同步处理的，所以这些模式天然就满足了
    flags = flags & (fenceFlagBlockBefore | fenceFlagBlockAfter);

    writer()->writeFence(flags, len, data);
    return;
  }

  if (len < 1) {
    vlog.error(_("Fence response of unexpected size received"));
    return;
  }

  type = data[0];

  switch (type) {
  case 0:
    // 开场的占位 fence
    break;
  case 1:
    congestion.gotPong();
    break;
  default:
    vlog.error(_("Fence response of unexpected type received"));
  }
}

void VNCSConnectionST::enableContinuousUpdates(bool enable,
                                               int x, int y, int w, int h)
{
  core::Rect rect;

  if (!accessCheck(AccessView))
    return;

  if (!client.supportsFence() || !client.supportsContinuousUpdates())
    throw protocol_error(
      _("Client tried to enable continuous updates when not allowed"));

  continuousUpdates = enable;

  rect.setXYWH(x, y, w, h);
  cuRegion.reset(rect);

  if (enable) {
    requested.clear();
  } else {
    writer()->writeEndOfContinuousUpdates();
  }
}

void VNCSConnectionST::handleClipboardRequest()
{
  server->handleClipboardRequest(this);
}

void VNCSConnectionST::handleClipboardAnnounce(bool available)
{
  server->handleClipboardAnnounce(this, available);
}

void VNCSConnectionST::handleClipboardData(const char* data)
{
  server->handleClipboardData(this, data);
}

// 每当 client.supportsLocalCursor() 的状态变化时调
// supportsLocalCursor()。如果客户端现在支持本地光标了，我们要确保
// 老的「服务端渲染光标」被清理干净，并把光标发给客户端。

void VNCSConnectionST::supportsLocalCursor()
{
  bool hasRenderedCursor = !damagedCursorRegion.is_empty();
  if (hasRenderedCursor && !needRenderedCursor())
    removeRenderedCursor = true;
  setCursor();
}

void VNCSConnectionST::supportsFence()
{
  uint8_t type = 0;
  writer()->writeFence(fenceFlagRequest, sizeof(type), &type);
}

void VNCSConnectionST::supportsContinuousUpdates()
{
  // 如果没法用 fence 监控缓冲用量，我们就不肯用持续更新
  if (!client.supportsFence())
    return;

  writer()->writeEndOfContinuousUpdates();
}

void VNCSConnectionST::supportsLEDState()
{
  if (client.ledState() == ledUnknown)
    return;

  writer()->writeLEDState();
}

void VNCSConnectionST::handleTimeout(core::Timer* t)
{
  try {
    if ((t == &congestionTimer) ||
        (t == &losslessTimer))
      writeFramebufferUpdate();
  } catch (std::exception& e) {
    close(e.what());
  }

  if (t == &idleTimer)
    close(_("Idle for too long"));
}

bool VNCSConnectionST::isShiftPressed()
{
    std::map<uint32_t, uint32_t>::const_iterator iter;

    for (iter = pressedKeys.begin(); iter != pressedKeys.end(); ++iter) {
      if (iter->second == XK_Shift_L)
        return true;
      if (iter->second == XK_Shift_R)
        return true;
    }

  return false;
}

void VNCSConnectionST::writeRTTPing()
{
  uint8_t type;

  if (!client.supportsFence())
    return;

  congestion.updatePosition(getSock()->outStream().length());

  // 得确保拿到响应的时候，之前的更新都已经处理完了。这样我们才能
  // 可靠地对「客户端过载」和「网络过载」做限流。
  type = 1;
  writer()->writeFence(fenceFlagRequest | fenceFlagBlockBefore,
                       sizeof(type), &type);

  congestion.sentPing();
}

bool VNCSConnectionST::isCongested()
{
  int eta;

  congestionTimer.stop();

  // 还有东西卡在发送缓冲里？
  getSock()->outStream().flush();
  congestion.debugTrace("congestion-trace.csv", getSock()->getFd());
  if (getSock()->outStream().hasBufferedData())
    return true;

  if (!client.supportsFence())
    return false;

  congestion.updatePosition(getSock()->outStream().length());
  if (!congestion.isCongested())
    return false;

  eta = congestion.getUncongestedETA();
  if (eta >= 0)
    congestionTimer.start(eta);

  return true;
}


void VNCSConnectionST::writeFramebufferUpdate()
{
  congestion.updatePosition(getSock()->outStream().length());

  // 我们正在处理一条需要同步的命令。这时候让更新溜出去可能破坏
  // 这个同步。
  if (syncFence)
    return;

  // 我们尽量把响应攒起来发，所以还有进来的消息时就先别发出去。
  // 等闲下来了 processMessages() 会再给我们一次机会。
  if (inProcessMessages)
    return;

  if (state() != RFBSTATE_NORMAL)
    return;
  if (requested.is_empty() && !continuousUpdates)
    return;

  // 检查链路上是不是真有空位，堵住的话过一会儿再试
  if (isCongested())
    return;

  // 一次更新常常由很多小写入组成，而在持续更新模式下，更新前后
  // 还会各带一条小 fence 消息。得把这些攒起来发，
  // 得把这些攒起来发，免得堵死 TCP 的拥塞窗口。
  // window.
  getOutStream()->cork(true);

  // 先处理那些不含帧缓冲数据变更的更新
  // changes.
  writeNoDataUpdate();

  // 再发真实数据（发得出来的话）
  writeDataUpdate();

  getOutStream()->cork(false);

  congestion.updatePosition(getSock()->outStream().length());
}

void VNCSConnectionST::writeNoDataUpdate()
{
  if (!writer()->needNoDataUpdate())
    return;

  writer()->writeNoDataUpdate();

  // 确保下次请求之前不再发任何数据更新
  requested.clear();
}

void VNCSConnectionST::writeDataUpdate()
{
  core::Region req;
  UpdateInfo ui;
  bool needNewUpdateInfo;
  const RenderedCursor *cursor;

  // 看看客户端请求了什么（如果有的话）
  if (continuousUpdates)
    req = cuRegion.union_(requested);
  else
    req = requested;

  if (req.is_empty())
    return;

  // 取出更新列表。在把数据导出到 `ui' 对象之前，
  // getUpdateInfo() 会把 `updates' 对象规整一下，让它的
  // `changed' 和 `copied' 两个区域互不相交。
  updates.getUpdateInfo(&ui, req);
  needNewUpdateInfo = false;

  // 如果渲染光标的原位置和拷贝源重叠，那拷贝发生时目标里那个
  // 矩形就错了，所以把它加进「已变更」区域。

  if (!ui.copied.is_empty() && !damagedCursorRegion.is_empty()) {
    core::Region bogusCopiedCursor;

    bogusCopiedCursor = damagedCursorRegion;
    bogusCopiedCursor.translate(ui.copy_delta);
    bogusCopiedCursor.assign_intersect(server->getPixelBuffer()->getRect());
    if (!ui.copied.intersect(bogusCopiedCursor).is_empty()) {
      updates.add_changed(bogusCopiedCursor);
      needNewUpdateInfo = true;
    }
  }

  // 需要清掉旧的渲染光标时，直接把这个区域加进「已变更」区域

  if (removeRenderedCursor) {
    updates.add_changed(damagedCursorRegion);
    needNewUpdateInfo = true;
    damagedCursorRegion.clear();
    removeRenderedCursor = false;
  }

  // 需要整个光标都更新的话，就确保它的整块区域都标记为已变更

  if (updateRenderedCursor) {
    updates.add_changed(server->getRenderedCursor()->getEffectiveRect());
    needNewUpdateInfo = true;
    updateRenderedCursor = false;
  }

  // `updates' 对象可能已经变了，确保我们手里的更新信息是有效的

  if (needNewUpdateInfo)
    updates.getUpdateInfo(&ui, req);

  // 有排队的更新时，我们不能安全地发更新——否则屏幕可能只更新一半
  if (!server->getPendingRegion().is_empty()) {
    req.clear();
    ui.changed.clear();
    ui.copied.clear();
  }

  // 客户端需要服务端渲染的光标吗？

  cursor = nullptr;
  if (needRenderedCursor()) {
    core::Rect renderedCursorRect;

    cursor = server->getRenderedCursor();
    renderedCursorRect = cursor->getEffectiveRect();

  // 检查一下别把光标区域拷过去；真发生了就得当成「已变更」，
  // 这样才能重画它
    if (!ui.copied.intersect(renderedCursorRect).is_empty()) {
      ui.changed.assign_union(ui.copied.intersect(renderedCursorRect));
      ui.copied.assign_subtract(renderedCursorRect);
    }

  // 记下我们把光标画到哪儿了
    damagedCursorRegion.assign_union(ui.changed.intersect(renderedCursorRect));
  }

  // 没有普通更新的话，就试试无损刷新
  if (ui.is_empty() && !writer()->needFakeUpdate()) {
    writeLosslessRefresh();
    return;
  }

  // 有东西要发，那就动手

  writeRTTPing();

  encodeManager.writeUpdate(ui, server->getPixelBuffer(), cursor);

  writeRTTPing();

  // 请求可能只针对屏幕的一部分，所以不能直接把整个更新跟踪器清空
  updates.subtract(req);

  requested.clear();
}

void VNCSConnectionST::writeLosslessRefresh()
{
  core::Region req, pending;
  const RenderedCursor *cursor;

  int nextRefresh, nextUpdate;
  size_t bandwidth, maxUpdateSize;

  if (continuousUpdates)
    req = cuRegion.union_(requested);
  else
    req = requested;

  // 有排队的更新时，我们不能安全地发更新——否则屏幕可能只更新一半。
  // 不过无损刷新还是可能发得出去的
  pending = server->getPendingRegion();
  if (!pending.is_empty()) {
    UpdateInfo ui;

  // 别碰服务端核心里挂起的更新
    req.assign_subtract(pending);

  // 也别碰只属于这个连接的挂起更新
    updates.getUpdateInfo(&ui, req);
    req.assign_subtract(ui.changed);
    req.assign_subtract(ui.copied);
  }

  // 有能刷新的有损区域吗？
  if (!encodeManager.needsLosslessRefresh(req))
    return;

  // 立刻发？还是等等？
  nextRefresh = encodeManager.getNextLosslessRefresh(req);
  if (nextRefresh > 0) {
    losslessTimer.start(nextRefresh);
    return;
  }

  // 如果光标和某个要重画的区域重叠，先把光标准备好
  // refreshed
  cursor = nullptr;
  if (needRenderedCursor())
    cursor = server->getRenderedCursor();

  // FIXME: 不用持续更新的话，客户端请求可能比 frameRate 还慢，
  //        那这里其实可以给更大的更新块
  nextUpdate = server->msToNextUpdate();

  // 快要发真实更新了就别折腾了
  if (nextUpdate == 0)
    return;

  // FIXME: 没有拥塞控制时的带宽估算
  bandwidth = congestion.getBandwidth();

  // FIXME: 最大 CPU 吞吐量写死了
  if (bandwidth > 5000000)
    bandwidth = 5000000;

  maxUpdateSize = bandwidth * nextUpdate / 1000;

  writeRTTPing();

  encodeManager.writeLosslessRefresh(req, server->getPixelBuffer(),
                                     cursor, maxUpdateSize);

  writeRTTPing();

  requested.clear();
}


void VNCSConnectionST::screenLayoutChange(uint16_t reason)
{
  if (state() != RFBSTATE_NORMAL)
    return;

  client.setDimensions(client.width(), client.height(),
                       server->getScreenLayout());

  writer()->writeDesktopSize(reason);
}


// 光标形状或像素格式一变就调 setCursor()。如果客户端支持本地光标，
// 它会安排把光标发给客户端。

void VNCSConnectionST::setCursor()
{
  if (state() != RFBSTATE_NORMAL)
    return;

  // 得把客户端的光标抹掉，否则会同时出现两个
  if (needRenderedCursor()) {
    client.setCursor(emptyCursor);
    clientHasCursor = false;
  } else {
    client.setCursor(*server->getCursor());
    clientHasCursor = true;
  }

  if (client.supportsLocalCursor())
    writer()->writeCursor();
}

// 服务端改了光标位置就调 setCursorPos()。如果客户端支持被告知这些
// 变化，它会安排把新的光标位置发给客户端。

void VNCSConnectionST::setCursorPos()
{
  if (state() != RFBSTATE_NORMAL)
    return;

  if (client.supportsCursorPosition()) {
    client.setCursorPos(server->getCursorPos());
    writer()->writeCursorPos();
  }
}

void VNCSConnectionST::setDesktopName(const char *name)
{
  client.setName(name);

  if (state() != RFBSTATE_NORMAL)
    return;

  if (client.supportsEncoding(pseudoEncodingDesktopName))
    writer()->writeSetDesktopName();
}

void VNCSConnectionST::setLEDState(unsigned int ledstate)
{
  if (state() != RFBSTATE_NORMAL)
    return;

  client.setLEDState(ledstate);

  if (client.supportsLEDState())
    writer()->writeLEDState();
}
