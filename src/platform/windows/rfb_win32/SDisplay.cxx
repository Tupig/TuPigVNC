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

// -=- SDisplay.cxx
//
// SDisplay 类把「某一块系统显示」封装起来。

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <assert.h>

#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>

#include <rfb_win32/SDisplay.h>
#include <rfb_win32/Service.h>
#include <rfb_win32/TsSessions.h>
#include <rfb_win32/CleanDesktop.h>
#include <rfb_win32/CurrentUser.h>
#include <rfb_win32/MonitorInfo.h>
#include <rfb_win32/SDisplayCorePolling.h>
#include <rfb_win32/SDisplayCoreWMHooks.h>
#include <rfb/VNCServer.h>
#include <rfb/ledStates.h>


using namespace core;
using namespace rdr;
using namespace rfb;
using namespace rfb::win32;

static LogWriter vlog("SDisplay");

// - SDisplay 自己的配置项

IntParameter rfb::win32::SDisplay::updateMethod("UpdateMethod",
  _("How to discover desktop updates; 0 - Polling, 1 - Application hooking, 2 - Driver hooking"),
  0, 0, 2);
BoolParameter rfb::win32::SDisplay::disableLocalInputs("DisableLocalInputs",
  _("Disable local keyboard and pointer input while the server is in use"), false);
EnumParameter rfb::win32::SDisplay::disconnectAction("DisconnectAction",
  core::format("%s (%s)",
    _("Action to perform when all clients have disconnected"),
    "None, Lock, Logoff").c_str(),
  {"None", "Lock", "Logoff"}, "None");
StringParameter displayDevice("DisplayDevice",
  _("Display device name of the monitor to be remoted, or empty to export the whole desktop"), "");
BoolParameter rfb::win32::SDisplay::removeWallpaper("RemoveWallpaper",
  _("Remove the desktop wallpaper when the server is in use"), false);
BoolParameter rfb::win32::SDisplay::disableEffects("DisableEffects",
  _("Disable desktop user interface effects when the server is in use"), false);


//////////////////////////////////////////////////////////////////////////////
//
// SDisplay
//

// -=- Constructor/Destructor

SDisplay::SDisplay()
  : server(nullptr), pb(nullptr), device(nullptr),
    core(nullptr), ptr(nullptr), kbd(nullptr), clipboard(nullptr),
    inputs(nullptr), monitor(nullptr), cleanDesktop(nullptr), cursor(nullptr),
    statusLocation(nullptr), queryConnectionHandler(nullptr), ledState(0)
{
  updateEvent.h = CreateEvent(nullptr, TRUE, FALSE, nullptr);
  terminateEvent.h = CreateEvent(nullptr, TRUE, FALSE, nullptr);
}

SDisplay::~SDisplay()
{
// XXX VNCServer 还有活跃客户端就被删掉时，stop() 不会被调用——
// 这毛病该在 VNCServerST 里修。不管怎样，一旦我们正在被删，就绝不
// 该再调 VNCServer 的任何方法。因为按理说 SDesktop 要在 VNCServer
// 整个生命周期内都存在。所以既然我们在被删，VNCServer 就不该还活
// 着，我们也就不能调它的方法。这里把 server 置零就是为了保证 stop()
// 不会调。
// 活着，我们也就不能调它的方法。这里把 server 置零就是为了保证 stop()
  // call setPixelBuffer(0) on the server.
  server = nullptr;
  if (core) stop();
}


// -=- SDesktop interface

void SDisplay::init(VNCServer* vs)
{
  server = vs;
}

void SDisplay::start()
{
  vlog.debug("Starting");

  // 试着把会话 0 变成控制台会话
  if (!inConsoleSession())
    setConsoleSession();

  // 启动 SDisplay 核心
  startCore();

  vlog.debug("Started");

  if (statusLocation) *statusLocation = true;
}

void SDisplay::stop()
{
  vlog.debug("Stopping");

  // 如果 start() 成功了，就执行 DisconnectAction
  if (core) {
    CurrentUserToken cut;
    if (disconnectAction == "Logoff") {
      if (!cut.h)
        vlog.info(_("Ignoring DisconnectAction=Logoff - no current user"));
      else
        ExitWindowsEx(EWX_LOGOFF, 0);
    } else if (disconnectAction == "Lock") {
      if (!cut.h) {
        vlog.info(_("Ignoring DisconnectAction=Lock - no current user"));
      } else {
        LockWorkStation();
      }
    }
  }

  // 停掉 SDisplayCore
  server->setPixelBuffer(nullptr);
  stopCore();

  vlog.debug("Stopped");

  if (statusLocation) *statusLocation = false;
}

void SDisplay::terminate()
{
  SetEvent(terminateEvent);
}


void SDisplay::queryConnection(rfb::SConnection* conn)
{
  assert(server != nullptr);

  if (queryConnectionHandler) {
    queryConnectionHandler->queryConnection(conn);
    return;
  }

  server->approveConnection(conn, true);
}


