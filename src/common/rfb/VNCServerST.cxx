/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2009-2024 Pierre Ossman for Cendio AB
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

// -=- 单线程 VNC 服务端实现


// 关于套接字是怎么关掉的：
//
// 给客户端关套接字这事不简单，因为调用 VNCServerST 的代码必须明确
// 知道所有套接字（这样它才能正确地阻塞等待）。但 VNCServerST 可能
// 出于各种原因、从各种入口点想关掉客户端。最简单的场景是：对某个
// 客户端调了 processSocketEvent()，而远端已经把套接字关了。更复杂的
// 场景是：刚发来 ClientInit、shared 标志为 false 的客户端触发了
// processSocketEvent()——这时我们要把所有其他客户端都关掉。还有一个
// 断客户端的原因：调用 setPixelBuffer() 之后桌面尺寸变了。
//
// 套接字的创建和删除完全由调用方负责。VNCServerST 想关掉与某个
// 客户端的连接时，会调 VNCSConnectionST 的 close()，后者再对套接字
// 调 shutdown()。最终调用方会察觉到套接字已关闭，然后调
// removeSocket()，这样我们才能删掉 VNCSConnectionST。注意：在
// removeSocket() 被调用之前，调用方绝不能删除套接字。
//
// 一个小麻烦是：被拉黑的主机我们不会为它分配 VNCSConnectionST 对象
// （因为想尽量少占资源来处理这种连接）。为了正确实现
// getSockets 函数，我们必须单独维护一个 closingSockets 列表，
// 否则被拉黑的连接可能会被「忘掉」。


#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <assert.h>
#include <stdlib.h>

#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/time.h>

#include <rdr/FdOutStream.h>

#include <network/Socket.h>

#include <rfb/ComparingUpdateTracker.h>
#include <rfb/KeyRemapper.h>
#include <rfb/KeysymStr.h>
#include <rfb/SDesktop.h>
#include <rfb/Security.h>
#include <rfb/ServerCore.h>
#include <rfb/VNCServerST.h>
#include <rfb/VNCSConnectionST.h>
#include <rfb/ledStates.h>

// 限制未认证客户端的数量，以减轻拒绝服务攻击的影响
static const size_t MAX_UNAUTH_CLIENTS = 40;

using namespace rfb;

static core::LogWriter slog("VNCServerST");
static core::LogWriter connectionsLog("Connections");

//
// -=- VNCServerST 实现
//

// -=- 构造函数/析构函数

VNCServerST::VNCServerST(const char* name_, SDesktop* desktop_)
  : desktop(desktop_), desktopStarted(false),
    desktopStarting(false), blockCounter(0), pb(nullptr),
    ledState(ledUnknown), name(name_), pointerClient(nullptr),
    clipboardClient(nullptr), pointerClientTime(0),
    comparer(nullptr), cursor(new Cursor(0, 0, {}, nullptr)),
    renderedCursorInvalid(false),
    keyRemapper(&KeyRemapper::defInstance),
    idleTimer(this), disconnectTimer(this), connectTimer(this),
    msc(0), queuedMsc(0), frameTimer(this)
{
  slog.debug("Creating single-threaded server %s", name.c_str());

  desktop_->init(this);

  // FIXME: 这些真的要在这里立刻启动吗？
  if (rfb::Server::maxIdleTime)
    idleTimer.start(core::secsToMillis(rfb::Server::maxIdleTime));
  if (rfb::Server::maxDisconnectionTime)
    disconnectTimer.start(core::secsToMillis(rfb::Server::maxDisconnectionTime));
}

VNCServerST::~VNCServerST()
{
  slog.debug("Shutting down server %s", name.c_str());

  // 关闭所有活跃客户端，做好日志和清理
  closeClients(_("Server shutting down"));

  // 停止渲染
  stopFrameClock();

  // 删除所有客户端及其套接字，还有正在关闭的套接字
  while (!clients.empty()) {
    VNCSConnectionST* client;
    client = clients.front();
    clients.pop_front();
    delete client;
  }

  // 停掉桌面对象（如果还活着的话），*务必*放在删完所有客户端之后！
  stopDesktop();

  if (comparer)
    comparer->logStats();
  delete comparer;

  delete cursor;
}


