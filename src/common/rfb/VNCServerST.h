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

// -=- VNCServerST.h

// 单线程的 VNCServer 实现

#ifndef __RFB_VNCSERVERST_H__
#define __RFB_VNCSERVERST_H__

#include <sys/time.h>

#include <core/Timer.h>

#include <rfb/VNCServer.h>
#include <rfb/Blacklist.h>
#include <rfb/Cursor.h>
#include <rfb/ScreenSet.h>

namespace rfb {

  class VNCSConnectionST;
  class ComparingUpdateTracker;
  class ListConnInfo;
  class PixelBuffer;
  class KeyRemapper;
  class SDesktop;

  class VNCServerST : public VNCServer,
                      public core::Timer::Callback {
  public:
    // -=- 构造函数

    //   创建一个对外提供指定桌面的服务端。
    VNCServerST(const char* name_, SDesktop* desktop_);
    virtual ~VNCServerST();


    // 从 VNCServer 覆写的方法

    // addSocket
    //   让服务端为这个套接字分配一套 RFB 协议管理结构，并初始化。
    bool addSocket(network::Socket* sock, bool outgoing=false,
                   AccessRights ar=AccessDefault) override;

    // removeSocket
    //   清理跟这个 Socket 相关的所有资源
    void removeSocket(network::Socket* sock) override;

    // getSockets() 取一份套接字列表。可以用它生成传给 select() 的
    // fd_set。
    void getSockets(std::list<network::Socket*>* sockets) override;

    // processSocketReadEvent
    //   从 Socket 再读一些 RFB 数据。处理过程中出错的话，会对 Socket
    //   调 shutdown()，调用方之后就会来调 removeSocket()。
    void processSocketReadEvent(network::Socket* sock) override;

    // processSocketWriteEvent
    //   把 Socket 上挂起的数据冲到网络上。
    void processSocketWriteEvent(network::Socket* sock) override;

    void blockUpdates() override;
    void unblockUpdates() override;
    uint64_t getMsc() override;
    void queueMsc(uint64_t target) override;
    void setPixelBuffer(PixelBuffer* pb, const ScreenSet& layout) override;
    void setPixelBuffer(PixelBuffer* pb) override;
    void setScreenLayout(const ScreenSet& layout) override;
    const PixelBuffer* getPixelBuffer() const override { return pb; }

    void requestClipboard() override;
    void announceClipboard(bool available) override;
    void sendClipboardData(const char* data) override;

    void approveConnection(SConnection* conn, bool accept,
                           const char* reason) override;
    void closeClients(const char* reason) override {closeClients(reason, nullptr);}
    SConnection* getConnection(network::Socket* sock) override;

    void add_changed(const core::Region& region) override;
    void add_copied(const core::Region& dest,
                    const core::Point& delta) override;
    void setCursor(int width, int height, const core::Point& hotspot,
                   const uint8_t* data) override;
    void setCursorPos(const core::Point& p, bool warped) override;
    void setName(const char* name_) override;
    void setLEDState(unsigned state) override;

    void bell() override;

    // 只属于 VNCServerST 的方法

    // 取当前服务端状态的方法

    const ScreenSet& getScreenLayout() const { return screenLayout; }
    const Cursor* getCursor() const { return cursor; }
    const core::Point& getCursorPos() const { return cursorPos; }
    const char* getName() const { return name.c_str(); }
    unsigned getLEDState() const { return ledState; }
    bool isDesktopReady() const { return desktopStarted; }

    // 事件处理
    void keyEvent(uint32_t keysym, uint32_t keycode, bool down);
    void pointerEvent(VNCSConnectionST* client,
                      const core::Point& pos, uint16_t buttonMask);

    void handleClipboardRequest(VNCSConnectionST* client);
    void handleClipboardAnnounce(VNCSConnectionST* client, bool available);
    void handleClipboardData(VNCSConnectionST* client, const char* data);

    unsigned int setDesktopSize(VNCSConnectionST* requester,
                                int fb_width, int fb_height,
                                const ScreenSet& layout);

    // closeClients() 关掉所有 RFB 会话，除了指定的那个（如果有），
    // 并把关闭原因记进日志。
    void closeClients(const char* reason, network::Socket* sock);

    // queryConnection() 做几个基础检查，然后把请求转给桌面。
    void queryConnection(VNCSConnectionST* client);

    // 客户端完成握手、可以做正常通信时，VNCSConnectionST 实例会调
    // clientReady()。
    void clientReady(VNCSConnectionST* client, bool shared);

    // 估计还有多久会把新更新推给客户端
    int msToNextUpdate();

    // 帧缓冲里已经改了、但还没准备好发给客户端的那部分
    core::Region getPendingRegion();

    // getRenderedCursor() 返回服务端渲染光标缓冲的当前版本
    const RenderedCursor* getRenderedCursor();

  protected:

    // 定时器回调
    void handleTimeout(core::Timer* t) override;

    // - 内部方法

    void startDesktop();
    void stopDesktop();
    void checkDesktopReady();
    void desktopReady();

    // - 看看有多少客户端已经认证过了。
    int authClientCount();

    bool needRenderedCursor();
    void startFrameClock();
    void stopFrameClock();
    void writeUpdate();

    bool getComparerState();

  protected:
    Blacklist blacklist;

    SDesktop* desktop;
    bool desktopStarted;
    bool desktopStarting;
    int blockCounter;
    PixelBuffer* pb;
    ScreenSet screenLayout;
    unsigned int ledState;

    std::string name;

    std::list<VNCSConnectionST*> clients;
    VNCSConnectionST* pointerClient;
    VNCSConnectionST* clipboardClient;
    std::list<VNCSConnectionST*> clipboardRequestors;

    time_t pointerClientTime;

    ComparingUpdateTracker* comparer;

    core::Point cursorPos;
    Cursor* cursor;
    RenderedCursor renderedCursor;
    bool renderedCursorInvalid;

    KeyRemapper* keyRemapper;

    core::Timer idleTimer;
    core::Timer disconnectTimer;
    core::Timer connectTimer;

    uint64_t msc, queuedMsc;
    core::Timer frameTimer;
  };

};

#endif