void SDisplay::startCore() {

  // 目前我们只检查是不是在控制台会话里
  //   fail if not
  if (!inConsoleSession())
    throw std::runtime_error(_("Console is not session zero - reconnect to restore Console session"));
  
  // 切到当前输入桌面
  if (rfb::win32::desktopChangeRequired()) {
    if (!rfb::win32::changeDesktop())
      throw std::runtime_error(_("Unable to switch into input desktop"));
  }

  // 初始化变更跟踪器和裁剪器
  updates.clear();
  clipper.setUpdateTracker(server);

  // 创建帧缓冲对象
  recreatePixelBuffer(true);

  // 创建 SDisplayCore
  updateMethod_ = updateMethod;
  int tryMethod = updateMethod_;
  while (!core) {
    try {
      if (tryMethod == 1)
        core = new SDisplayCoreWMHooks(this, &updates);
      else
        core = new SDisplayCorePolling(this, &updates);
      core->setScreenRect(screenRect);
    } catch (std::exception& e) {
      delete core; core = nullptr;
      if (tryMethod == 0)
        throw std::runtime_error(_("Unable to access desktop"));
      tryMethod--;
      vlog.error("%s", e.what());
    }
  }
  vlog.debug("Started %s", core->methodName());

  // 启动显示监控、剪贴板处理和输入处理
  monitor = new WMMonitor;
  monitor->setNotifier(this);
  clipboard = new Clipboard;
  clipboard->setNotifier(this);
  ptr = new SPointer;
  kbd = new SKeyboard;
  inputs = new WMBlockInput;
  cursor = new WMCursor;

  // 应用桌面优化
  cleanDesktop = new CleanDesktop;
  if (removeWallpaper)
    cleanDesktop->disableWallpaper();
  if (disableEffects)
    cleanDesktop->disableEffects();
  isWallpaperRemoved = removeWallpaper;
  areEffectsDisabled = disableEffects;

  checkLedState();
  if (server)
    server->setLEDState(ledState);
}

void SDisplay::stopCore() {
  if (core)
    vlog.debug("Stopping %s", core->methodName());
  delete core; core = nullptr;
  delete pb; pb = nullptr;
  delete device; device = nullptr;
  delete monitor; monitor = nullptr;
  delete clipboard; clipboard = nullptr;
  delete inputs; inputs = nullptr;
  delete ptr; ptr = nullptr;
  delete kbd; kbd = nullptr;
  delete cleanDesktop; cleanDesktop = nullptr;
  delete cursor; cursor = nullptr;
  ResetEvent(updateEvent);
}


bool SDisplay::isRestartRequired() {
  // - 以下情况必须重启 SDesktop：
  // 1. 我们已不在输入桌面里。
  // 2. 某个设置变了。

  // - 检查当前会话是不是控制台
  if (!inConsoleSession())
    return true;

  // - 检查我们是不是在输入桌面里
  if (rfb::win32::desktopChangeRequired())
    return true;

  // - 检查更新方式的设置有没有变
  //   注意：updateMethod 反映的是**选中**的更新方式，不一定就是
  //   正在用的那个，因为更高级的方式失败时我们会退回到更简单的。
  if (updateMethod_ != updateMethod)
    return true;

  // - 检查桌面优化设置有没有变
  //   这么判断效率不高，但反正也不会经常变！
  if ((isWallpaperRemoved != removeWallpaper) ||
      (areEffectsDisabled != disableEffects))
    return true;

  return false;
}


void SDisplay::restartCore() {
  vlog.debug("Restarting");

  // 停掉现有的 Core 相关资源
  stopCore();
  try {
    // 能起就起一个新的 Core
    // 如果 startCore() 失败，我们**必须**断开所有客户端，
    // 让服务端去 stop() 桌面。否则 SDesktop 就处于不一致状态，
    // 服务端会崩。
    server->closeClients(e.what());
  }
}


void SDisplay::handleClipboardRequest() {
  server->sendClipboardData(clipboard->getClipText().c_str());
}

void SDisplay::handleClipboardAnnounce(bool available) {
  // FIXME: 等应用真的来要
  if (available)
    server->requestClipboard();
}

void SDisplay::handleClipboardData(const char* data) {
  clipboard->setClipText(data);
}


void SDisplay::pointerEvent(const Point& pos, uint16_t buttonmask) {
  if (pb->getRect().contains(pos)) {
    Point screenPos = pos.translate(screenRect.tl);
    // - 检查 SDesktop 是不是需要重启
    if (isRestartRequired())
      restartCore();
    if (ptr)
      ptr->pointerEvent(screenPos, buttonmask);
  }
}

void SDisplay::keyEvent(uint32_t keysym, uint32_t keycode, bool down) {
  // - 检查 SDesktop 是不是需要重启
  if (isRestartRequired())
    restartCore();
  if (kbd)
    kbd->keyEvent(keysym, keycode, down);
}

bool SDisplay::checkLedState() {
  unsigned state = 0;

  if (GetKeyState(VK_SCROLL) & 0x0001)
    state |= ledScrollLock;
  if (GetKeyState(VK_NUMLOCK) & 0x0001)
    state |= ledNumLock;
  if (GetKeyState(VK_CAPITAL) & 0x0001)
    state |= ledCapsLock;

  if (ledState != state) {
    ledState = state;
    return true;
  }

  return false;
}