// VNCServer 方法

bool VNCServerST::addSocket(network::Socket* sock, bool outgoing, AccessRights accessRights)
{
  // - 检查这个连接是否已被拉黑
  // 是不是该放到 getSecurity 里做？
  const char *address = sock->getPeerAddress();
  if (blacklist.isBlackmarked(address)) {
    connectionsLog.error(_("Blacklisted: %s"), address);
    try {
      rdr::OutStream& os = sock->outStream();

      // 用最短的方式告诉客户端它不受欢迎
      os.writeBytes((const uint8_t*)"RFB 003.003\n", 12);
      os.writeU32(0);
      const char* reason = _("Too many security failures");
      os.writeU32(strlen(reason));
      os.writeBytes((const uint8_t*)reason, strlen(reason));
      os.flush();
    } catch (std::exception&) {
    }
    return false;
  }

  // 限制未认证连接的数量，以减轻拒绝服务攻击的影响
  if (clients.size() >= MAX_UNAUTH_CLIENTS) {
    size_t unauth;

    unauth = 0;
    for (VNCSConnectionST* client : clients) {
      if (!client->authenticated())
        unauth++;
    }

    if (unauth >= MAX_UNAUTH_CLIENTS) {
      connectionsLog.error(_("Too many unauthenticated connections: %s"),
                           sock->getPeerEndpoint());
      return false;
    }
  }

  connectionsLog.info(_("Accepted: %s"), sock->getPeerEndpoint());

  try {
    VNCSConnectionST* client = new VNCSConnectionST(this, sock, outgoing, accessRights);
    clients.push_front(client);
    client->init();
  } catch (std::exception& e) {
    connectionsLog.error(_("Error accepting client: %s"), e.what());
    return false;
  }

  return true;
}

void VNCServerST::removeSocket(network::Socket* sock) {
  // - 如果套接字身上挂着资源，先删掉
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ci++) {
    if ((*ci)->getSock() == sock) {
      // - 移除所有指向它的引用
      if (pointerClient == *ci) {
        // 释放客户端按下的鼠标键
        desktop->pointerEvent(cursorPos, 0);
        pointerClient = nullptr;
      }
      if (clipboardClient == *ci)
        handleClipboardAnnounce(*ci, false);
      clipboardRequestors.remove(*ci);

      std::string peer((*ci)->getPeerEndpoint());

      // - 删除每个套接字自己的资源
      delete *ci;

      clients.remove(*ci);

      connectionsLog.info(_("Closed: %s"), peer.c_str());

      // - 检查桌面对象是不是还需要
      if (authClientCount() == 0)
        stopDesktop();

      if (comparer)
        comparer->logStats();

      // 调整退出定时器
      if (authClientCount() == 0) {
        connectTimer.stop();
        if (rfb::Server::maxDisconnectionTime)
          disconnectTimer.start(core::secsToMillis(rfb::Server::maxDisconnectionTime));
      }

      return;
    }
  }

  throw std::invalid_argument("Invalid Socket in VNCServerST");
}

void VNCServerST::processSocketReadEvent(network::Socket* sock)
{
  // - 找到对应的 VNCSConnectionST 并处理该事件
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ci++) {
    if ((*ci)->getSock() == sock) {
      (*ci)->processSocketReadEvent();
      return;
    }
  }
  throw std::invalid_argument("Invalid Socket in VNCServerST");
}

void VNCServerST::processSocketWriteEvent(network::Socket* sock)
{
  // - 找到对应的 VNCSConnectionST 并处理该事件
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ci++) {
    if ((*ci)->getSock() == sock) {
      (*ci)->processSocketWriteEvent();
      return;
    }
  }
  throw std::invalid_argument("Invalid Socket in VNCServerST");
}

