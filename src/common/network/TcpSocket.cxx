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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#ifdef WIN32
//#include <io.h>
#include <winsock2.h>
#include <ws2tcpip.h>
#include <mstcpip.h>
#define errorNumber WSAGetLastError()
#else
#define errorNumber errno
#define closesocket close
#include <sys/socket.h>
#include <sys/select.h>
#include <arpa/inet.h>
#include <netinet/tcp.h>
#include <netdb.h>
#include <errno.h>
#include <fcntl.h>
#endif

#include <assert.h>
#include <ctype.h>
#include <limits>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#include <core/Configuration.h>
#include <core/Exception.h>
#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>

#include <network/TcpSocket.h>

#ifdef WIN32
#include <core/winerrno.h>
#endif

#ifndef INADDR_NONE
#define INADDR_NONE ((unsigned long)-1)
#endif
#ifndef INADDR_LOOPBACK
#define INADDR_LOOPBACK ((unsigned long)0x7F000001)
#endif

#ifndef IN6_ARE_ADDR_EQUAL
#define IN6_ARE_ADDR_EQUAL(a,b) \
  (memcmp ((const void*)(a), (const void*)(b), sizeof (struct in6_addr)) == 0)
#endif

// 老版本 Windows 和 OS X 上没有这个
#ifndef AI_NUMERICSERV
#define AI_NUMERICSERV 0
#endif

using namespace network;

static core::LogWriter vlog("TcpSocket");

/// 把 getaddrinfo 返回的 size_t 长度转成 socklen_t。
///
/// 不变量（可判定）：返回值必须等于入参的值；入参超出 socklen_t 范围
/// 时抛异常，绝不返回被截断的长度。
///
/// 为什么需要检查：ai_addrlen 是 size_t（64 位），而 getnameinfo 等
/// 函数的参数是 socklen_t（32 位）。地址结构的长度最多几百字节，实际
/// 永远够得下，但直接窄化会让编译器报 C4267，也掩盖了「万一有别处
/// 传了垃圾长度」的可能。显式转换 + 上限检查更诚实。
socklen_t network::toSockLen(size_t len)
{
  if (len > static_cast<size_t>(std::numeric_limits<socklen_t>::max()))
    throw core::socket_error(
      core::format(_("地址长度超出 socklen_t 范围：%llu"),
                   static_cast<unsigned long long>(len)),
      errorNumber);
  return static_cast<socklen_t>(len);
}

static core::BoolParameter
  UseIPv4("UseIPv4",
          _("传入和传出连接使用 IPv4"), true);
static core::BoolParameter
  UseIPv6("UseIPv6",
          _("传入和传出连接使用 IPv6"), true);

/* 隧道支持。 */
int network::findFreeTcpPort (void)
{
  int sock;
  struct sockaddr_in addr;
  memset(&addr, 0, sizeof(addr));
  addr.sin_family = AF_INET;
  addr.sin_addr.s_addr = INADDR_ANY;

  // 同上：Windows 返回 SOCKET 且失败值是 INVALID_SOCKET，
  // 必须先判失败再窄化。
#ifdef WIN32
  SOCKET raw_sock = socket(AF_INET, SOCK_STREAM, 0);
  if (raw_sock == INVALID_SOCKET)
    throw core::socket_error(_("创建套接字失败"), errorNumber);
  sock = socketHandleToInt(reinterpret_cast<uintptr_t>(raw_sock));
#else
  sock = socket (AF_INET, SOCK_STREAM, 0);
  if (sock < 0)
    throw core::socket_error(_("创建套接字失败"), errorNumber);
#endif

  addr.sin_port = 0;
  if (bind (sock, (struct sockaddr *)&addr, sizeof (addr)) < 0) {
    int err = errorNumber;
    closesocket (sock);
    throw core::socket_error(_("找不到空闲端口"), err);
  }

  socklen_t n = sizeof(addr);
  if (getsockname (sock, (struct sockaddr *)&addr, &n) < 0) {
    int err = errorNumber;
    closesocket (sock);
    throw core::socket_error(_("获取端口号失败"), err);
  }

  closesocket (sock);
  return ntohs(addr.sin_port);
}

static bool isAllSpace(const char *string) {
  if (string == nullptr)
    return false;
  while(*string != '\0') {
    if (! isspace(*string))
      return false;
    string++;
  }
  return true;
}

