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
#define errorNumber WSAGetLastError()
#define SHUT_RD SD_RECEIVE
#define SHUT_WR SD_SEND
#define SHUT_RDWR SD_BOTH
#else
#define errorNumber errno
#define closesocket close
#include <sys/socket.h>
#include <unistd.h>
#include <signal.h>
#include <fcntl.h>
#include <errno.h>
#endif

#include <core/Exception.h>
#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>

#include <rdr/FdInStream.h>
#include <rdr/FdOutStream.h>

#include <network/Socket.h>

using namespace network;

static core::LogWriter vlog("Socket");

// -=- Socket 初始化
static bool socketsInitialised = false;
void network::initSockets() {
  if (socketsInitialised)
    return;
#ifdef WIN32
  WORD requiredVersion = MAKEWORD(2,0);
  WSADATA initResult;
  
  if (WSAStartup(requiredVersion, &initResult) != 0)
    throw core::socket_error(_("初始化 Winsock 失败"), errorNumber);
#else
  signal(SIGPIPE, SIG_IGN);
#endif
  socketsInitialised = true;
}

bool network::isSocketListening(int sock)
{
  int listening = 0;
  socklen_t listening_size = sizeof(listening);
  if (getsockopt(sock, SOL_SOCKET, SO_ACCEPTCONN,
                 (char *)&listening, &listening_size) < 0)
    return false;
  return listening != 0;
}

// 把平台套接字句柄转成 Socket 层用的 int。
//
// 不变量（可判定）：对任何能表示成 int 的句柄，返回值转回平台句柄后
// 与原句柄完全相等；超出 int 范围时抛异常，绝不返回被截断的值。
//
// 调用契约：本函数**不是**平台失败判定入口。调用方必须先按平台约定
// 判掉失败值（Windows 的 ::socket/::accept 返回 INVALID_SOCKET、POSIX
// 返回 -1），只有成功值才进来转换。四个调用点（Socket.cxx::accept、
// TcpSocket 构造、TcpListener 构造、findFreeTcpPort）都遵守这个顺序。
// 若失败值仍被传进来（例如调用方漏判），全 1 的 INVALID_SOCKET 或任何
// > INT_MAX 的值都会被下面的上界检查捕获抛 socket_error——这是最后
// 防线，不是常规路径。
//
// 为什么必须检查而不是直接 static_cast：Windows 上 SOCKET 是 64 位
// UINT_PTR，句柄值超出 int 范围时静默截断会让后续所有 socket 操作
// 作用在**别的**句柄上（可能是别的套接字），这类 bug 极难排查。
// 宁可明确失败，也不能拿着错句柄继续跑。
int network::socketHandleToInt(uintptr_t handle)
{
  // 上界：int 是 32 位有符号，最大 2^31-1。
  // uintptr_t 没有负数——不要在这里写「负数非法」，那是类型上不存在的
  // 分支；失败值 INVALID_SOCKET 是全 1（0xFFFF...F），与任何 > INT_MAX
  // 的值走同一条上界检查抛异常。
  constexpr uintptr_t kMaxInt = static_cast<uintptr_t>(INT_MAX);

  if (handle > kMaxInt)
    throw core::socket_error(
      core::format(_("套接字句柄超出 int 范围，无法安全保存：%llu"),
                   static_cast<unsigned long long>(handle)),
      errorNumber);

  return static_cast<int>(handle);
}

Socket::Socket(int fd)
  : instream(nullptr), outstream(nullptr),
    isShutdownRead_(false), isShutdownWrite_(false),
    queryConnection(false)
{
  initSockets();
  setFd(fd);
}

Socket::Socket()
  : instream(nullptr), outstream(nullptr),
    isShutdownRead_(false), isShutdownWrite_(false),
    queryConnection(false)
{
  initSockets();
}

Socket::~Socket()
{
  if (instream && outstream)
    closesocket(getFd());
  delete instream;
  delete outstream;
}

int Socket::getFd()
{
  return outstream->getFd();
}

void Socket::shutdownRead()
{
  instream->skip(instream->avail());

  isShutdownRead_ = true;
  ::shutdown(getFd(), SHUT_RD);
}

// if shutdownWrite() is overridden then the override MUST call on to here
void Socket::shutdownWrite()
{
  try {
    if (outstream->hasBufferedData()) {
      outstream->cork(false);
      outstream->flush();
      if (outstream->hasBufferedData())
        vlog.error(_("关闭时刷新剩余套接字数据失败"));
    }
  } catch (std::exception& e) {
    vlog.error(_("关闭时刷新剩余套接字数据失败：%s"),
               e.what());
  }

  isShutdownWrite_ = true;
  ::shutdown(getFd(), SHUT_WR);
}

bool Socket::isShutdownRead() const
{
  return isShutdownRead_;
}

bool Socket::isShutdownWrite() const
{
  return isShutdownWrite_;
}

void Socket::cork(bool enable)
{
  outstream->cork(enable);
}

// 接受这个 Socket 时，ConnectionFilter 里是不是有「?」
void Socket::setRequiresQuery()
{
  queryConnection = true;
}

bool Socket::requiresQuery() const
{
  return queryConnection;
}

void Socket::setFd(int fd)
{
#ifndef WIN32
  // - 默认情况下，exec() 时关掉 socket
  fcntl(fd, F_SETFD, FD_CLOEXEC);
#endif

  instream = new rdr::FdInStream(fd);
  outstream = new rdr::FdOutStream(fd);
  isShutdownRead_ = false;
  isShutdownWrite_ = false;
}

SocketListener::SocketListener(int fd_)
  : fd(fd_), filter(nullptr)
{
  initSockets();
}

SocketListener::SocketListener()
  : fd(-1), filter(nullptr)
{
  initSockets();
}

SocketListener::~SocketListener()
{
  if (fd != -1)
    closesocket(fd);
}

void SocketListener::shutdown()
{
#ifdef WIN32
  closesocket(fd);
  fd = -1;
#else
  ::shutdown(fd, SHUT_RDWR);
#endif
}

Socket* SocketListener::accept() {
  // Windows 上 accept 返回 SOCKET（64 位 UINT_PTR），失败值是
  // INVALID_SOCKET 而不是负数；POSIX 上返回 int，失败值是 -1。
  // 两种都要先判失败，再做窄化转换。
#ifdef WIN32
  SOCKET raw_sock = ::accept(fd, nullptr, nullptr);
  if (raw_sock == INVALID_SOCKET)
    throw core::socket_error(_("接受新连接失败"),
                             errorNumber);
  int new_sock = socketHandleToInt(reinterpret_cast<uintptr_t>(raw_sock));
#else
  int new_sock = ::accept(fd, nullptr, nullptr);
  if (new_sock < 0)
    throw core::socket_error(_("接受新连接失败"),
                             errorNumber);
#endif

  // 创建 socket 对象，并检查这个连接是否被允许
  Socket* s = createSocket(new_sock);
  if (filter && !filter->verifyConnection(s)) {
    delete s;
    return nullptr;
  }

  return s;
}

void SocketListener::listen(int sock)
{
  // - 把它设成监听 socket
  if (::listen(sock, 5) < 0) {
    int e = errorNumber;
    closesocket(sock);
    throw core::socket_error(
      _("将套接字设置为监听模式失败"), e);
  }

  fd = sock;
}
