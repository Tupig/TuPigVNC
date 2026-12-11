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
// VNCServer 是由 RFB 库实现的抽象接口，后端代码按需调用相应方法。

#ifndef __RFB_VNCSERVER_H__
#define __RFB_VNCSERVER_H__

#include <list>

#include <rfb/AccessRights.h>
#include <rfb/UpdateTracker.h>

namespace network { class Socket; }

namespace rfb {

  class PixelBuffer;
  class SConnection;
  struct ScreenSet;

  class VNCServer : public UpdateTracker {
  public:
    // addSocket() 让服务端去服务这个 Socket。调用方保留 Socket 的
    //   所有权——服务端想丢弃一个 Socket，唯一的办法就是对它调
    //   shutdown()。
    //   outgoing 为 true 表示这个套接字是「连出去到别的机器」建起来的，
    //   为 false 表示是 accept() 进来的连接。
    //   accessRights 用来设置对这个服务端的访问权限。
    //   添加成功返回 true，出问题返回 false。返回 false 时套接字的状态
    //   已经不可知了，应该关掉。
    virtual bool addSocket(network::Socket* sock, bool outgoing=false,
                           AccessRights accessRights = AccessDefault) = 0;

    // removeSocket() 让服务端停止服务这个 Socket。调用方保留 Socket
    //   的所有权——服务端**绝不能**删掉 Socket！这个调用主要用来
    //   释放「每个 Socket 自己那份」资源。
    virtual void removeSocket(network::Socket* sock) = 0;

    // getSockets() 取一份套接字列表。可以用它生成传给 select() 的
    //   fd_set。
    virtual void getSockets(std::list<network::Socket*>* sockets) = 0;

    // processSocketReadEvent() 告诉服务端有个套接字可读了。
    //   实现方可以对它调 shutdown() 来表示这个 Socket 不再活跃。
    //   processSocketEvent 返回后不久，调用方就会调 removeSocket()，
    //   好把「Socket 之前」的资源清理干净。
    virtual void processSocketReadEvent(network::Socket* sock) = 0;

    // processSocketReadEvent() 告诉服务端有个套接字可写了。
    //   只有把 Socket 设成非阻塞、需要这个回调来冲缓冲时才需要。
    virtual void processSocketWriteEvent(network::Socket* sock) = 0;

    // blockUpdates()/unblockUpdates() 告诉服务端：像素缓冲正在变动，
    // 现在不能访问。像素缓冲的**属性**还是可以访问的，但帧缓冲本身
    // 不行。注意：解阻塞的次数必须和阻塞的次数完全一致。
    virtual void blockUpdates() = 0;
    virtual void unblockUpdates() = 0;

    virtual uint64_t getMsc() = 0;
    virtual void queueMsc(uint64_t target) = 0;

    // setPixelBuffer() 让服务端改用给定的像素缓冲（还可以顺带改屏幕
    // 布局）。如果尺寸和原来的不一样，可能会触发协议消息发送，或者
    // 断开客户端。
    virtual void setPixelBuffer(PixelBuffer* pb, const ScreenSet& layout) = 0;
    virtual void setPixelBuffer(PixelBuffer* pb) = 0;

    // setScreenLayout() 只改当前屏幕布局，不动像素缓冲。
    // 客户端会收到新布局的通知。
    virtual void setScreenLayout(const ScreenSet& layout) = 0;

    // getPixelBuffer() 返回指向 PixelBuffer 对象的指针。
    virtual const PixelBuffer* getPixelBuffer() const = 0;

    // requestClipboard() 会向某个客户端发请求，要它把剪贴板数据传
    // 过来。数据准备好后会回调 SDesktop::handleClipboardData()。
    virtual void requestClipboard() = 0;

    // announceClipboard() 把服务端剪贴板的变化告诉所有客户端。
    // 客户端之后可能通过 SDesktop::handleClipboardRequest() 来要
    // 剪贴板数据。
    virtual void announceClipboard(bool available) = 0;

    // sendClipboardData() 把剪贴板数据传给某个客户端。客户端通过
    // SDesktop::handleClipboardRequest() 来要剪贴板时就该调它。
    virtual void sendClipboardData(const char* data) = 0;

    // bell() 让服务端叫所有客户端都响一声。
    virtual void bell() = 0;

    // approveConnection() 在 SDesktop::queryConnection() 被调用之后
    // 某个时候调用，用来接受或拒绝这个连接。accept 为 true 表示接受，
    // 为 false 表示拒绝，拒绝时还可以给一个 reason 字符串。
    virtual void approveConnection(SConnection* client, bool accept,
                                   const char* reason = nullptr) = 0;

    // - 关掉所有当前连着的客户端，做法是对它们调 close() 并
    //   带上给定的 reason。
    virtual void closeClients(const char* reason) = 0;

    // getConnection() 取某个 Socket 对应的 SConnection。套接字不认识
    // 的话返回 null。
    virtual SConnection* getConnection(network::Socket* sock) = 0;

    // setCursor() 告诉服务端光标变了。cursorData 参数里是
    // width*height 组 rgba 四元组，alpha 未预乘。
    virtual void setCursor(int width, int height,
                           const core::Point& hotspot,
                           const uint8_t* cursorData) = 0;

    // setCursorPos() 告诉服务端光标当前的位置，以及这次变化是不是
    // 服务端自己发起的（比如另一个 X11 客户端调了 XWarpPointer()）。
    virtual void setCursorPos(const core::Point& p, bool warped) = 0;

    // setName() 告诉服务端该给客户端提供什么桌面标题
    virtual void setName(const char* name) = 0;

    // setLEDState() 告诉服务端锁定键的 LED 当前是什么状态
    virtual void setLEDState(unsigned int state) = 0;
  };
}
#endif