/* 把 socket 切到非阻塞 / 阻塞模式。非阻塞 connect 需要它。 */
static bool setNonBlocking(int sock, bool nonBlocking)
{
#ifdef WIN32
  u_long mode = nonBlocking ? 1 : 0;
  return ioctlsocket(sock, FIONBIO, &mode) == 0;
#else
  int flags = fcntl(sock, F_GETFL, 0);
  if (flags < 0)
    return false;
  if (nonBlocking)
    flags |= O_NONBLOCK;
  else
    flags &= ~O_NONBLOCK;
  return fcntl(sock, F_SETFL, flags) == 0;
#endif
}

/* 可中断的 TCP 建连。
   返回 0 成功；否则返回错误码（posix / win32 错误号）。

   为什么不用阻塞 connect：SYN 重传期间（对端不可达、防火墙静默丢包）
   阻塞 connect 会卡住十几到二十几秒，这期间调用方的「取消」按钮完全
   没反应——sock_ 还没赋值，requestStop() 里的 shutdown 也拿不到 fd。
   改成非阻塞 connect + 100ms 轮询，stopFlag 一置位就立刻放弃。 */
static int connectInterruptible(int sock, const struct sockaddr *addr,
                                socklen_t addrlen,
                                const std::atomic<bool> *stopFlag)
{
  if (stopFlag == nullptr) {
    /* 没有停止标志就保持原来的阻塞语义，避免给其他调用方引入行为变化。 */
    if (::connect(sock, addr, addrlen) == 0)
      return 0;
    return errorNumber;
  }

  if (!setNonBlocking(sock, true))
    return errorNumber;

  int err = 0;
  if (::connect(sock, addr, addrlen) != 0) {
    err = errorNumber;
#ifdef WIN32
    const int inProgress = WSAEWOULDBLOCK;
#else
    const int inProgress = EINPROGRESS;
#endif
    if (err != inProgress) {
      setNonBlocking(sock, false);
      return err;
    }

    /* 连上了还是失败了？成功看可写，失败看异常。
       *****
       Windows 的非阻塞 connect 成功通过 writefds 通知、**失败通过
       exceptfds 通知**。只传 wfds 的话，连接被拒（RST）时 select
       不会返回，会一直超时循环——对端明明立刻拒绝了，我们却要等
       用户取消或者超时。Windows 的 fd_set 是 socket 数组，同一个
       句柄可以同时放进两个集合，没有 POSIX 那种编号限制。
       *****
       POSIX 侧反过来只认 wfds（可写即可，失败时也是可写），但
       必须挡住 fd >= FD_SETSIZE 的情况：fd_set 是按描述符编号索引
       的定长位图，FD_SET 会写到栈上数组之外——进程打开文件较多时
       直接踩坏栈。超限时退回阻塞 connect（少见，但比崩强）。
       ***** */
#ifndef WIN32
    if (sock >= FD_SETSIZE) {
      setNonBlocking(sock, false);
      if (::connect(sock, addr, addrlen) == 0)
        return 0;
      return errorNumber;
    }
#endif

    while (!stopFlag->load()) {
      fd_set wfds;
      FD_ZERO(&wfds);
      FD_SET(static_cast<decltype(sock)>(sock), &wfds);
#ifdef WIN32
      fd_set efds;
      FD_ZERO(&efds);
      FD_SET(static_cast<decltype(sock)>(sock), &efds);
#endif

      struct timeval tv;
      tv.tv_sec = 0;
      tv.tv_usec = 100000;   /* 100ms：取消的最长响应延迟 */

#ifdef WIN32
      int n = select(0, nullptr, &wfds, &efds, &tv);
#else
      int n = select(sock + 1, nullptr, &wfds, nullptr, &tv);
#endif
      if (n < 0) {
        err = errorNumber;
#ifdef WIN32
        if (err == WSAEINTR)
          continue;
#else
        if (err == EINTR)
          continue;
#endif
        setNonBlocking(sock, false);
        return err;
      }
      if (n == 0)
        continue;   /* 超时：回到循环顶部检查停止标志 */

      int soError = 0;
      socklen_t len = sizeof(soError);
      if (getsockopt(sock, SOL_SOCKET, SO_ERROR,
                     reinterpret_cast<char *>(&soError), &len) != 0) {
        err = errorNumber;
        setNonBlocking(sock, false);
        return err;
      }
      if (soError != 0) {
        setNonBlocking(sock, false);
        return soError;
      }
      break;   /* 连上了 */
    }

    /* 循环因停止标志退出：用一个明确的错误码报告「被取消」。
       调用方（VncSession::connectTo）不需要区分，界面侧会在
       Connect 返回后检查取消令牌。 */
    if (stopFlag->load()) {
      setNonBlocking(sock, false);
#ifdef WIN32
      return WSAEINTR;
#else
      return EINTR;
#endif
    }
  }

  /* 后续协议读写必须回到阻塞模式，否则 FdInStream 会读到 EAGAIN。 */
  setNonBlocking(sock, false);
  return 0;
}

