/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2009-2019 Pierre Ossman for Cendio AB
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
// VNCSConnectionST 是我们给 VNCServerST 写的 SConnection 派生类——
// 每个连上的客户端对应一个。我们把 VNCSConnectionST 看作 VNCServerST
// 实现的一部分，所以它的方法可以完全访问 VNCServerST 的成员。
//

#ifndef __RFB_VNCSCONNECTIONST_H__
#define __RFB_VNCSCONNECTIONST_H__

#include <map>

#include <core/Timer.h>

#include <rfb/Congestion.h>
#include <rfb/EncodeManager.h>
#include <rfb/SConnection.h>

namespace rfb {
  class VNCServerST;

  class VNCSConnectionST : public SConnection,
                           public core::Timer::Callback {
  public:
    VNCSConnectionST(VNCServerST* server_, network::Socket* s, bool reverse,
                     AccessRights ar);
    virtual ~VNCSConnectionST();

    // SConnection 的方法

    bool accessCheck(AccessRights ar) const override;
    void close(const char* reason) override;

    // 从 VNCServerST 调过来的方法。这些方法都不会故意抛异常。

    // init() 必须调一次来初始化协议。失败时返回 false，
    // 此时 close() 已经被调过了。
    bool init();

    // processSocketReadEvent() 处理客户端发来的消息，过程中会触发各种
    // 回调。它会一直处理到「再读可能阻塞」为止。出错时会通过 close()
    // 对连接的 Socket 调 shutdown()。
    void processSocketReadEvent();

    // processSocketWriteEvent() 把还没写出去的数据推到网络上。
    void processSocketWriteEvent();

    // 底层像素缓冲被改尺寸或换掉时调用。
    void pixelBufferChange();

    // 包一层，好让这些方法对 VNCServerST 来说「安全」。
    void writeFramebufferUpdateOrClose();
    void screenLayoutChangeOrClose(uint16_t reason);
    void setCursorOrClose();
    void bellOrClose();
    void setDesktopNameOrClose(const char *name);
    void setLEDStateOrClose(unsigned int state);
    void approveConnectionOrClose(bool accept, const char* reason);
    void requestClipboardOrClose();
    void announceClipboardOrClose(bool available);
    void sendClipboardDataOrClose(const char* data);
    void desktopReadyOrClose();

    // 下面这些方法从不抛异常

    // getComparerState() 返回这个客户端想不想开帧缓冲比较器。
    bool getComparerState();

    // 服务端渲染的光标形状或位置一变就调 renderedCursorChange()。
    // 它保证下一次更新会清掉旧的渲染光标，必要时再画出新的。
    void renderedCursorChange();

    // 服务端改了光标位置就调 cursorPositionChange()。如果客户端支持
    // 被告知这些变化，它会安排把新的光标位置发给客户端。
    void cursorPositionChange();

    // 这个客户端需要服务端渲染的光标时，needRenderedCursor() 返回 true。
    // 原因可能是它不支持本地光标，也可能是当前光标位置不是它设的。
    bool needRenderedCursor();

    // 变更跟踪

    void add_changed(const core::Region& region) { updates.add_changed(region); }
    void add_copied(const core::Region& dest, const core::Point& delta) {
      updates.add_copied(dest, delta);
    }

  private:
    using SConnection::approveConnection;
    using SConnection::requestClipboard;
    using SConnection::announceClipboard;
    using SConnection::sendClipboardData;

    // SConnection 回调

    // 这些方法由 processMsg() 回调
    void authSuccess() override;
    void queryConnection() override;
    void clientReady(bool shared) override;
    void setPixelFormat(const PixelFormat& pf) override;
    void pointerEvent(const core::Point& pos,
                      uint16_t buttonMask) override;
    void keyEvent(uint32_t keysym, uint32_t keycode,
                  bool down) override;
    void framebufferUpdateRequest(const core::Rect& r,
                                  bool incremental) override;
    void setDesktopSize(int fb_width, int fb_height,
                        const ScreenSet& layout) override;
    void fence(uint32_t flags, unsigned len,
               const uint8_t data[]) override;
    void enableContinuousUpdates(bool enable,
                                 int x, int y, int w, int h) override;
    void handleClipboardRequest() override;
    void handleClipboardAnnounce(bool available) override;
    void handleClipboardData(const char* data) override;
    void supportsLocalCursor() override;
    void supportsFence() override;
    void supportsContinuousUpdates() override;
    void supportsLEDState() override;

    // 定时器回调
    void handleTimeout(core::Timer* t) override;

    // 内部方法

    bool isShiftPressed();

    // 拥塞控制
    void writeRTTPing();
    bool isCongested();

    // writeFramebufferUpdate() 试着给客户端发一次帧缓冲更新。

    void writeFramebufferUpdate();
    void writeNoDataUpdate();
    void writeDataUpdate();
    void writeLosslessRefresh();

    void screenLayoutChange(uint16_t reason);
    void setCursor();
    void setCursorPos();
    void setDesktopName(const char *name);
    void setLEDState(unsigned int state);
    void desktopReady() override;

  private:
    bool reverseConnection;

    bool inProcessMessages;

    bool pendingSyncFence, syncFence;
    uint32_t fenceFlags;
    unsigned fenceDataLen;
    uint8_t *fenceData;

    Congestion congestion;
    core::Timer congestionTimer;
    core::Timer losslessTimer;

    VNCServerST* server;
    SimpleUpdateTracker updates;
    core::Region requested;
    bool updateRenderedCursor, removeRenderedCursor;
    core::Region damagedCursorRegion;
    bool continuousUpdates;
    core::Region cuRegion;
    EncodeManager encodeManager;

    std::map<uint32_t, uint32_t> pressedKeys;

    core::Timer idleTimer;

    time_t pointerEventTime;
    core::Point pointerEventPos;
    bool clientHasCursor;

    std::string closeReason;
  };
}
#endif