void VNCServerST::blockUpdates()
{
  blockCounter++;

  stopFrameClock();
}

void VNCServerST::unblockUpdates()
{
  assert(blockCounter > 0);

  blockCounter--;

  // 如果有更新，重启帧时钟
  if (blockCounter == 0)
    startFrameClock();
}

uint64_t VNCServerST::getMsc()
{
  return msc;
}

void VNCServerST::queueMsc(uint64_t target)
{
  if (target > queuedMsc)
    queuedMsc = target;

  startFrameClock();
}

void VNCServerST::setPixelBuffer(PixelBuffer* pb_, const ScreenSet& layout)
{
  if (comparer)
    comparer->logStats();

  pb = pb_;
  delete comparer;
  comparer = nullptr;

  if (!pb) {
    screenLayout = ScreenSet();

    if (desktopStarted)
      throw std::logic_error("setPixelBuffer: Null PixelBuffer when desktopStarted?");

    return;
  }

  if (!layout.validate(pb->width(), pb->height()))
    throw std::invalid_argument("setPixelBuffer: Invalid screen layout");

  screenLayout = layout;

  // 假定帧缓冲内容没有被保存，把所有跟踪其内容的东西
  // 全部重置
  comparer = new ComparingUpdateTracker(pb);
  renderedCursorInvalid = true;
  add_changed(pb->getRect());

  // 像素缓冲设好之后，桌面才算就绪
  checkDesktopReady();

  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ++ci) {
    (*ci)->pixelBufferChange();
    // 既然新的像素缓冲意味着反正都要发一次 ExtendedDesktopSize，
    // 那就没必要再调 screenLayoutChange 了。
  }
}

void VNCServerST::setPixelBuffer(PixelBuffer* pb_)
{
  ScreenSet layout = screenLayout;

  if (!pb_) {
    setPixelBuffer(nullptr, ScreenSet());
    return;
  }

  // 检查屏幕布局是否仍然有效
  if (!layout.validate(pb_->width(), pb_->height())) {
    core::Rect fbRect;
    ScreenSet::iterator iter, iter_next;

    fbRect.setXYWH(0, 0, pb_->width(), pb_->height());

    for (iter = layout.begin();iter != layout.end();iter = iter_next) {
      iter_next = iter; ++iter_next;
      if (iter->dimensions.enclosed_by(fbRect))
          continue;
      iter->dimensions = iter->dimensions.intersect(fbRect);
      if (iter->dimensions.is_empty()) {
        slog.info(_("Removing screen %d (%x) as it is completely "
                    "outside the new framebuffer"),
                  (int)iter->id, (unsigned)iter->id);
        layout.remove_screen(iter->id);
      }
    }
  }

  // 确保至少有一块屏幕
  if (layout.num_screens() == 0)
    layout.add_screen(Screen(0, 0, 0, pb_->width(), pb_->height(), 0));

  setPixelBuffer(pb_, layout);
}

void VNCServerST::setScreenLayout(const ScreenSet& layout)
{
  if (!pb)
    throw std::logic_error("setScreenLayout: New screen layout without a PixelBuffer");
  if (!layout.validate(pb->width(), pb->height()))
    throw std::invalid_argument("setScreenLayout: Invalid screen layout");

  screenLayout = layout;

  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ++ci)
    (*ci)->screenLayoutChangeOrClose(reasonServer);
}

void VNCServerST::requestClipboard()
{
  if (!rfb::Server::acceptCutText)
    return;

  if (clipboardClient == nullptr) {
    slog.debug("Got request for client clipboard but no client currently owns the clipboard");
    return;
  }

  clipboardClient->requestClipboardOrClose();
}

void VNCServerST::announceClipboard(bool available)
{
  std::list<VNCSConnectionST*>::iterator ci;

  clipboardRequestors.clear();

  if (!rfb::Server::sendCutText)
    return;

  for (ci = clients.begin(); ci != clients.end(); ++ci)
    (*ci)->announceClipboardOrClose(available);
}