void network::getHostAndPort(const char* hi, std::string* host,
                             int* port, int basePort)
{
  const char* hostStart;
  const char* hostEnd;
  const char* portStart;

  if (hi == nullptr)
    throw std::invalid_argument("NULL host specified");

  // 去掉开头的空白
  while(isspace(*hi))
    hi++;

  assert(host);
  assert(port);

  if (hi[0] == '[') {
    hostStart = &hi[1];
    hostEnd = strchr(hostStart, ']');
    if (hostEnd == nullptr)
      throw std::runtime_error(_("主机名中存在不匹配的 ["));

    portStart = hostEnd + 1;
    if (isAllSpace(portStart))
      portStart = nullptr;
  } else {
    hostStart = &hi[0];
    hostEnd = strrchr(hostStart, ':');

    if (hostEnd == nullptr) {
      hostEnd = hostStart + strlen(hostStart);
      portStart = nullptr;
    } else {
      if ((hostEnd > hostStart) && (hostEnd[-1] == ':'))
        hostEnd--;
      portStart = strchr(hostStart, ':');
      if (portStart != hostEnd) {
        // 主机里又出现了冒号，这多半是 IPv6 地址
        hostEnd = hostStart + strlen(hostStart);
        portStart = nullptr;
      }
    }
  }

  // 退回到尾部空格之前
  // 必须先判空再解引用：hostEnd == hostStart 时若先求值 *(hostEnd - 1)，
  // 会读到缓冲区前一个字节（越界读）。
  while(hostEnd > hostStart && isspace(*(hostEnd - 1)))
    hostEnd--;

  if (hostStart == hostEnd)
    *host = "localhost";
  else
    *host = std::string(hostStart, hostEnd - hostStart);

  if (portStart == nullptr)
    *port = basePort;
  else {
    char* end;

    if (portStart[0] != ':')
      throw std::runtime_error(_("指定的端口无效"));

    // 不变量（可判定）：getHostAndPort 对任何输入产出的端口必须
    // ∈ [1,65535]；溢出（strtol 置 ERANGE 且返回 LONG_MAX 不报错）、
    // 负数、超范围的端口一律抛「指定的端口无效」，绝不静默回绕。
    // （与托管侧 HistoryStore.TryParseHostPort 同一规则。）
    // errno 必须在 strtol 之前清零——否则拿到上一次调用的残留值误判溢出。
    errno = 0;
    if (portStart[1] != ':')
      *port = strtol(portStart + 1, &end, 10);
    else
      *port = strtol(portStart + 2, &end, 10);
    if (*end != '\0' && ! isAllSpace(end))
      throw std::runtime_error(_("指定的端口无效"));
    if (errno == ERANGE || *port <= 0 || *port > 65535)
      throw std::runtime_error(_("指定的端口无效"));

    if ((portStart[1] != ':') && (*port < 100))
      *port += basePort;
    if (*port > 65535)
      throw std::runtime_error(_("指定的端口无效"));
  }
}

int network::getSockPort(int sock)
{
  vnc_sockaddr_t sa;
  socklen_t sa_size = sizeof(sa);
  if (getsockname(sock, &sa.u.sa, &sa_size) < 0)
    return 0;

  switch (sa.u.sa.sa_family) {
  case AF_INET6:
    return ntohs(sa.u.sin6.sin6_port);
  default:
    return ntohs(sa.u.sin.sin_port);
  }
}

// -=- TcpSocket（TCP 流 socket）

TcpSocket::TcpSocket(int sock) : Socket(sock)
{
  // 关掉 Nagle 算法，降低延迟
  enableNagles(false);
}

