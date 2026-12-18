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

// -=- Socket.h - 各种网络流/socket 的抽象基类

#ifndef __NETWORK_SOCKET_H__
#define __NETWORK_SOCKET_H__

#include <list>

#include <limits.h>
#include <stdint.h>

namespace rdr {
  class FdInStream;
  class FdOutStream;
}

namespace network {

  void initSockets();

  bool isSocketListening(int sock);

  /// 把平台套接字句柄转成 Socket 层用的 int。
  ///
  /// 为什么需要这个函数：Windows 上 SOCKET 是 UINT_PTR（64 位进程里是
  /// 8 字节），而本项目的 Socket 层沿用 TigerVNC 的设计，一律用 int
  /// 存 fd。直接赋值会触发 C4244 收窄告警；更重要的是，句柄值一旦
  /// 超出 int 范围就会被**静默截断**，后续所有操作都作用在错误的句柄上
  /// （可能是别的套接字），这类错误极难排查。
  ///
  /// 契约：对所有能表示成 int 的句柄，返回值必须等于原句柄的值；
  /// 对超出 int 范围的句柄，必须抛异常，绝不返回被截断的值。
  ///
  /// 不变量（可判定）：若返回值 fd2 非负，则把 fd2 转回平台句柄后
  /// 必须与传入的句柄完全相等；若抛出异常，则句柄值本就超出 int 范围。
  ///
  /// 参数用 uintptr_t 而不是 SOCKET：Socket.h 不直接依赖 winsock2.h，
  /// 免得每个包含它的文件都被迫拉进 Windows 头。
  int socketHandleToInt(uintptr_t handle);

  class Socket {
  public:
    Socket(int fd);
    virtual ~Socket();

    rdr::FdInStream &inStream() {return *instream;}
    rdr::FdOutStream &outStream() {return *outstream;}
    int getFd();

    void shutdownRead();
    void shutdownWrite();
    bool isShutdownRead() const;
    bool isShutdownWrite() const;

    void cork(bool enable);

    // socket 远端的信息
    virtual const char* getPeerAddress() = 0; // a string e.g. "192.168.0.1"
    virtual const char* getPeerEndpoint() = 0; // <address>::<port>

    // 接受这个 Socket 时，ConnectionFilter 里是不是有「?」
    void setRequiresQuery();
    bool requiresQuery() const;

  protected:
    Socket();

    void setFd(int fd);

  private:
    rdr::FdInStream* instream;
    rdr::FdOutStream* outstream;
    bool isShutdownRead_, isShutdownWrite_;
    bool queryConnection;
  };

  class ConnectionFilter {
  public:
    virtual bool verifyConnection(Socket* s) = 0;
    virtual ~ConnectionFilter() {}
  };

  class SocketListener {
  public:
    SocketListener(int fd);
    virtual ~SocketListener();

    // shutdown() 让 socket 不再接受新连接
    void shutdown();

    // accept() 如果有连接正在进来、且连接通过了过滤器
    // （如果装了过滤器），就返回一个新的 Socket 对象。
    // 否则返回 0。
    Socket* accept();

    virtual int getMyPort() = 0;

    // setFilter() 把指定的过滤器应用到所有新连接上
    void setFilter(ConnectionFilter* f) {filter = f;}
    int getFd() {return fd;}

  protected:
    SocketListener();

    void listen(int fd);

    // createSocket() 应该为给定的文件描述符创建正确类型的新 socket
    virtual Socket* createSocket(int fd) = 0;

  protected:
    int fd;
    ConnectionFilter* filter;
  };

}

#endif // __NETWORK_SOCKET_H__
