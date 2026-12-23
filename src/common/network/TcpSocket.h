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

// -=- TcpSocket.h - TCP 流 socket 的基类。
// 这个头文件还定义了 TcpListener 类，用来
// 监听 TCP 上进来的 socket 连接
//
// 注意：TcpSocket 和 TcpListener 类创建的
// 文件描述符，在操作系统支持的情况下都是
// close-on-exec 的。但用调用方传入的 fd
// 初始化的 TcpSocket 不是 close-on-exec。

#ifndef __NETWORK_TCP_SOCKET_H__
#define __NETWORK_TCP_SOCKET_H__

#include <network/Socket.h>

#ifdef WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#else
#include <sys/socket.h> /* for socklen_t */
#include <netinet/in.h> /* for struct sockaddr_in */
#endif

#include <atomic>
#include <list>
#include <string>

/* 隧道支持。 */
#define TUNNEL_PORT_OFFSET 5500

namespace network {

/// 把 size_t 长度安全窄化为 socklen_t（32 位）。
///
/// 契约：对所有 ≤ socklen_t 最大值的长度，返回值必须**逐位相等**；
/// 对超出该范围的长度，必须抛异常，绝不返回被截断的值。
///
/// 不变量（可判定）：返回值转回 size_t 后必须与入参完全相等；
/// 若抛出异常，则入参本就超出 socklen_t 范围。
///
/// 为什么公开（而不是留在 .cxx 里当 static）：宽度窄化这类错误
/// **静默截断**，编译器不报错、运行时也不炸——只有把它变成可测的
/// 公开函数，才能用属性测试穷举「漏掉检查」这类错误。
/// 这与 socketHandleToInt（Socket.h）是同一思路。
///
/// 参数用 size_t 而非 socklen_t：调用点传的都是 ai_addrlen（size_t）。
socklen_t toSockLen(size_t len);


  /* 隧道支持。 */
  int findFreeTcpPort (void);

  void getHostAndPort(const char* hi, std::string* host,
                      int* port, int basePort=5900);

  int getSockPort(int sock);

  class TcpSocket : public Socket {
  public:
    TcpSocket(int sock);
    /* stopFlag 非空时，TCP 建连走非阻塞模式并每 100ms 检查一次，
       置位后立刻放弃连接。默认 nullptr 保持原阻塞语义。

       为什么需要：阻塞 connect() 卡在 SYN 重传时（对端不可达、防火墙
       丢包）任何用户操作都打断不了，Windows 上要干等约 21 秒。
       界面上的「取消」于是毫无反应。 */
    TcpSocket(const char *name, int port,
              const std::atomic<bool> *stopFlag = nullptr);

    const char* getPeerAddress() override;
    const char* getPeerEndpoint() override;

    /* 开启 TCP 保活，用于检测半开连接（网络闪断、NAT 超时）。
     * 默认 30 秒空闲后开始探测，探测间隔 5 秒。 */
    bool enableKeepAlive(bool enable);

  protected:
    bool enableNagles(bool enable);
  };

  class TcpListener : public SocketListener {
  public:
    TcpListener(const struct sockaddr *listenaddr, socklen_t listenaddrlen);
    TcpListener(int sock);

    int getMyPort() override;

    static std::list<std::string> getMyAddresses();

  protected:
    Socket* createSocket(int fd) override;
  };

  void createLocalTcpListeners(std::list<SocketListener*> *listeners,
                               int port);
  void createTcpListeners(std::list<SocketListener*> *listeners,
                          const char *addr,
                          int port);
  void createTcpListeners(std::list<SocketListener*> *listeners,
                          const struct addrinfo *ai);

  typedef struct vnc_sockaddr {
    union {
      sockaddr     sa;
      sockaddr_in  sin;
      sockaddr_in6 sin6;
    } u;
  } vnc_sockaddr_t;

  class TcpFilter : public ConnectionFilter {
  public:
    TcpFilter(const char* filter);
    virtual ~TcpFilter();

    bool verifyConnection(Socket* s) override;

    typedef enum {Accept, Reject, Query} Action;
    struct Pattern {
      Action action;
      vnc_sockaddr_t address;
      unsigned int prefixlen;

      vnc_sockaddr_t mask; // computed from address and prefix
    };
    static Pattern parsePattern(const char* s);
    static std::string patternToStr(const Pattern& p);
  protected:
    std::list<Pattern> filter;
  };

}

#endif // __NETWORK_TCP_SOCKET_H__