TcpSocket::TcpSocket(const char *host, int port,
                     const std::atomic<bool> *stopFlag)
{
  int sock, err, result;
  struct addrinfo *ai, *current, hints;

  // - 创建 socket

  memset(&hints, 0, sizeof(struct addrinfo));
  hints.ai_family = AF_UNSPEC;
  hints.ai_socktype = SOCK_STREAM;
  hints.ai_canonname = nullptr;
  hints.ai_addr = nullptr;
  hints.ai_next = nullptr;

  if ((result = getaddrinfo(host, nullptr, &hints, &ai)) != 0) {
    throw core::getaddrinfo_error(_("无法获取主机名的地址"),
                                  result);
  }

  sock = -1;
  err = 0;
  for (current = ai; current != nullptr; current = current->ai_next) {
    int family;
    vnc_sockaddr_t sa;
    socklen_t salen;
    char ntop[NI_MAXHOST];

    family = current->ai_family;

    switch (family) {
    case AF_INET:
      if (!UseIPv4)
        continue;
      break;
    case AF_INET6:
      if (!UseIPv6)
        continue;
      break;
    default:
      continue;
    }

    salen = toSockLen(current->ai_addrlen);
    memcpy(&sa, current->ai_addr, salen);

    if (family == AF_INET)
      sa.u.sin.sin_port = htons((u_short)port);
    else
      sa.u.sin6.sin6_port = htons((u_short)port);

    getnameinfo(&sa.u.sa, salen, ntop, sizeof(ntop), nullptr, 0, NI_NUMERICHOST);
    vlog.debug("Connecting to %s [%s] port %d", host, ntop, port);

    // socket() 在 Windows 上返回 SOCKET（64 位 UINT_PTR），失败值是
    // INVALID_SOCKET（不是负数）；POSIX 上返回 int，失败值是 -1。
    // 两种平台都要先判失败、再做窄化转换，不能靠「INVALID_SOCKET 转成
    // int 恰好是 -1」这种实现细节。
#ifdef WIN32
    SOCKET raw_sock = socket(family, SOCK_STREAM, 0);
    if (raw_sock == INVALID_SOCKET) {
      err = errorNumber;
      freeaddrinfo(ai);
      throw core::socket_error(_("创建套接字失败"), err);
    }
    sock = socketHandleToInt(reinterpret_cast<uintptr_t>(raw_sock));
#else
    sock = socket (family, SOCK_STREAM, 0);
    if (sock == -1) {
      err = errorNumber;
      freeaddrinfo(ai);
      throw core::socket_error(_("创建套接字失败"), err);
    }
#endif

  /* 尝试连接远端主机 */
    result = connectInterruptible(sock, &sa.u.sa, salen, stopFlag);
    if (result != 0) {
      err = result;
      vlog.debug("Failed to connect to address %s port %d: %d",
                 ntop, port, err);
      closesocket(sock);
      sock = -1;
      /* 停止标志已置位：后面的地址也不用再试了，直接收工，
         否则多地址（IPv4+IPv6）时会一个个等下去。 */
      if (stopFlag != nullptr && stopFlag->load())
        break;
    }

    if (result == 0)
      break;
  }

  freeaddrinfo(ai);

  if (sock == -1) {
    if (err == 0)
      throw std::runtime_error(
        _("找不到主机名的可用地址"));
    else
      throw core::socket_error(_("连接主机失败"), err);
  }

  // 正式接管这个 socket 的所有权
  setFd(sock);

  // 关掉 Nagle 算法，降低延迟
  enableNagles(false);
}

const char* TcpSocket::getPeerAddress() {
  vnc_sockaddr_t sa;
  socklen_t sa_size = sizeof(sa);

  if (getpeername(getFd(), &sa.u.sa, &sa_size) != 0) {
    vlog.error(_("获取套接字对方名称失败"));
    return _("（不适用）");
  }

  if (sa.u.sa.sa_family == AF_INET6) {
    static char buffer[INET6_ADDRSTRLEN + 2];
    int ret;

    buffer[0] = '[';

    ret = getnameinfo(&sa.u.sa, sizeof(sa.u.sin6),
                      buffer + 1, sizeof(buffer) - 2, nullptr, 0,
                      NI_NUMERICHOST);
    if (ret != 0) {
      vlog.error(_("无法将对方名称转换为字符串"));
      return _("（不适用）");
    }

    strcat(buffer, "]");

    return buffer;
  }

  if (sa.u.sa.sa_family == AF_INET) {
    char *name;

    name = inet_ntoa(sa.u.sin.sin_addr);
    if (name == nullptr) {
      vlog.error(_("无法将对方名称转换为字符串"));
      return _("（不适用）");
    }

    return name;
  }

  vlog.error(_("未知的地址族"));
  return _("（不适用）");
}

