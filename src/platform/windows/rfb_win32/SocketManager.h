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

// -=- SocketManager.h

// Win32 的套接字管理类。
// 构造时传一个 network::SocketListener 和一个 rfb::VNCServer。
// 用 WSAAsyncSelect 拿到网络连接尝试的通知。收到进来的连接时，
// 管理器会调 rfb::VNCServer::addClient()。addClient 返回 true 的话，
// 管理器就登记对这个套接字的网络事件感兴趣，并调
// rfb::VNCServer::processSocketEvent()。

#ifndef __RFB_WIN32_SOCKET_MGR_H__
#define __RFB_WIN32_SOCKET_MGR_H__

#include <map>
#include <rfb_win32/EventManager.h>

namespace network {
  class SocketListener;
  class Socket;
}

namespace rfb {
  class VNCServer;

  namespace win32 {

    class SocketManager : public EventManager, EventHandler {
    public:
      SocketManager();
      virtual ~SocketManager();

  // AddressChangeNotifier 回调接口
  // 实现了它的对象传给 addListener 之后，只要 SocketListener 的
  // 地址列表变了就会调它
      class AddressChangeNotifier {
      public:
        virtual ~AddressChangeNotifier() {}
        virtual void processAddressChange() = 0;
      };

  // 添加一个监听套接字。进来的连接会加进给的
      // VNCServer.
      void addListener(network::SocketListener* sock_,
                       VNCServer* srvr,
                       AddressChangeNotifier* acn = nullptr);

  // 移除并删除一个监听套接字。
      void remListener(network::SocketListener* sock);

  // 添加一个已经连好的套接字。套接字事件会触发调给的那个
  // VNCServer。这个套接字**必须已经**在 VNCServer 里登记过了。
      void addSocket(network::Socket* sock_, VNCServer* srvr, bool outgoing=true);

      bool getDisable(VNCServer* srvr);
      void setDisable(VNCServer* srvr, bool disable);

    protected:
      int checkTimeouts() override;
      void processEvent(HANDLE event) override;
      virtual void remSocket(network::Socket* sock);

      struct ConnInfo {
        network::Socket* sock;
        VNCServer* server;
      };
      struct ListenInfo {
        network::SocketListener* sock;
        VNCServer* server;
        AddressChangeNotifier* notifier;
        bool disable;
      };
      std::map<HANDLE, ListenInfo> listeners;
      std::map<HANDLE, ConnInfo> connections;
   };

  }

}

#endif
