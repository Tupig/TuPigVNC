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

#ifndef __VNCSERVER_MANAGED_LISTENER_H__
#define __VNCSERVER_MANAGED_LISTENER_H__

#include <winsock2.h>
#include <network/TcpSocket.h>
#include <rfb_win32/SocketManager.h>

namespace winvnc {

  // -=- ManagedListener
// 包装类：简化「在指定端口上监听套接字」的管理，
// 挂到 SocketManager 和 VNCServer 上。
// 按需重开套接字、重新配置过滤器和回调。
// 内部负责 Listeners 在 SocketManager 里的添加和移除。

  class ManagedListener {
  public:
    ManagedListener(rfb::win32::SocketManager* mgr);
    ~ManagedListener();
    
    void setServer(rfb::VNCServer* svr);
    void setPort(int port, bool localOnly=false);
    void setFilter(const char* filter);
    void setAddressChangeNotifier(rfb::win32::SocketManager::AddressChangeNotifier* acn);

    bool isListening();

  protected:
    void refresh();
    std::list<network::SocketListener*> sockets;
    network::TcpFilter* filter;
    rfb::win32::SocketManager* manager;
    rfb::win32::SocketManager::AddressChangeNotifier* addrChangeNotifier;
    rfb::VNCServer* server;
    int port;
    bool localOnly;
  };

};

#endif
