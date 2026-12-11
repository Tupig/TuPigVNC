/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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
#ifndef __RFB_DECODER_H__
#define __RFB_DECODER_H__

#include <stddef.h>
#include <stdint.h>

namespace core {
  class Region;
  struct Rect;
}

namespace rdr {
  class InStream;
  class OutStream;
}

namespace rfb {

  class ServerParams;
  class ModifiablePixelBuffer;

  enum DecoderFlags {
    // 给「不需要任何特殊处理」的解码器用的常量
    DecoderPlain = 0,
    // 这个解码器的所有矩形都必须按顺序处理
    DecoderOrdered = 1 << 0,
    // 只有部分矩形必须按顺序处理，
    // 见 doesRectsConflict()
    DecoderPartiallyOrdered = 1 << 1,
  };

  class Decoder {
  public:
    Decoder(enum DecoderFlags flags);
    virtual ~Decoder();

    // 这些函数是单个解码器的主接口

    // readRect() 把给定矩形的数据从 InStream 转到 OutStream，
    // 中间可能做点变换，让它更好解。这个函数永远主线程串行调用。
    virtual bool readRect(const core::Rect& r, rdr::InStream* is,
                          const ServerParams& server, rdr::OutStream* os)=0;

    // 这些函数会从任意工作线程调用。
    // 调用期间会持锁，所以放心读写内部状态。

    // getAffectedRegion() 返回解这个矩形时会读到或写到帧缓冲的哪些
    // 部分。默认实现就是直接返回给定的矩形。
    virtual void getAffectedRegion(const core::Rect& rect, const uint8_t* buffer,
                                   size_t buflen, const ServerParams& server,
                                   core::Region* region);

    // doesRectsConflict() 判断两个矩形是不是必须按收到的顺序解码。
    // 只有置了 DecoderPartiallyOrdered 标志时才会调它。
    virtual bool doRectsConflict(const core::Rect& rectA,
                                 const uint8_t* bufferA,
                                 size_t buflenA,
                                 const core::Rect& rectB,
                                 const uint8_t* bufferB,
                                 size_t buflenB,
                                 const ServerParams& server);

    // decodeRect() 用给定缓冲里的数据解出给定矩形，画到
    // ModifiablePixelBuffer 上。PixelBuffer 的 PixelFormat 可能和
    // ConnParams 不一致，需要的转换由解码器自己负责。
    virtual void decodeRect(const core::Rect& r, const uint8_t* buffer,
                            size_t buflen, const ServerParams& server,
                            ModifiablePixelBuffer* pb)=0;

  public:
    static bool supported(int encoding);
    static Decoder* createDecoder(int encoding);

  public:
    const enum DecoderFlags flags;
  };

}

#endif