const char* TcpSocket::getPeerEndpoint() {
  static char buffer[INET6_ADDRSTRLEN + 2 + 32];
  vnc_sockaddr_t sa;
  socklen_t sa_size = sizeof(sa);
  int port;

  getpeername(getFd(), &sa.u.sa, &sa_size);

  if (sa.u.sa.sa_family == AF_INET6)
    port = ntohs(sa.u.sin6.sin6_port);
  else if (sa.u.sa.sa_family == AF_INET)
    port = ntohs(sa.u.sin.sin_port);
  else
    port = 0;

  sprintf(buffer, "%s::%d", getPeerAddress(), port);

  return buffer;
}

bool TcpSocket::enableNagles(bool enable) {
  int one = enable ? 0 : 1;
  if (setsockopt(getFd(), IPPROTO_TCP, TCP_NODELAY,
                 (char *)&one, sizeof(one)) < 0) {
    int e = errorNumber;
    vlog.error(_("设置 TCP_NODELAY 失败：%d"), e);
    return false;
  }
  return true;
}

bool TcpSocket::enableKeepAlive(bool enable) {
  int on = enable ? 1 : 0;
  if (setsockopt(getFd(), SOL_SOCKET, SO_KEEPALIVE,
                 (char *)&on, sizeof(on)) < 0) {
    int e = errorNumber;
    vlog.error(_("设置 SO_KEEPALIVE 失败：%d"), e);
    return false;
  }

#ifdef WIN32
  /* Windows 需要额外设置探测间隔（其他平台用系统默认值） */
  if (enable) {
    tcp_keepalive ka;
    ka.onoff = 1;
    ka.keepalivetime = 30000;     /* 30 秒空闲后开始探测 */
    ka.keepaliveinterval = 5000;  /* 探测间隔 5 秒 */
    DWORD bytes = 0;
    if (WSAIoctl(getFd(), SIO_KEEPALIVE_VALS, &ka, sizeof(ka),
                 nullptr, 0, &bytes, nullptr, nullptr) != 0) {
      vlog.error(_("设置心跳探测间隔失败：%d"), errorNumber);
      return false;
    }
  }
#endif

  return true;
}

TcpListener::TcpListener(int sock) : SocketListener(sock)
{
}

TcpListener::TcpListener(const struct sockaddr *listenaddr,
                         socklen_t listenaddrlen)
{
  int one = 1;
  vnc_sockaddr_t sa;
  int sock;

  // 同上：Windows 返回 SOCKET 且失败值是 INVALID_SOCKET，
  // 必须先判失败再窄化。
#ifdef WIN32
  SOCKET raw_sock = socket(listenaddr->sa_family, SOCK_STREAM, 0);
  if (raw_sock == INVALID_SOCKET)
    throw core::socket_error(_("创建套接字失败"), errorNumber);
  sock = socketHandleToInt(reinterpret_cast<uintptr_t>(raw_sock));
#else
  sock = socket (listenaddr->sa_family, SOCK_STREAM, 0);
  if (sock < 0)
    throw core::socket_error(_("创建套接字失败"), errorNumber);
#endif

  memcpy (&sa, listenaddr, listenaddrlen);
#ifdef IPV6_V6ONLY
  if (listenaddr->sa_family == AF_INET6) {
    if (setsockopt (sock, IPPROTO_IPV6, IPV6_V6ONLY, (char*)&one, sizeof(one))) {
      int e = errorNumber;
      closesocket(sock);
      throw core::socket_error(_("设置 IPV6_V6ONLY 失败"), e);
    }
  }
#endif /* defined(IPV6_V6ONLY) */

#ifdef FD_CLOEXEC
  // - 默认情况下，exec() 时关掉 socket
  fcntl(sock, F_SETFD, FD_CLOEXEC);
#endif

  // Windows 上 SO_REUSEADDR 是坏的。它允许绑定到一个
  // 已经有监听 socket 的端口上。SO_EXCLUSIVEADDRUSE
  // 也许能做到我们想要的，但要先研究一下。
#ifndef WIN32
  if (setsockopt(sock, SOL_SOCKET, SO_REUSEADDR,
                 (char *)&one, sizeof(one)) < 0) {
    int e = errorNumber;
    closesocket(sock);
    throw core::socket_error(_("设置 SO_REUSEADDR 失败"), e);
  }
#endif

  if (bind(sock, &sa.u.sa, listenaddrlen) == -1) {
    int e = errorNumber;
    closesocket(sock);
    throw core::socket_error(_("设置套接字地址失败"), e);
  }

  listen(sock);
}

