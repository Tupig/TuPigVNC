/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011 Pierre Ossman for Cendio AB
 * Copyright 2017 Peter Astrand <astrand@cendio.se> for Cendio AB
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
#ifdef _WIN32
#include <winsock2.h>
#define errorNumber WSAGetLastError()
#include <core/winerrno.h>
#else
#include <sys/types.h>
#include <unistd.h>
#include <sys/time.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#define errorNumber errno
#endif

/* 老系统上 select() 在 sys/time.h 里 */
#ifdef HAVE_SYS_SELECT_H
#include <sys/select.h>
#endif

#include <core/Exception.h>
#include <core/time.h>

#include <limits>

#include <rdr/FdOutStream.h>

using namespace rdr;

FdOutStream::FdOutStream(int fd_)
#ifdef TCP_CORK
  : BufferedOutStream(false),
#else
  : BufferedOutStream(true),
#endif
  fd(fd_)
{
  gettimeofday(&lastWrite, nullptr);
}

FdOutStream::~FdOutStream()
{
}

unsigned FdOutStream::getIdleTime()
{
  return core::msSince(&lastWrite);
}

void FdOutStream::cork(bool enable)
{
  BufferedOutStream::cork(enable);

#ifdef TCP_CORK
  int one = enable ? 1 : 0;
  setsockopt(fd, IPPROTO_TCP, TCP_CORK, (char *)&one, sizeof(one));
#endif
}

bool FdOutStream::flushBuffer()
{
  size_t n = writeFd(sentUpTo, ptr - sentUpTo);
  if (n == 0)
    return false;

  sentUpTo += n;

  return true;
}

//
// writeFd() 从缓冲区往文件描述符最多写给定的字节数。
// 它返回写出去的字节数。
//
// 除非 select() 说这个 fd 可写，否则它绝不调用 send()——
// 这样它就能用在设成非阻塞的 fd 上。它还得应付
// select() 和 send() 都可能返回 EINTR 这种烦人的情况。
//

size_t FdOutStream::writeFd(const uint8_t* data, size_t length)
{
  int n;

  do {
    fd_set fds;
    struct timeval tv;

    tv.tv_sec = tv.tv_usec = 0;

    FD_ZERO(&fds);
    FD_SET(fd, &fds);
    n = select(fd+1, nullptr, &fds, nullptr, &tv);
  } while (n < 0 && errorNumber == EINTR);

  if (n < 0)
    throw core::socket_error("select", errorNumber);

  if (n == 0)
    return 0;

  do {
    // select 只保证你写 SO_SNDLOWAT 个字节不会阻塞，
    // 这个值通常是 1。所以尽量用 MSG_DONTWAIT
    // 来避免阻塞。
    //
    // send 的长度参数在 Windows 上是 int；超过 INT_MAX 直接截断会
    // 只发一部分数据，调用方却以为全发出去了——这里明确拒绝。
    if (length > static_cast<size_t>(std::numeric_limits<int>::max()))
      throw core::socket_error("write buffer too large", errorNumber);
    int sendLen = static_cast<int>(length);
#ifndef MSG_DONTWAIT
    n = ::send(fd, (const char*)data, sendLen, 0);
#else
    n = ::send(fd, (const char*)data, sendLen, MSG_DONTWAIT);
#endif
  } while (n < 0 && (errorNumber == EINTR));

  if (n < 0)
    throw core::socket_error("write", errorNumber);

  gettimeofday(&lastWrite, nullptr);

  return n;
}