void VNCServerST::sendClipboardData(const char* data)
{
  std::list<VNCSConnectionST*>::iterator ci;

  if (!rfb::Server::sendCutText)
    return;

  if (strchr(data, '\r') != nullptr)
    throw std::invalid_argument("Invalid carriage return in clipboard data");

  for (ci = clipboardRequestors.begin();
       ci != clipboardRequestors.end(); ++ci)
    (*ci)->sendClipboardDataOrClose(data);

  clipboardRequestors.clear();
}

void VNCServerST::checkDesktopReady()
{
  if (!desktopStarting)
    return;

  if (!pb)
    return;

  desktopStarting = false;
  desktopReady();
}

void VNCServerST::desktopReady()
{
  if (!pb)
      throw std::logic_error("desktopReady: Null PixelBuffer when desktop is ready");

  desktopStarted = true;
  // 我们停着的时候跟踪器可能攒了一堆变更，
  // 这里把它们冲掉
  assert(comparer != nullptr);
  if (!comparer->is_empty())
    writeUpdate();
  // 如果帧时钟正在跑，那它一定跑得很慢，
  // 踢它一脚让它立刻回到正常速度
  if (frameTimer.isStarted()) {
    stopFrameClock();
    startFrameClock();
  }

  // 桌面就绪了，客户端连接可以继续往下走
  for (VNCSConnectionST* client : clients)
    client->desktopReadyOrClose();
}

void VNCServerST::bell()
{
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ++ci)
    (*ci)->bellOrClose();
}

void VNCServerST::setName(const char* name_)
{
  name = name_;
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ++ci)
    (*ci)->setDesktopNameOrClose(name_);
}

void VNCServerST::add_changed(const core::Region& region)
{
  if (comparer == nullptr)
    return;

  comparer->add_changed(region);
  startFrameClock();
}

void VNCServerST::add_copied(const core::Region& dest,
                             const core::Point& delta)
{
  if (comparer == nullptr)
    return;

  comparer->add_copied(dest, delta);
  startFrameClock();
}

void VNCServerST::setCursor(int width, int height,
                            const core::Point& newHotspot,
                            const uint8_t* data)
{
  delete cursor;
  cursor = new Cursor(width, height, newHotspot, data);
  cursor->crop();

  renderedCursorInvalid = true;

  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ++ci) {
    (*ci)->renderedCursorChange();
    (*ci)->setCursorOrClose();
  }
}

void VNCServerST::setCursorPos(const core::Point& pos, bool warped)
{
  if (cursorPos != pos) {
    cursorPos = pos;
    renderedCursorInvalid = true;
    std::list<VNCSConnectionST*>::iterator ci;
    for (ci = clients.begin(); ci != clients.end(); ci++) {
      (*ci)->renderedCursorChange();
      if (warped)
        (*ci)->cursorPositionChange();
    }
  }
}

void VNCServerST::setLEDState(unsigned int state)
{
  std::list<VNCSConnectionST*>::iterator ci;

  if (state == ledState)
    return;

  ledState = state;

  for (ci = clients.begin(); ci != clients.end(); ++ci)
    (*ci)->setLEDStateOrClose(state);
}

// 事件处理

void VNCServerST::keyEvent(uint32_t keysym, uint32_t keycode, bool down)
{
  if (!rfb::Server::acceptKeyEvents)
    return;

  if (rfb::Server::maxIdleTime)
    idleTimer.start(core::secsToMillis(rfb::Server::maxIdleTime));

  // 需要的话重映射按键
  if (keyRemapper) {
    uint32_t newkey;
    newkey = keyRemapper->remapKey(keysym);
    if (newkey != keysym) {
      slog.debug("Key remapped to XK_%s (0x%x)",
                 KeySymName(newkey), newkey);
      keysym = newkey;
    }
  }

  desktop->keyEvent(keysym, keycode, down);
}

