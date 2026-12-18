/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright (C) 2011 D. R. Commander.  All Rights Reserved.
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

#include <limits>

#include <core/LogWriter.h>
#include <core/i18n.h>

#include <rdr/ZlibOutStream.h>

#include <zlib.h>

#undef ZLIBOUT_DEBUG

static core::LogWriter vlog("ZlibOutStream");

using namespace rdr;

ZlibOutStream::ZlibOutStream(OutStream* os, int compressLevel)
  : underlying(os), compressionLevel(compressLevel), newLevel(compressLevel)
{
  zs = new z_stream;
  zs->zalloc    = nullptr;
  zs->zfree     = nullptr;
  zs->opaque    = nullptr;
  zs->next_in   = nullptr;
  zs->avail_in  = 0;
  if (deflateInit(zs, compressLevel) != Z_OK) {
    delete zs;
    throw std::runtime_error(_("初始化 zlib 失败"));
  }
}

ZlibOutStream::~ZlibOutStream()
{
  try {
    flush();
  } catch (std::exception&) {
  }
  deflateEnd(zs);
  delete zs;
}

void ZlibOutStream::setUnderlying(OutStream* os)
{
  underlying = os;
  if (underlying)
    underlying->cork(corked);
}

void ZlibOutStream::setCompressionLevel(int level)
{
  if (level < -1 || level > 9)
    level = -1;                 // Z_DEFAULT_COMPRESSION

  newLevel = level;
}

void ZlibOutStream::flush()
{
  BufferedOutStream::flush();
  if (underlying != nullptr)
    underlying->flush();
}

void ZlibOutStream::cork(bool enable)
{
  BufferedOutStream::cork(enable);
  if (underlying != nullptr)
    underlying->cork(enable);
}

bool ZlibOutStream::flushBuffer()
{
  checkCompressionLevel();

  zs->next_in = sentUpTo;
  // avail_in 是 uInt（32 位无符号），窄化前先查上限——超了会让 zlib
  // 只处理前半段数据，输出与输入不一致。
  size_t pending = static_cast<size_t>(ptr - sentUpTo);
  if (pending > static_cast<size_t>(std::numeric_limits<uInt>::max()))
    throw std::runtime_error(_("待压缩数据过大"));
  zs->avail_in = static_cast<uInt>(pending);

#ifdef ZLIBOUT_DEBUG
  vlog.debug("Flush: avail_in %d",zs->avail_in);
#endif

  // （未暂缓时）把 zlib 编码器里的东西全逼出来
  deflate(corked ? Z_NO_FLUSH : Z_SYNC_FLUSH);

  sentUpTo = zs->next_in;

  return true;
}

void ZlibOutStream::deflate(int flush)
{
  int rc;

  if (!underlying)
    throw std::logic_error("ZlibOutStream: Underlying OutStream has not been set");

  if ((flush == Z_NO_FLUSH) && (zs->avail_in == 0))
    return;

  do {
    // chunk 与 zs->avail_out 同为 uInt，用来算这次实际写出的字节数
    // （chunk - zs->avail_out）。类型必须一致，否则减法会有隐式转换。
    uInt chunk;
    zs->next_out = underlying->getptr(1);
    // avail_out 是 uInt（32 位无符号），窄化前先查上限。
    if (underlying->avail() > static_cast<size_t>(std::numeric_limits<uInt>::max()))
      throw std::runtime_error(_("压缩输出缓冲区过大"));
    zs->avail_out = chunk = static_cast<uInt>(underlying->avail());

#ifdef ZLIBOUT_DEBUG
    vlog.debug("Calling deflate, avail_in %d, avail_out %d",
               zs->avail_in,zs->avail_out);
#endif

    rc = ::deflate(zs, flush);
    if (rc < 0) {
      // zlib 这货，刷两次就报错
      if ((rc == Z_BUF_ERROR) && (flush != Z_NO_FLUSH))
        break;

      throw std::runtime_error(_("压缩数据失败"));
    }

#ifdef ZLIBOUT_DEBUG
    vlog.debug("After deflate: %d bytes",
               zs->next_out-underlying->getptr());
#endif

    underlying->setptr(chunk - zs->avail_out);
  } while (zs->avail_out == 0);
}

void ZlibOutStream::checkCompressionLevel()
{
  int rc;

  if (newLevel != compressionLevel) {
#ifdef ZLIBOUT_DEBUG
    vlog.debug("Change: avail_in %d",zs->avail_in);
#endif

    // zlib 蠢得离谱。它在参数变化时会隐式刷一次，
    // 但这次刷不是那种把数据全逼出来的刷。而既然
    // 你没法再刷第二次，我们就没法在参数变化后
    // 把数据逼出来。所以这里得先老老实实刷一次。
    //
    deflate(Z_SYNC_FLUSH);

    rc = deflateParams (zs, newLevel, Z_DEFAULT_STRATEGY);
    if (rc < 0) {
      // 隐式的那次刷可能引发这个错误，是上面我们
      // 显式刷造成的。忽略它应该没事，
      // 因为第一次刷完状态应该就稳定了……
      if (rc != Z_BUF_ERROR)
        throw std::runtime_error(_("压缩数据失败"));
    }

    compressionLevel = newLevel;
  }
}
