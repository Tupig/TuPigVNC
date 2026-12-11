/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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
//
// PixelFormat——表示像素格式的结构体。里面还有一些跟流读写有关的
// 实用方法。跟其他格式之间的转换也由这个类负责。我们说的表示形式
// 有三种：
//
// a) Pixels - 按本 PixelFormat 对象指定的格式，用无符号原生整数表示。
// b) Buffer - 跟 Pixels 一样，但按合适的字节流格式排。这里会涉及
//             字节序转换和填充。
// c) RGB - 按红、绿、蓝顺序排列的 8 位字节流。
//

#ifndef __RFB_PIXELFORMAT_H__
#define __RFB_PIXELFORMAT_H__

#include <stdint.h>

namespace rdr { class InStream; class OutStream; }

namespace rfb {

  typedef uint32_t Pixel; // must be big enough to hold any pixel value

  class PixelFormat {
  public:
    PixelFormat(int b, int d, bool e, bool t,
                int rm, int gm, int bm, int rs, int gs, int bs);
    PixelFormat();

    // 检查两个格式的缓冲表示是否完全一致。
    // 它们的像素表示、字节序或真彩色状态可能还是不一样。
    bool operator==(const PixelFormat& other) const;
    bool operator!=(const PixelFormat& other) const;

    void read(rdr::InStream* is);
    void write(rdr::OutStream* os) const;

    bool is888(void) const;
    bool isBigEndian(void) const;
    bool isLittleEndian(void) const;

    inline Pixel pixelFromBuffer(const uint8_t* buffer) const;
    inline void bufferFromPixel(uint8_t* buffer, Pixel pixel) const;

    inline Pixel pixelFromRGB(uint16_t red, uint16_t green, uint16_t blue) const;
    inline Pixel pixelFromRGB(uint8_t red, uint8_t green, uint8_t blue) const;

    void bufferFromRGB(uint8_t *dst, const uint8_t* src, int pixels) const;
    void bufferFromRGB(uint8_t *dst, const uint8_t* src,
                       int w, int stride, int h) const;

    inline void rgbFromPixel(Pixel pix, uint16_t *r, uint16_t *g, uint16_t *b) const;
    inline void rgbFromPixel(Pixel pix, uint8_t *r, uint8_t *g, uint8_t *b) const;

    void rgbFromBuffer(uint8_t* dst, const uint8_t* src, int pixels) const;
    void rgbFromBuffer(uint8_t* dst, const uint8_t* src,
                       int w, int stride, int h) const;

    Pixel pixelFromPixel(const PixelFormat &srcPF, Pixel src) const;

    void bufferFromBuffer(uint8_t* dst, const PixelFormat &srcPF,
                          const uint8_t* src, int pixels) const;
    void bufferFromBuffer(uint8_t* dst, const PixelFormat &srcPF,
                          const uint8_t* src, int w, int h,
                          int dstStride, int srcStride) const;

    void print(char* str, int len) const;
    bool parse(const char* str);

  protected:
    void updateState(void);
    bool isSane(void);

  private:
    // 模板化的优化方法
    template<class T>
    void directBufferFromBufferFrom888(T* dst, const PixelFormat &srcPF,
                                       const uint8_t* src, int w, int h,
                                       int dstStride, int srcStride) const;
    template<class T>
    void directBufferFromBufferTo888(uint8_t* dst, const PixelFormat &srcPF,
                                     const T* src, int w, int h,
                                     int dstStride, int srcStride) const;

  public:
    int bpp;
    int depth;

    // 这个只记客户端是不是认为自己处于调色板模式。
    // 实际上我们永远是真彩色模式。
    bool trueColour;

  protected:
    bool bigEndian;
    int redMax;
    int greenMax;
    int blueMax;
    int redShift;
    int greenShift;
    int blueShift;

  protected:
    /* 预先算好的值，好让算法简单点 */
    int redBits, greenBits, blueBits;
    int maxBits, minBits;
    bool endianMismatch;

    static uint8_t upconvTable[256*8];
    static uint8_t downconvTable[256*8];

    class Init;
    friend class Init;
    static Init _init;

    /* 仅供测试这个类使用 */
    friend void makePixel(const rfb::PixelFormat &, uint8_t *);
    friend void verifyPixel(const rfb::PixelFormat &,
                            const rfb::PixelFormat &,
                            const uint8_t *);
  };
}

#include <rfb/PixelFormat.inl>

#endif