void VNCServerST::pointerEvent(VNCSConnectionST* client,
                               const core::Point& pos,
                               uint16_t buttonMask)
{
  time_t now = time(nullptr);

  if (!rfb::Server::acceptPointerEvents)
    return;

  if (rfb::Server::maxIdleTime)
    idleTimer.start(core::secsToMillis(rfb::Server::maxIdleTime));

  // 有按键按着的时候，只让一个客户端占着光标，这样用户体验
  // 能正常一点。但要限时，免得比如网络断了的时候把别人全锁在
  // 外面。
  if ((pointerClient != nullptr) && (pointerClient != client) &&
      ((now - pointerClientTime) < 10))
    return;

  pointerClientTime = now;
  if (buttonMask)
    pointerClient = client;
  else
    pointerClient = nullptr;

  desktop->pointerEvent(pos, buttonMask);
}

void VNCServerST::handleClipboardRequest(VNCSConnectionST* client)
{
  clipboardRequestors.push_back(client);
  if (clipboardRequestors.size() == 1)
    desktop->handleClipboardRequest();
}

void VNCServerST::handleClipboardAnnounce(VNCSConnectionST* client,
                                          bool available)
{
  if (available) {
    if (!rfb::Server::acceptCutText)
      return;
    clipboardClient = client;
  } else {
    if (client != clipboardClient)
      return;
    clipboardClient = nullptr;
  }
  desktop->handleClipboardAnnounce(available);
}

void VNCServerST::handleClipboardData(VNCSConnectionST* client,
                                      const char* data)
{
  if (!rfb::Server::acceptCutText)
    return;
  if (client != clipboardClient) {
    slog.debug("Ignoring unexpected clipboard data");
    return;
  }
  desktop->handleClipboardData(data);
}

unsigned int VNCServerST::setDesktopSize(VNCSConnectionST* requester,
                                         int fb_width, int fb_height,
                                         const ScreenSet& layout)
{
  unsigned int result;
  std::list<VNCSConnectionST*>::iterator ci;

  if (!rfb::Server::acceptSetDesktopSize) {
    slog.debug("Rejecting unauthorized framebuffer resize request");
    return resultProhibited;
  }

  // 再大的帧缓冲我们就处理不了了，所以不让客户端设这么大
  // （见 PixelBuffer.cxx）
  if ((fb_width > 16384) || (fb_height > 16384)) {
    slog.error(_("Rejecting too large resize request"));
    return resultProhibited;
  }

  // 配置不合法就别去烦桌面对象了
  if (!layout.validate(fb_width, fb_height)) {
    slog.error(_("Invalid screen layout requested by client"));
    return resultInvalid;
  }

  // FIXME: 桌面对象会回调 VNCServerST，会多发出一组
  // ExtendedDesktopSize 消息。协议上没毛病，但纯属多余。
  result = desktop->setScreenLayout(fb_width, fb_height, layout);
  if (result != resultSuccess)
    return result;

  // 兜底检查
  if (screenLayout != layout)
    throw std::runtime_error(
      _("Desktop configured a different screen layout than requested"));

  // 通知其他客户端
  for (ci = clients.begin(); ci != clients.end(); ++ci) {
    if ((*ci) == requester)
      continue;
    (*ci)->screenLayoutChangeOrClose(reasonOtherClient);
  }

  return resultSuccess;
}

// 其他公开方法

void VNCServerST::approveConnection(SConnection* conn, bool accept,
                                    const char* reason)
{
  VNCSConnectionST* client;

  // 可能是个野指针
  if (std::find(clients.begin(), clients.end(), conn) == clients.end())
    return;

  client = dynamic_cast<VNCSConnectionST*>(conn);
  assert(client);
  client->approveConnectionOrClose(accept, reason);
}

void VNCServerST::closeClients(const char* reason, network::Socket* except)
{
  std::list<VNCSConnectionST*>::iterator i;
  for (i = clients.begin(); i != clients.end(); ++i) {
    if ((*i)->getSock() != except)
      (*i)->close(reason);
  }
}

