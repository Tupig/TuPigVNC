/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright (c) 2012 University of Oslo.  All Rights Reserved.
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

// -=- UnixSocket.h - UNIX 流 socket 的基类。
// 这个头文件还定义了 UnixListener 类，用来
// 监听 UNIX 上进来的 socket 连接
//
// 注意：UnixSocket 和 UnixListener 类创建的
// 文件描述符，在操作系统支持的情况下都是
// close-on-exec 的。但用调用方传入的 fd
// 初始化的 UnixSocket 不是 close-on-exec。

#ifndef __NETWORK_UNIX_SOCKET_H__
#define __NETWORK_UNIX_SOCKET_H__

#include <network/Socket.h>

namespace network {

  class UnixSocket : public Socket {
  public:
    UnixSocket(int sock);
    UnixSocket(const char *name);

    const char* getPeerAddress() override;
    const char* getPeerEndpoint() override;
  };

  class UnixListener : public SocketListener {
  public:
    UnixListener(const char *listenaddr, int mode);
    virtual ~UnixListener();

    int getMyPort() override;

  protected:
    Socket* createSocket(int fd) override;
  };

}

#endif // __NETWORK_UNIX_SOCKET_H__
