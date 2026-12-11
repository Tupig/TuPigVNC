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

#ifndef __PORTAL_CLIPBOARD_H__
#define __PORTAL_CLIPBOARD_H__

#include <stdint.h>

#include <string>
#include <set>
#include <queue>
#include <functional>

#include <gio/gio.h>

struct PendingData;
struct ReadContext;
class PortalProxy;

class Clipboard {
public:
  Clipboard(std::string sessionHandle,
            std::function<void(const char* data)> sendClipboardDataCb,
            std::function<void(bool available)> clipboardAnnounceCb,
            std::function<void()> clipboardRequestCb);
  ~Clipboard();

  static bool available();

  // 订阅 SelctionOwnerChanged 和 SelectionTransfer 信号。
  // 想让 setSelection() 和 selectionRead() 能用，必须调一次。
  void subscribe();

  // Portal 方法
  void requestClipboard();
  void setSelection();
  void selectionRead();
  // 由 rfb::SDesktop 调用，把数据写给所有挂起的请求
  void selectionWrite(const char* data);

  // 数据没了的时候重置剪贴板。
  void clearSelection();

private:
  // Portal 方法
  void selectionWrite(PendingData pendingData, const char* data);
  void selectionWriteDone(uint32_t serial, bool success);

  // Portal 方法回调
  void handleRequestClipboard(GVariant *parameters);
  void handleSelectionWrite(GObject* proxy, GAsyncResult* res);
  void handleSelectionRead(GObject* proxy, GAsyncResult* res);

  // Portal 信号
  void handleSelectionTransfer(GVariant* parameters);
  void handleSelectionOwnerChanged(GVariant* parameters);

  // 异步读取剪贴板数据。读完之后会把
  // 剪贴板数据发给客户端。
  void handleReadDataCallback(GAsyncResult* res);

  void clearPendingSerials();

private:
  PortalProxy* clipboard;
  std::string sessionHandle;
  gboolean selectionOwner;
  ReadContext* readContext;

  const char* pendingReadMimeType;
  GInputStream* readStream;
  GCancellable* readCancellable;
  std::string readBuffer;

  std::set<std::string> availableMimeTypes;
  std::queue<PendingData> pendingSerials;
  std::function<void(const char* data)> sendClipboardDataCb;
  std::function<void(bool available)> clipboardAnnounceCb;
  std::function<void()> clipboardRequestCb;
};

#endif // __PORTAL_CLIPBOARD_H__
