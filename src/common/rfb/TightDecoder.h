/* Copyright (C) 2000-2003 Constantin Kaplinsky.  All Rights Reserved.
 * Copyright (C) 2011 D. R. Commander.  All Rights Reserved.
 * Copyright 2009-2022 Pierre Ossman for Cendio AB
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
#ifndef __RFB_TIGHTDECODER_H__
#define __RFB_TIGHTDECODER_H__

#include <rdr/ZlibInStream.h>

#include <vector>
#include <rfb/Decoder.h>

namespace rfb {

  class TightDecoder : public Decoder {

  public:
    TightDecoder();
    virtual ~TightDecoder();
    bool readRect(const core::Rect& r, rdr::InStream* is,
                  const ServerParams& server,
                  rdr::OutStream* os) override;
    bool doRectsConflict(const core::Rect& rectA,
                         const uint8_t* bufferA, size_t buflenA,
                         const core::Rect& rectB,
                         const uint8_t* bufferB, size_t buflenB,
                         const ServerParams& server) override;
    void decodeRect(const core::Rect& r, const uint8_t* buffer,
                    size_t buflen, const ServerParams& server,
                    ModifiablePixelBuffer* pb) override;

  private:
    uint32_t readCompact(rdr::InStream* is);

    void FilterGradient24(const uint8_t* inbuf, const PixelFormat& pf,
                          uint32_t* outbuf, int stride, const core::Rect& r);

    template<class T>
    void FilterGradient(const uint8_t* inbuf, const PixelFormat& pf,
                        T* outbuf, int stride, const core::Rect& r);

    template<class T>
    void FilterPalette(const T* palette, int palSize,
                       const uint8_t* inbuf, T* outbuf,
                       int stride, const core::Rect& r);

  private:
    enum {
      IDLE,
      FILL,
      JPEG,
      FILTER,
      PALETTE,
      PIXELS,
    } readState;
    int readPalSize;

    rdr::ZlibInStream zis[4];

    /* 中间像素缓冲。跨 decodeRect 调用复用，避免每帧重复分配。 */
    std::vector<uint8_t> pixbuf;

    /* FilterGradient 的渐变预测行缓冲。
       为什么是成员而不是函数级 static：static 是全进程共享的，
       两个 TightDecoder（两个连接、或多线程解码同一连接）同时进
       FilterGradient 会互相覆盖对方的行缓冲，解出来的像素是
       你我的混合——表现为花屏。改成成员，每个解码器实例一份；
       同一实例内的调用都在事件循环线程上，天然串行，无需加锁。 */
    std::vector<uint8_t> gradientPrevRow;
    std::vector<uint8_t> gradientThisRow;
  };
}

#endif