void VNCServerST::getSockets(std::list<network::Socket*>* sockets)
{
  sockets->clear();
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ci++) {
    sockets->push_back((*ci)->getSock());
  }
}

SConnection* VNCServerST::getConnection(network::Socket* sock) {
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ci++) {
    if ((*ci)->getSock() == sock)
      return (SConnection*)*ci;
  }
  return nullptr;
}

void VNCServerST::handleTimeout(core::Timer* t)
{
  if (t == &frameTimer) {
    int timeout;

    // 只要一整轮都没有任何更新，或者没有活跃客户端了，我们就
    // 停下来
    if (!desktopStarted ||
        ((comparer != nullptr) && comparer->is_empty())) {
      // 除非有人在等我们把帧计数往前推
      if (queuedMsc < msc)
        return;
    }

    // 第一轮得调一下超时时间
    timeout = 1000/rfb::Server::frameRate;

    // 没有客户端就把时钟放慢
    if (!desktopStarted)
      timeout = 1000;

    frameTimer.repeat(timeout);

    if (desktopStarted &&
        ((comparer != nullptr) && !comparer->is_empty()))
      writeUpdate();

    msc++;
    desktop->frameTick(msc);
  } else if (t == &idleTimer) {
    slog.info(_("Maximum idle time reached, exiting"));
    desktop->terminate();
  } else if (t == &disconnectTimer) {
    slog.info(_("Maximum disconnected time reached, exiting"));
    desktop->terminate();
  } else if (t == &connectTimer) {
    slog.info(_("Maximum connected time reached, exiting"));
    desktop->terminate();
  }
}

void VNCServerST::queryConnection(VNCSConnectionST* client)
{
  // - 认证通过——从黑名单里清掉
  blacklist.clearBlackmark(client->getSock()->getPeerAddress());

  // - 为客户端做准备：这之后它就要开始占资源了
  startDesktop();

  // - 特殊处理，好给出更有用的报错
  if (rfb::Server::neverShared &&
      !rfb::Server::disconnectClients &&
      authClientCount() > 0) {
    approveConnection(client, false,
                      _("The server is already in use"));
    return;
  }

  // - 我们配置成要做查询吗？
  if (!rfb::Server::queryConnect &&
      !client->getSock()->requiresQuery()) {
    approveConnection(client, true, nullptr);
    return;
  }

  // - 客户端有权限跳过查询吗？
  if (client->accessCheck(AccessNoQuery))
  {
    approveConnection(client, true, nullptr);
    return;
  }

  desktop->queryConnection(client);
}

void VNCServerST::clientReady(VNCSConnectionST* client, bool shared)
{
  // 调整退出定时器
  if (rfb::Server::maxConnectionTime && !connectTimer.isStarted())
    connectTimer.start(core::secsToMillis(rfb::Server::maxConnectionTime));
  disconnectTimer.stop();

  if (!shared) {
    if (rfb::Server::disconnectClients &&
        client->accessCheck(AccessNonShared)) {
      // - 关掉所有其他已连接的客户端
      slog.debug("Non-shared connection - closing clients");
      closeClients(_("Non-shared connection requested"), client->getSock());
    } else {
      // - 除了这个之外已经有客户端了，就拒绝这个连接
      // this one
      if (authClientCount() > 1) {
        client->close(_("Server is already in use"));
        return;
      }
    }
  }
}

// -=- 内部方法

void VNCServerST::startDesktop()
{
  if (!desktopStarted && !desktopStarting) {
    slog.debug("Starting desktop");
    desktopStarting = true;
    desktop->start();
    // 可能我们早就已经处于就绪状态了
    checkDesktopReady();
  }
}

void VNCServerST::stopDesktop()
{
  if (desktopStarted || desktopStarting) {
    slog.debug("Stopping desktop");
    desktopStarted = false;
    desktopStarting = false;
    desktop->stop();
  }
}

int VNCServerST::authClientCount() {
  int count = 0;
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ci++) {
    if ((*ci)->authenticated())
      count++;
  }
  return count;
}