void
SDisplay::notifyClipboardChanged(bool available) {
  vlog.debug("Clipboard text changed");
  if (server)
    server->announceClipboard(available);
}


void
SDisplay::notifyDisplayEvent(WMMonitor::Notifier::DisplayEventType evt) {
  switch (evt) {
  case WMMonitor::Notifier::DisplaySizeChanged:
    vlog.debug("Desktop size changed");
    recreatePixelBuffer();
    break;
  case WMMonitor::Notifier::DisplayPixelFormatChanged:
    vlog.debug("Desktop format changed");
    recreatePixelBuffer();
    break;
  default:
    vlog.error(_("Unknown display event received"));
  }
}

void
SDisplay::processEvent(HANDLE event) {
  if (event == updateEvent) {
    vlog.write(120, "processEvent");
    ResetEvent(updateEvent);

    // - SDisplay 都没起来就别干了
    if (!core) {
      vlog.error(_("Desktop is not started"));
      return;
    }

    // - 确保 disableLocalInputs 标志被遵守
    inputs->blockInputs(disableLocalInputs);

    // - 只有服务端就绪时才处理更新
      // - 检查 SDesktop 是不是需要重启
      if (isRestartRequired()) {
        restartCore();
        return;
      }

      // - 把核心里的更新都冲出去
      try {
        core->flushUpdates();
      } catch (std::exception& e) {
        vlog.error("%s", e.what());
        restartCore();
        return;
      }

      // 确保光标是最新的
      WMCursor::Info info = cursor->getCursorInfo();
      if (old_cursor != info) {
        // 可见性变了就更新光标形状
        bool set_cursor = info.visible != old_cursor.visible;
        // 或者光标可见、但形状变了

        // 更新光标形状
        if (set_cursor)
          pb->setCursor(info.visible ? info.cursor : nullptr, server);

        // 更新光标位置
        // 注意：先把屏幕坐标翻译成桌面坐标
        Point desktopPos = info.position.translate(screenRect.tl.negate());
        server->setCursorPos(desktopPos, false);

        old_cursor = info;
      }

      // 把所有变更冲给服务端
      flushChangeTracker();

      // 把当前 LED 状态转给服务端
      if (checkLedState())
        server->setLEDState(ledState);
    }
    return;
  }
  throw std::runtime_error("No such event");
}


// -=- Protected methods

void
SDisplay::recreatePixelBuffer(bool force) {
  // 打开指定的显示设备
  //   没指定设备时，用 GetDC() 打开整个屏幕。
  //   用 CreateDC 打开整个显示在多显示器系统上不知为何不起作用。
  DeviceContext* new_device = nullptr;
  if (strlen(displayDevice) > 0) {
    vlog.info(_("Attaching to device %s"), (const char*)displayDevice);
    new_device = new DeviceDC(displayDevice);
  }
  if (!new_device) {
    vlog.info(_("Attaching to virtual desktop"));
    new_device = new WindowDC(nullptr);
  }

  // 取指定显示设备的坐标
  Rect newScreenRect;
  if (strlen(displayDevice) > 0) {
    MonitorInfo info(displayDevice);
    newScreenRect = {info.rcMonitor.left, info.rcMonitor.top,
                     info.rcMonitor.right, info.rcMonitor.bottom};
  } else {
    newScreenRect = new_device->getClipBox();
  }

  // 什么都没变、又没强制重建的话，把新设备上下文删掉，
  // 直接返回
  if (pb && !force &&
    newScreenRect == screenRect &&
    new_device->getPF() == pb->getPF()) {
    delete new_device;
    return;
  }

  // 把现有的变更冲给服务端
  flushChangeTracker();

  // 删掉旧的像素缓冲和设备上下文
  vlog.debug("Deleting old pixel buffer & device");
  if (pb)
    delete pb;
  if (device)
    delete device;

  // 建一个挂到新设备上的 DeviceFrameBuffer
  vlog.debug("Creating pixel buffer");
  DeviceFrameBuffer* new_buffer = new DeviceFrameBuffer(*new_device);

  // 替换旧的 PixelBuffer
  screenRect = newScreenRect;
  pb = new_buffer;
  device = new_device;

  // 初始化像素
  pb->grabRegion(pb->getRect());

  // 别让以后的 grabRect 操作抛异常
  pb->setIgnoreGrabErrors(true);

  // 更新裁剪更新跟踪器
  clipper.setClipRect(pb->getRect());

  // 把变更告诉核心
  if (core)
    core->setScreenRect(screenRect);

  // 把变更告诉服务端
  if (server)
    server->setPixelBuffer(pb);
}

bool SDisplay::flushChangeTracker() {
  if (updates.is_empty())
    return false;

  vlog.write(120, "flushChangeTracker");

  // 把更新坐标从屏幕坐标翻译成桌面坐标
  updates.translate(screenRect.tl.negate());

  // 把更新裁剪好再冲给服务端
  updates.copyTo(&clipper);
  updates.clear();
  return true;
}
