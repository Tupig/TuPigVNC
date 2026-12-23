/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2020 Pierre Ossman for Cendio AB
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

#include <assert.h>

#include <core/i18n.h>
#include <core/string.h>

#include <rdr/BufferedInStream.h>

using namespace rdr;

static const size_t DEFAULT_BUF_SIZE = 8192;
static const size_t MAX_BUF_SIZE = 32 * 1024 * 1024;

BufferedInStream::BufferedInStream()
  : bufSize(DEFAULT_BUF_SIZE), offset(0)
{
  ptr = end = start = new uint8_t[bufSize];
  gettimeofday(&lastSizeCheck, nullptr);
  peakUsage = 0;
}

BufferedInStream::~BufferedInStream()
{
  delete [] start;
}

size_t BufferedInStream::pos()
{
  return offset + ptr - start;
}

void BufferedInStream::ensureSpace(size_t needed)
{
  struct timeval now;

  // 给定参数是所需的空闲空间，但分配时
  // 需要知道总共需要多少空间，包括
  // 缓冲区已有的数据
  needed += avail();

  if (needed > bufSize) {
    size_t newSize;
    uint8_t* newBuffer;

    if (needed > MAX_BUF_SIZE)
      throw std::runtime_error(core::format(
        _("缓冲区大小 %lu 字节超过最大值 %lu 字节"),
        (long unsigned)needed, (long unsigned)MAX_BUF_SIZE));

    newSize = DEFAULT_BUF_SIZE;
    while (newSize < needed)
      newSize *= 2;

    newBuffer = new uint8_t[newSize];
    memcpy(newBuffer, ptr, end - ptr);
    delete [] start;
    bufSize = newSize;

    offset += ptr - start;
    end = newBuffer + (end - ptr);
    ptr = start = newBuffer;

    gettimeofday(&lastSizeCheck, nullptr);
    peakUsage = needed;
  }

  if (needed > peakUsage)
    peakUsage = needed;

  // 是否需要缩小过大的缓冲区？
  gettimeofday(&now, nullptr);
  if ((avail() == 0) && (bufSize > DEFAULT_BUF_SIZE) &&
      ((now.tv_sec < lastSizeCheck.tv_sec) ||
       (now.tv_sec > (lastSizeCheck.tv_sec + 5)))) {
    if (peakUsage < (bufSize / 2)) {
      size_t newSize;

      newSize = DEFAULT_BUF_SIZE;
      while (newSize < peakUsage)
        newSize *= 2;

      // 缓冲区已空（avail()==0，即 end==ptr），直接重置所有内容。
      //
      // ⚠️ **必须先把「已读但未归位」的字节数累加进 offset**（2026-12-23 修）：
      // 缩容把 ptr 归位到 start，ptr - start 于是归零；那部分字节没被
      // 累加，pos()（= offset + ptr - start）就会**少算**，缩容后
      // pos() 直接归零（实测：读 8192 字节后缩容，pos() 从 8192 变 0）。
      //
      // 为什么这里容易漏：本文件有三处搬移逻辑——扩容分支（:81）与
      // 「移动数据」分支（:118）都做了 `offset += ptr - start;`，
      // 只有缩容分支漏了。同一件事两处做一处不做，读代码时极易看漏。
      //
      // 不变量（可判定）：**pos() 在任何操作前后必须连续**——它等于
      // 「已经从流里取走的字节总数」，不能因为内部缓冲区重排而变。
      offset += ptr - start;
      delete [] start;
      ptr = end = start = new uint8_t[newSize];
      bufSize = newSize;
    }

    gettimeofday(&lastSizeCheck, nullptr);
    peakUsage = needed;
  }

  // 是否需要移动数据？
  if ((bufSize - (ptr - start)) < needed) {
    memmove(start, ptr, end - ptr);

    offset += ptr - start;
    end -= ptr - start;
    ptr = start;
  }
}

bool BufferedInStream::overrun(size_t needed)
{
  // 确保 fillBuffer() 有空间容纳全部请求的数据
  assert(needed > avail());
  ensureSpace(needed - avail());

  while (avail() < needed) {
    if (!fillBuffer())
      return false;
  }

  return true;
}