inline bool VNCServerST::needRenderedCursor()
{
  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ci++)
    if ((*ci)->needRenderedCursor()) return true;
  return false;
}

void VNCServerST::startFrameClock()
{
  if (frameTimer.isStarted())
    return;
  if (blockCounter > 0)
    return;

  // 真有人关心帧吗？
  if (!desktopStarted ||
      ((comparer != nullptr) && comparer->is_empty())) {
    if (queuedMsc < msc)
      return;
  }

  // 没有客户端真正需要发更新的话，就把帧时钟跑得很慢
  if (!desktopStarted) {
    frameTimer.start(1000);
    return;
  }

  // 第一轮只跑半帧，因为如果正好和应用的更新节拍同步了，
  // 更新速率会非常不稳定
  frameTimer.start(1000/rfb::Server::frameRate/2);
}

void VNCServerST::stopFrameClock()
{
  frameTimer.stop();
}

int VNCServerST::msToNextUpdate()
{
  // FIXME: 如果应用更新得比 frameRate 还慢，
  // 这里其实可以多给客户端留点时间

  if (!frameTimer.isStarted())
    return 1000/rfb::Server::frameRate/2;
  else
    return frameTimer.getRemainingMs();
}

// writeUpdate() 按固定间隔调用，用来看看有哪些待发更新，
// 并把它们分发到每个客户端各自的更新跟踪器里。它会用
// ComparingUpdateTracker 的 compare() 把屏幕上实际没变的部分
// 过滤掉。它还会检查（服务端）渲染光标的状态，
// 必要时用正确的背景重画一遍。

void VNCServerST::writeUpdate()
{
  UpdateInfo ui;
  core::Region toCheck;

  std::list<VNCSConnectionST*>::iterator ci;

  assert(blockCounter == 0);
  assert(desktopStarted);
  assert(comparer != nullptr);

  comparer->getUpdateInfo(&ui, pb->getRect());
  toCheck = ui.changed.union_(ui.copied);

  if (needRenderedCursor()) {
    core::Rect clippedCursorRect = core::Rect(0, 0, cursor->width(), cursor->height())
                                   .translate(cursorPos.subtract(cursor->hotspot()))
                                   .intersect(pb->getRect());

    if (!toCheck.intersect(clippedCursorRect).is_empty())
      renderedCursorInvalid = true;
  }

  pb->grabRegion(toCheck);

  if (getComparerState())
    comparer->enable();
  else
    comparer->disable();

  if (comparer->compare())
    comparer->getUpdateInfo(&ui, pb->getRect());

  comparer->clear();

  for (ci = clients.begin(); ci != clients.end(); ++ci) {
    (*ci)->add_copied(ui.copied, ui.copy_delta);
    (*ci)->add_changed(ui.changed);
    (*ci)->writeFramebufferUpdateOrClose();
  }
}

// checkUpdate() 由客户端调用，用来确认此刻从帧缓冲读数据
// 是否安全。

core::Region VNCServerST::getPendingRegion()
{
  UpdateInfo ui;

  // 帧缓冲没法安全访问时，把客户端挡住
  if (blockCounter > 0)
    return pb->getRect();

  assert(comparer != nullptr);

  // 有挂起的更新时，别让客户端更新
  if (comparer->is_empty())
    return {};

  comparer->getUpdateInfo(&ui, pb->getRect());

  return ui.changed.union_(ui.copied);
}

const RenderedCursor* VNCServerST::getRenderedCursor()
{
  if (renderedCursorInvalid) {
    renderedCursor.update(pb, cursor, cursorPos);
    renderedCursorInvalid = false;
  }

  return &renderedCursor;
}

bool VNCServerST::getComparerState()
{
  if (rfb::Server::compareFB == 0)
    return false;
  if (rfb::Server::compareFB != 2)
    return true;

  std::list<VNCSConnectionST*>::iterator ci;
  for (ci = clients.begin(); ci != clients.end(); ++ci) {
    if ((*ci)->getComparerState())
      return true;
  }
  return false;
}
