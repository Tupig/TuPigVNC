/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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
#ifndef __RFB_ENCODER_H__
#define __RFB_ENCODER_H__

#include <stdint.h>

namespace rfb {
  class SConnection;
  class PixelBuffer;
  class Palette;
  class PixelFormat;

  enum EncoderFlags {
    // 给「不需要任何特殊处理」的编码器用的常量
    EncoderPlain = 0,
    // 给我们原始的帧缓冲，别转换成客户端要的格式。
    EncoderUseNativePF = 1 << 0,
    // 编码器编出来的像素不是完全精确的
    EncoderLossy = 1 << 1,
  };

  class Encoder {
  public:
    Encoder(SConnection* conn, int encoding,
            enum EncoderFlags flags, unsigned int maxPaletteSize=-1,
            int losslessQuality=-1);
    virtual ~Encoder();

    // isSupported() 应该返回一个布尔值，表示这个编码器在当前连接上
    // 能不能用。通常就是查一下连接参数里的编码列表。
    virtual bool isSupported()=0;

    virtual void setCompressLevel(int /*level*/) {};
    virtual void setQualityLevel(int /*level*/) {};
    virtual void setFineQualityLevel(int /*quality*/,
                                     int /*subsampling*/) {};

    virtual int getCompressLevel() { return -1; };
    virtual int getQualityLevel() { return -1; };

    // writeRect() 是主接口：把给定矩形用 PixelBuffer 里的数据编码，
    // 写到创建编码器时给的 SConnection 上。
    //
    // 除非指定了 UseNativePF 标志，否则 PixelBuffer 会是 ConnParams
    // 里指定的像素格式。指定了的话，PixelBuffer 保持它自己的原始格式，
    // 转换由编码器自己负责。
    //
    // 调色板始终是 ConnParams 里指定的像素格式。调色板为空表示颜色
    // 很多，但也可能仍然少于 maxPaletteSize。
    virtual void writeRect(const PixelBuffer* pb, const Palette& palette)=0;

    // writeSolidRect() 是个捷径：高效地编码单色矩形，不用假造一个
    // 单色的 PixelBuffer。color 参数的含义和 writeRect() 里的
    // PixelBuffer 一样。
    //
    // 注意有一个默认实现，在没什么高效捷径可用时，可以用
    // Encoder::writeSolidRect() 调它。
    virtual void writeSolidRect(int width, int height,
                                const PixelFormat& pf,
                                const uint8_t* colour)=0;

  protected:
    // 把「单色调色板」重定向到捷径方法的辅助函数。
    void writeSolidRect(const PixelBuffer* pb, const Palette& palette);

  public:
    const int encoding;
    const enum EncoderFlags flags;

    // 每个矩形的调色板最大尺寸
    const unsigned int maxPaletteSize;

    // 大多数用户都察觉不出画质损失的最低等级
    // （只在带 EncoderLossy 标志时有意义）
    // most users (only relevant with EncoderLossy flag)
    const int losslessQuality;

  protected:
    SConnection* conn;
  };
}

#endif
