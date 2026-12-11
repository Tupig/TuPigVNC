/* Copyright 2025 Adam Halim for Cendio AB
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

#ifndef __REMOTE_DESKTOP_H__
#define __REMOTE_DESKTOP_H__

#include <stdint.h>

#include <functional>
#include <string>

#include <gio/gio.h>

namespace rfb { class VNCServer; }

class PortalProxy;
class Clipboard;
struct PendingData;

class RemoteDesktop {
public:
  RemoteDesktop(std::string restoreToken,
                std::function<void(int fd, uint32_t nodeId)> startPipewireCb,
                std::function<void(const char*)> cancelStartCb,
                std::function<void()> initClipboardCb,
                std::function<void()> clipboardSubscribeCb);
  ~RemoteDesktop();

  // 由 SDesktop 调用的方法

  // keyEvent
  void notifyKeyboardKeysym(uint32_t keysym, bool down);
  // 用 rawKeyboard 处理按键事件
  void notifyKeyboardKeycode(uint32_t xtcode, bool down);
  // pointerEvent
  void notifyPointerMotionAbsolute(int32_t x, int32_t y, uint16_t buttonMask);

  // 创建 Portal 会话
  void createSession();

  std::string getRestoreToken() const { return restoreToken; }
  std::string getSessionHandle() const { return sessionHandle; }
  bool getClipboardEnabled() const { return clipboardEnabled; }

private:
  // Portal 方法
  void selectionWrite(uint32_t serial);
  void selectionWriteDone(uint32_t serial, bool success);
  void closeSession();
  void selectDevices();
  void selectSources();
  void start();
  void openPipewireRemote();

  // Portal 信号回调
  void handleCreateSession(GVariant *parameters);
  void handleStart(GVariant *parameters);
  void handleSelectDevices(GVariant *parameters);
  void handleSelectSources(GVariant *parameters);
  void handleRequestClipboard(GVariant *parameters);
  void handleOpenPipewireRemote(GObject *proxy, GAsyncResult *res);

  // 指针事件的辅助函数
  void notifyPointerButton(int32_t button, bool down);
  void notifyPointerAxisDiscrete(int32_t button);

  // 解析 ScreenCast 流。出错返回 false
  bool parseStreams(GVariant* streams);

  // 读取恢复令牌，出错返回 false
  bool loadRestoreToken();
  // 保存恢复令牌，出错返回 false
  bool storeRestoreToken(const char* restoreToken);

private:
  bool sessionStarted;
  uint16_t oldButtonMask;
  uint32_t selectedDevices;
  bool clipboardEnabled;
  std::string sessionHandle;

  uint32_t pipewireNodeId;
  PortalProxy* remoteDesktop;
  PortalProxy* screenCast;
  PortalProxy* session;

  std::string restoreToken;

  std::function<void(int fd, uint32_t nodeId)> startPipewireCb;
  std::function<void(const char* reason)> cancelStartCb;
  std::function<void()> initClipboardCb;
  std::function<void()> clipboardSubscribeCb;
};

#endif // __REMOTE_DESKTOP_H__
