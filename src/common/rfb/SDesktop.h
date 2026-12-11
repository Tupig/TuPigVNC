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

/////////////////////////////////////////////////////////////////////////////

// SDesktop 是后端实现的一个接口。VNCServer 会按需回调它，处理指针、
// 键盘事件等等。SDesktop 对象总是在 VNCServer 之前创建——start() 调用
// 时会把 VNCServer 的指针传进来。如果需要更具体的 VNCServer 指针，
// 可以通过实现自己的方法传进去。
//
// SDesktop 通常有一个配套的 PixelBuffer，它通过 VNCServer 的
// setPixelBuffer() 方法告诉 VNCServer。什么时候设都行，但 start()
// 返回时 PixelBuffer **必须**已经是有效的。想的话，调 stop() 时可以
// 再把它设回 null。注意 start() 和 stop() 保证是交替调用的；不会出现
// 连着两次 start() 中间没有 stop() 的情况，反过来也一样。
//

#ifndef __RFB_SDESKTOP_H__
#define __RFB_SDESKTOP_H__

#include <stdint.h>

#include <rfb/screenTypes.h>

namespace core { struct Point; }

namespace rfb {

  class SConnection;
  struct ScreenSet;
  class VNCServer;

  class SDesktop {
  protected:
    SDesktop() {};
  public:
    virtual ~SDesktop() {}

    // VNCServer 拿到 SDesktop 的引用后立刻调 init()，
    // 这样就能建立起反向引用。
    virtual void init(rfb::VNCServer* vs) = 0;

    // 第一个客户端认证成功时，服务端调 start()。可以用它来启动那些
    // 「没有客户端时不需要做」的费时任务。这个调用返回时，必须已经
    // 通过 VNCServer 的 setPixelBuffer() 方法设好了有效的 PixelBuffer。
    virtual void start() {}

    // 没有已认证的客户端时，服务端调 stop()，桌面就可以停掉那些
    // 费时任务了。
    virtual void stop() {}

    // 连接认证成功时调 queryConnection()。之后某个时候应该调
    // VNCServer::approveConnection() 来表示接受还是拒绝这个客户端。
    virtual void queryConnection(rfb::SConnection* conn) = 0;

    // 服务端想自我了断时调 terminate()，比如配置成「没人用就退出」。

    virtual void terminate() = 0;

    // setScreenLayout() 请求重新配置帧缓冲和/或屏幕布局。
    virtual unsigned int setScreenLayout(int /*fb_width*/,
                                         int /*fb_height*/,
                                         const ScreenSet& /*layout*/) {
      return resultProhibited;
    }

    // 处理完一帧更新就调 frameTick()，表示现在适合渲染新数据
    virtual void frameTick(uint64_t msc) { (void)msc; }

    // 客户端发来「键被按下或松开」的事件时调 keyEvent()。
    virtual void keyEvent(uint32_t /*keysym*/, uint32_t /*keycode*/,
                          bool /*down*/) {};

    // 客户端发来「指针移动」或「按键按下/松开」的事件时调
    // pointerEvent()。
    virtual void pointerEvent(const core::Point& /*pos*/,
                              uint16_t /*buttonMask*/) {};

    // 客户端要求服务端把剪贴板数据发过去时调 handleClipboardRequest()。
    // 只有服务端先通过 VNCServer::announceClipboard() 报告过剪贴板
    // 变化，才会调它。
    virtual void handleClipboardRequest() {}

    // handleClipboardAnnounce() 表示某个客户端那边的剪贴板变了。
    // 要拿实际数据就调 VNCServer::requestClipboard()。
    virtual void handleClipboardAnnounce(bool /*available*/) {}

    // 客户端因为之前调过 VNCServer::requestClipboard() 而把剪贴板
    // 数据发过来时，调 handleClipboardData()。注意：如果客户端收到
    // 请求时剪贴板数据已经没了，这个函数可能永远不会被调。
    virtual void handleClipboardData(const char* /*data*/) {}

  };

};

#endif // __RFB_SDESKTOP_H__