Socket* TcpListener::createSocket(int fd_) {
  return new TcpSocket(fd_);
}

std::list<std::string> TcpListener::getMyAddresses() {
  struct addrinfo *ai, *current, hints;
  std::list<std::string> result;

  initSockets();

  memset(&hints, 0, sizeof(struct addrinfo));
  hints.ai_flags = AI_PASSIVE | AI_NUMERICSERV;
  hints.ai_family = AF_UNSPEC;
  hints.ai_socktype = SOCK_STREAM;
  hints.ai_canonname = nullptr;
  hints.ai_addr = nullptr;
  hints.ai_next = nullptr;

  // Windows 不接受 service 传 NULL，所以随便指定一个
  if ((getaddrinfo(nullptr, "1", &hints, &ai)) != 0)
    return result;

  for (current= ai; current != nullptr; current = current->ai_next) {
    char addr[INET6_ADDRSTRLEN];

    switch (current->ai_family) {
    case AF_INET:
      if (!UseIPv4)
        continue;
      break;
    case AF_INET6:
      if (!UseIPv6)
        continue;
      break;
    default:
      continue;
    }

    getnameinfo(current->ai_addr, toSockLen(current->ai_addrlen), addr, INET6_ADDRSTRLEN,
                nullptr, 0, NI_NUMERICHOST);

    result.push_back(addr);
  }

  freeaddrinfo(ai);

  return result;
}

int TcpListener::getMyPort() {
  return getSockPort(getFd());
}


void network::createLocalTcpListeners(std::list<SocketListener*> *listeners,
                                      int port)
{
  struct addrinfo ai[2];
  vnc_sockaddr_t sa[2];

  memset(ai, 0, sizeof(ai));
  memset(sa, 0, sizeof(sa));

  sa[0].u.sin.sin_family = AF_INET;
  sa[0].u.sin.sin_port = htons ((u_short)port);
  sa[0].u.sin.sin_addr.s_addr = htonl (INADDR_LOOPBACK);

  ai[0].ai_family = sa[0].u.sin.sin_family;
  ai[0].ai_addr = &sa[0].u.sa;
  ai[0].ai_addrlen = sizeof(sa[0].u.sin);
  ai[0].ai_next = &ai[1];

  sa[1].u.sin6.sin6_family = AF_INET6;
  sa[1].u.sin6.sin6_port = htons ((u_short)port);
  sa[1].u.sin6.sin6_addr = in6addr_loopback;

  ai[1].ai_family = sa[1].u.sin6.sin6_family;
  ai[1].ai_addr = &sa[1].u.sa;
  ai[1].ai_addrlen = sizeof(sa[1].u.sin6);
  ai[1].ai_next = nullptr;

  createTcpListeners(listeners, ai);
}

void network::createTcpListeners(std::list<SocketListener*> *listeners,
                                 const char *addr,
                                 int port)
{
  struct addrinfo *ai, hints;
  char service[16];
  int result;

  initSockets();

  memset(&hints, 0, sizeof(struct addrinfo));
  hints.ai_flags = AI_PASSIVE | AI_NUMERICSERV;
  hints.ai_family = AF_UNSPEC;
  hints.ai_socktype = SOCK_STREAM;
  hints.ai_canonname = nullptr;
  hints.ai_addr = nullptr;
  hints.ai_next = nullptr;

  snprintf (service, sizeof (service) - 1, "%d", port);
  service[sizeof (service) - 1] = '\0';
  if ((result = getaddrinfo(addr, service, &hints, &ai)) != 0)
    throw core::getaddrinfo_error(
      _("获取主机名地址失败"), result);

  try {
    createTcpListeners(listeners, ai);
  } catch(...) {
    freeaddrinfo(ai);
    throw;
  }

  freeaddrinfo(ai);
}

