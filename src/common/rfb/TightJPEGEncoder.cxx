/* Copyright (C) 2000-2003 Constantin Kaplinsky.  All Rights Reserved.
 * Copyright (C) 2011 D. R. Commander.  All Rights Reserved.
 * Copyright 2014 Pierre Ossman for Cendio AB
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

#include <rdr/OutStream.h>
#include <rfb/encodings.h>
#include <rfb/SConnection.h>
#include <rfb/PixelBuffer.h>
#include <rfb/TightJPEGEncoder.h>
#include <rfb/TightConstants.h>

using namespace rfb;

TightJPEGEncoder::TightJPEGEncoder(SConnection* conn_) :
  Encoder(conn_, encodingTight,
          (EncoderFlags)(EncoderUseNativePF | EncoderLossy),
          (unsigned int)-1, 9)
{
}

TightJPEGEncoder::~TightJPEGEncoder()
{
}

bool TightJPEGEncoder::isSupported()
{
  if (!conn->client.supportsEncoding(encodingTight))
    return false;

  // JPEG 其实不在乎像素格式，但规范要求至少 16 位深
  if (conn->client.pf().bpp < 16)
    return false;

  // 这几个里任意一个都表示支持 JPEG
  if (conn->client.qualityLevel != -1)
    return true;
  if (conn->client.fineQualityLevel != -1)
    return true;
  if (conn->client.subsampling != -1)
    return true;

  // 支持 Tight，但不支持 JPEG
  return false;
}

void TightJPEGEncoder::setQualityLevel(int level)
{
  jc.setQualityLevel(level);
}

void TightJPEGEncoder::setFineQualityLevel(int quality, int subsampling)
{
  jc.setFineQualityLevel(quality, subsampling);
}

int TightJPEGEncoder::getQualityLevel()
{
  return jc.getQualityLevel();
}

void TightJPEGEncoder::writeRect(const PixelBuffer* pb,
                                 const Palette& /*palette*/)
{
  const uint8_t* buffer;
  int stride;

  rdr::OutStream* os;

  buffer = pb->getBuffer(pb->getRect(), &stride);

  jc.clear();
  jc.compress(buffer, stride, pb->getRect(), pb->getPF());

  os = conn->getOutStream();

  os->writeU8(tightJpeg << 4);

  writeCompact(static_cast<int>(jc.length()), os);
  os->writeBytes(jc.data(), jc.length());
}

void TightJPEGEncoder::writeSolidRect(int width, int height,
                                      const PixelFormat& pf,
                                      const uint8_t* colour)
{
  // FIXME: 在 JPEG 压缩器里加个捷径处理这种情况，别走那个
  //        慢得要死的默认后备路径。
  Encoder::writeSolidRect(width, height, pf, colour);
}

void TightJPEGEncoder::writeCompact(uint32_t value, rdr::OutStream* os)
{
  // 从 TightEncoder 抄过来的，只为这点东西就继承太小题大做了
  uint8_t b;

  b = value & 0x7F;
  if (value <= 0x7F) {
    os->writeU8(b);
  } else {
    os->writeU8(b | 0x80);
    b = value >> 7 & 0x7F;
    if (value <= 0x3FFF) {
      os->writeU8(b);
    } else {
      os->writeU8(b | 0x80);
      os->writeU8(value >> 14 & 0xFF);
    }
  }
}
