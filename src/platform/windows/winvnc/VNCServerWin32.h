/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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

#ifndef __VNCSERVER_WIN32_H__
#define __VNCSERVER_WIN32_H__

#include <condition_variable>
#include <mutex>

#include <winsock2.h>
#include <network/TcpSocket.h>
#include <rfb/VNCServerST.h>
#include <rfb_win32/RegConfig.h>
#include <rfb_win32/SDisplay.h>
#include <rfb_win32/SocketManager.h>

#include "QueryConnectDialog.h"
#include "ManagedListener.h"

namespace core {
    class Thread;
}

namespace winvnc {

  struct ListConnInfo;
  class STrayIconThread;

  class VNCServerWin32 : rfb::win32::QueryConnectionHandler,
                         rfb::win32::SocketManager::AddressChangeNotifier,
                         rfb::win32::RegConfig::Callback,
                         rfb::win32::EventHandler {
  public:
    VNCServerWin32();
    virtual ~VNCServerWin32();

  // 在当前线程里跑服务端
    int run();

  // 让 run() 调用返回
    // THREAD-SAFE
    void stop();

  // 判断有没有活跃的查看器
    // THREAD-SAFE
    bool isServerInUse() const {return isDesktopStarted;}

  // 连出去到指定的 VNC 查看器
    // THREAD-SAFE
    bool addNewClient(const char* client);

  // 断开所有连着的客户端
    // THREAD-SAFE
    bool disconnectClients(const char* reason=nullptr);

  // 用来通知 VNCServerST「用户的接受/拒绝询问完成了」
  // 从 AcceptConnectDialog 线程调用
    void queryConnectionComplete();

  // 配置设置从哪儿读
    static const char* RegConfigPath;

    bool getClientsInfo(ListConnInfo* LCInfo);

    bool setClientsStatus(ListConnInfo* LCInfo);

  protected:
  // QueryConnectionHandler 接口
  // 用来提示用户接受还是拒绝连接的放回调。
  // 在 VNCServerST 的「HOST」线程里回调
    void queryConnection(rfb::SConnection* conn) override;

  // SocketManager::AddressChangeNotifier 接口
  // 用来让托盘图标保持最新
    void processAddressChange() override;

  // RegConfig::Callback 接口
  // RegConfig 发现注册表变了就通过 EventManager 调它
    void regConfigChanged() override;

  // EventHandler 接口
  // 用来执行排队的命令
    void processEvent(HANDLE event) override;

    void getConnInfo(ListConnInfo * listConn);
    void setConnStatus(ListConnInfo* listConn);

  protected:
  // 在服务端线程里执行某个内部函数
    typedef enum {NoCommand, DisconnectClients, AddClient, QueryConnectionComplete, SetClientsStatus, GetClientsInfo} Command;
    bool queueCommand(Command cmd, const void* data, int len, bool wait=true);
    Command command;
    const void* commandData;
    int commandDataLen;
    std::mutex commandLock;
    std::condition_variable commandSig;
    rfb::win32::Handle commandEvent;
    rfb::win32::Handle sessionEvent;

  // VNCServerWin32 服务端内部状态
    rfb::win32::SDisplay desktop;
    rfb::VNCServerST vncServer;
    std::mutex runLock;
    DWORD thread_id;
    bool runServer;
    bool isDesktopStarted;
    rfb::win32::SocketManager sockMgr;
    rfb::win32::RegConfig config;

    ManagedListener rfbSock;
    STrayIconThread* trayIcon;

    QueryConnectDialog* queryConnectDialog;
  };

};

#endif
