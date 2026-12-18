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

#include <stdio.h>
#include <string.h>
#include <errno.h>
#include <sys/time.h>
#ifdef _WIN32
#include <winsock2.h>
#define errorNumber WSAGetLastError()
#include <core/winerrno.h>
#else
#include <sys/types.h>
#include <sys/socket.h>
#include <unistd.h>
#define errorNumber errno
#endif

/* 老系统上 select() 在 sys/time.h 里 */
#ifdef HAVE_SYS_SELECT_H
#include <sys/select.h>
#endif

#include <core/Exception.h>
#include <limits>

#include <rdr/FdInStream.h>

using namespace rdr;

FdInStream::FdInStream(int fd_)
  : fd(fd_)
{
}

FdInStream::~FdInStream()
{
}


bool FdInStream::fillBuffer()
{
  size_t n = readFd((uint8_t*)end, availSpace());
  if (n == 0)
    return false;
  end += n;

  return true;
}

//
// readFd() 从文件描述符最多读给定的字节数到缓冲区。
// 一个字节都读不到就返回 0，否则返回读到的字节数。
//
// 除非 select() 说这个 fd 可读，否则它绝不调用 recv()——
// 这样它就能用在设成非阻塞的 fd 上。它还得应付
// select() 和 recv() 都可能返回 EINTR 这种烦人的情况。
//
//

size_t FdInStream::readFd(uint8_t* buf, size_t len)
{
  int n;
  do {
    fd_set fds;
    struct timeval tv;

    tv.tv_sec = tv.tv_usec = 0;

    FD_ZERO(&fds);
    FD_SET(fd, &fds);
    n = select(fd+1, &fds, nullptr, nullptr, &tv);
  } while (n < 0 && errorNumber == EINTR);

  if (n < 0)
    throw core::socket_error("select", errorNumber);

  if (n == 0)
    return 0;

  do {
    // recv 的长度参数在 Windows 上是 int。缓冲区超过 INT_MAX 时直接
    // 截断会读进错误的范围——这里明确拒绝，而不是让内核截。
    if (len > static_cast<size_t>(std::numeric_limits<int>::max()))
      throw core::socket_error("read buffer too large", errorNumber);
    n = ::recv(fd, (char*)buf, static_cast<int>(len), 0);
  } while (n < 0 && errorNumber == EINTR);

  if (n < 0)
    throw core::socket_error("read", errorNumber);
  if (n == 0)
    throw end_of_stream();

  return n;
}