void network::createTcpListeners(std::list<SocketListener*> *listeners,
                                 const struct addrinfo *ai)
{
  const struct addrinfo *current;
  std::list<SocketListener*> new_listeners;

  initSockets();

  for (current = ai; current != nullptr; current = current->ai_next) {
    switch (current->ai_family) {
    case AF_INET:
      if (!UseIPv4)
        continue;
      break;

    case AF_INET6:
      if (!UseIPv6)
        continue;
      break;

    default:
      continue;
    }

    try {
      new_listeners.push_back(new TcpListener(current->ai_addr,
                                              toSockLen(current->ai_addrlen)));
    } catch (core::socket_error& e) {
      // 如果是因为接口或系统不支持这个地址族，就忽略
      //
      if (e.err != EADDRNOTAVAIL && e.err != EAFNOSUPPORT) {
        // 否则就报错
        while (!new_listeners.empty()) {
          delete new_listeners.back();
          new_listeners.pop_back();
        }
        throw;
      }
    }
  }

  listeners->splice (listeners->end(), new_listeners);
}


TcpFilter::TcpFilter(const char* spec) {
  std::vector<std::string> patterns;

  patterns = core::split(spec, ',');

  for (size_t i = 0; i < patterns.size(); i++) {
    if (!patterns[i].empty())
      filter.push_back(parsePattern(patterns[i].c_str()));
  }
}

TcpFilter::~TcpFilter() {
}


static bool
patternMatchIP(const TcpFilter::Pattern& pattern, vnc_sockaddr_t *sa) {
  switch (pattern.address.u.sa.sa_family) {
    unsigned long address;

  case AF_INET:
    if (sa->u.sa.sa_family != AF_INET)
      return false;

    address = sa->u.sin.sin_addr.s_addr;
    if (address == htonl (INADDR_NONE)) return false;
    return ((pattern.address.u.sin.sin_addr.s_addr &
             pattern.mask.u.sin.sin_addr.s_addr) ==
            (address & pattern.mask.u.sin.sin_addr.s_addr));

  case AF_INET6:
    if (sa->u.sa.sa_family != AF_INET6)
      return false;

    for (unsigned int n = 0; n < 16; n++) {
      unsigned int bits = (n + 1) * 8;
      unsigned int mask;
      if (pattern.prefixlen > bits)
        mask = 0xff;
      else {
        unsigned int lastbits = 0xff;
        lastbits <<= bits - pattern.prefixlen;
        mask = lastbits & 0xff;
      }

      if ((pattern.address.u.sin6.sin6_addr.s6_addr[n] & mask) !=
          (sa->u.sin6.sin6_addr.s6_addr[n] & mask))
        return false;

      if (mask < 0xff)
        break;
    }

    return true;

  case AF_UNSPEC:
    // 任意地址都匹配
    return true;

  default:
    break;
  }

  return false;
}

bool
TcpFilter::verifyConnection(Socket* s) {
  vnc_sockaddr_t sa;
  socklen_t sa_size = sizeof(sa);

  if (getpeername(s->getFd(), &sa.u.sa, &sa_size) != 0)
    return false;

  std::list<TcpFilter::Pattern>::iterator i;
  for (i=filter.begin(); i!=filter.end(); i++) {
    if (patternMatchIP(*i, &sa)) {
      switch ((*i).action) {
      case Accept:
        vlog.debug("ACCEPT %s", s->getPeerAddress());
        return true;
      case Query:
        vlog.debug("QUERY %s", s->getPeerAddress());
        s->setRequiresQuery();
        return true;
      case Reject:
        vlog.debug("REJECT %s", s->getPeerAddress());
        return false;
      }
    }
  }

  vlog.debug("[REJECT] %s", s->getPeerAddress());
  return false;
}


TcpFilter::Pattern TcpFilter::parsePattern(const char* p) {
  TcpFilter::Pattern pattern;

  std::vector<std::string> parts;
  int family;

  initSockets();

  parts = core::split(&p[1], '/');
  if (parts.size() > 2)
    throw std::runtime_error(_("指定的过滤器无效"));

  if (parts.empty() || parts[0].empty()) {
    // 匹配任意地址
    memset (&pattern.address, 0, sizeof (pattern.address));
    pattern.address.u.sa.sa_family = AF_UNSPEC;
    pattern.prefixlen = 0;
  } else {
    struct addrinfo hints;
    struct addrinfo *ai;
    int result;
    memset (&hints, 0, sizeof (hints));
    hints.ai_family = AF_UNSPEC;
    hints.ai_flags = AI_NUMERICHOST;

    // 去掉方括号（如果有）
    // 注意：parts 是按 '/' 拆分出的段列表，parts.size() 是段数，
    // 不是 parts[0] 的字符长度。用错会导致 ']' 永远删不掉。
    if (parts[0][0] == '[') {
      parts[0].erase(0, 1);
      if (!parts[0].empty() && parts[0][parts[0].size()-1] == ']')
        parts[0].erase(parts[0].size()-1, 1);
    }

    if ((result = getaddrinfo (parts[0].c_str(), nullptr, &hints, &ai)) != 0) {
      throw core::getaddrinfo_error(
        _("获取主机名地址失败"), result);
    }

    memcpy (&pattern.address.u.sa, ai->ai_addr, toSockLen(ai->ai_addrlen));
    freeaddrinfo (ai);

    family = pattern.address.u.sa.sa_family;

    if (parts.size() > 1) {
      if (family == AF_INET &&
          (parts[1].find('.') != std::string::npos)) {
        throw std::runtime_error(
          _("过滤器不再支持掩码，请改用前缀"));
      }

      pattern.prefixlen = (unsigned int) atoi(parts[1].c_str());
    } else {
      switch (family) {
      case AF_INET:
        pattern.prefixlen = 32;
        break;
      case AF_INET6:
        pattern.prefixlen = 128;
        break;
      default:
        throw std::runtime_error(_("未知的地址族"));
      }
    }
  }

  family = pattern.address.u.sa.sa_family;

  // prefixlen 是 unsigned int，比较右边的常量也要是 unsigned，
  // 否则 MSVC 报 C4018（有符号/无符号不匹配）。
  if (pattern.prefixlen > static_cast<unsigned int>(family == AF_INET ? 32 : 128))
    throw std::runtime_error(
      core::format(_("过滤器的前缀长度无效：%u"),
                   pattern.prefixlen));

  // 根据地址和前缀长度算出掩码
  memset (&pattern.mask, 0, sizeof (pattern.mask));
  switch (family) {
    unsigned long mask;
  case AF_INET:
    mask = 0;
    for (unsigned int i=0; i<pattern.prefixlen; i++)
      mask |= 1<<(31-i);
    pattern.mask.u.sin.sin_addr.s_addr = htonl(mask);
    break;

  case AF_INET6:
    for (unsigned int n = 0; n < 16; n++) {
      unsigned int bits = (n + 1) * 8;
      if (pattern.prefixlen > bits)
        pattern.mask.u.sin6.sin6_addr.s6_addr[n] = 0xff;
      else {
        unsigned int lastbits = 0xff;
        lastbits <<= bits - pattern.prefixlen;
        pattern.mask.u.sin6.sin6_addr.s6_addr[n] = lastbits & 0xff;
        break;
      }
    }
    break;
  case AF_UNSPEC:
    // 没有掩码要算
    break;
  default:
    ; /* not reached */
  }

  switch(p[0]) {
  case '+': pattern.action = TcpFilter::Accept; break;
  case '-': pattern.action = TcpFilter::Reject; break;
  case '?': pattern.action = TcpFilter::Query; break;
  };

  return pattern;
}

std::string TcpFilter::patternToStr(const TcpFilter::Pattern& p) {
  char addr[INET6_ADDRSTRLEN + 2];

  if (p.address.u.sa.sa_family == AF_INET) {
    getnameinfo(&p.address.u.sa, sizeof(p.address.u.sin),
                addr, sizeof(addr), nullptr, 0, NI_NUMERICHOST);
  } else if (p.address.u.sa.sa_family == AF_INET6) {
    addr[0] = '[';
    getnameinfo(&p.address.u.sa, sizeof(p.address.u.sin6),
                addr + 1, sizeof(addr) - 2, nullptr, 0, NI_NUMERICHOST);
    strcat(addr, "]");
  } else
    addr[0] = '\0';

  char action;
  switch (p.action) {
  case Accept: action = '+'; break;
  case Reject: action = '-'; break;
  default:
  case Query: action = '?'; break;
  };
  size_t resultlen = (1                   // action
                      + strlen (addr)     // address
                      + 1                 // slash
                      + 3                 // prefix length, max 128
                      + 1);               // terminating nul
  char* result = new char[resultlen];
  if (addr[0] == '\0')
    snprintf(result, resultlen, "%c", action);
  else
    snprintf(result, resultlen, "%c%s/%u", action, addr, p.prefixlen);

  std::string out = result;

  delete [] result;

  return out;
}
