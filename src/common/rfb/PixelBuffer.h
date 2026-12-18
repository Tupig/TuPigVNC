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

// -=- PixelBuffer.h
//
// PixelBuffer 类把「一块像素数据」的 PixelFormat 和尺寸封装在一起。

#ifndef __RFB_PIXEL_BUFFER_H__
#define __RFB_PIXEL_BUFFER_H__

#include <cstddef>

#include <core/Rect.h>

#include <rfb/PixelFormat.h>

namespace core { class Region; }

namespace rfb {

  class PixelBuffer {
  public:
    PixelBuffer(const PixelFormat& pf, int width, int height);
    virtual ~PixelBuffer();

    ///////////////////////////////////////////////
    // 格式 / 布局
    //

  public:
    // 取像素格式
    const PixelFormat &getPF() const { return format; }

    // 取宽度、高度和像素总数
    int width()  const { return width_; }
    int height() const { return height_; }
    int area() const { return width_ * height_; }

    // 取包住这块缓冲的矩形
    //   矩形的左上角要么在 (0,0)，要么在指定的点上。
    core::Rect getRect() const { return {0, 0, width_, height_}; }
    core::Rect getRect(const core::Point& pos) const {
      return {pos, pos.translate({width_, height_})};
    }

    ///////////////////////////////////////////////
    // 访问像素数据
    //

    // 取指向缓冲内部的指针
    //   指针指向指定 Rect 的左上角像素。
    //   同时返回缓冲的行跨度（单位是像素）。
    virtual const uint8_t* getBuffer(const core::Rect& r,
                                     int* stride) const = 0;

    // 取缓冲某一部分的像素数据
    //   数据会拷进传进来的缓冲，行跨度按指定的来。不过尽量别用这个，
    //   因为 getBuffer() 在大多数情况下能省掉这次多余的内存拷贝。
    void getImage(void* imageBuf, const core::Rect& r,
                  int stride=0) const;
    // 按指定格式取像素数据
    //   跟 getImage() 完全一样，但保证是按某个特定格式。
    void getImage(const PixelFormat& pf, void* imageBuf,
                  const core::Rect& r, int stride=0) const;

    ///////////////////////////////////////////////
    // 帧缓冲更新方法
    //

    // 确保缓冲的指定矩形是最新的。
    //   实现帧缓冲访问的派生类会覆写它，把需要的显示数据拷到位。
    virtual void grabRegion(const core::Region& /*region*/) {}

  protected:
    PixelBuffer();
    virtual void setSize(int width, int height);

  protected:
    PixelFormat format;

  private:
    int width_, height_;
  };

  // ModifiablePixelBuffer
  class ModifiablePixelBuffer : public PixelBuffer {
  public:
    ModifiablePixelBuffer(const PixelFormat& pf, int width, int height);
    virtual ~ModifiablePixelBuffer();

    ///////////////////////////////////////////////
    // 访问像素数据
    //

    // 取指向缓冲内部的可写指针
    //   跟 getBuffer() 一样，指针指向指定 Rect 的左上角像素，
    //   同时返回以像素为单位的行跨度。
    virtual uint8_t* getBufferRW(const core::Rect& r, int* stride) = 0;
    // 提交改过的内容
    //   确保指定 Rect 的改动被妥善保存，临时缓冲都释放掉。这里给的
    //   Rect 必须和之前调 getBufferRW() 时给的一致。
    virtual void commitBufferRW(const core::Rect& r) = 0;

    ///////////////////////////////////////////////
    // 基础渲染操作
    // 这些操作**不会**裁剪到像素缓冲范围内，也不会拦住越界。

    // 填充一个矩形
    void fillRect(const core::Rect& dest, const void* pix);

    // 把像素数据拷进缓冲
    void imageRect(const core::Rect& dest, const void* pixels,
                   int stride=0);

    // 把一个 PixelBuffer 位置的像素数据拷到另一个位置
    void copyRect(const core::Rect& dest,
                  const core::Point& move_by_delta);

    // 按指定格式渲染
    //   跟上面几个方法干的事完全一样，只不过给的像素值由指定的
    //   PixelFormat 解释。
    void fillRect(const PixelFormat& pf, const core::Rect& dest,
                  const void* pix);
    void imageRect(const PixelFormat& pf, const core::Rect& dest,
                   const void* pixels, int stride=0);

  protected:
    ModifiablePixelBuffer();
  };

  // FullFramePixelBuffer

  class FullFramePixelBuffer : public ModifiablePixelBuffer {
  public:
    FullFramePixelBuffer(const PixelFormat& pf, int width, int height,
                         uint8_t* data_, int stride);
    virtual ~FullFramePixelBuffer();

  public:
    const uint8_t* getBuffer(const core::Rect& r,
                             int* stride) const override;
    uint8_t* getBufferRW(const core::Rect& r, int* stride) override;
    void commitBufferRW(const core::Rect& r) override;

  protected:
    FullFramePixelBuffer();
    virtual void setBuffer(int width, int height, uint8_t* data, int stride);

  private:
    void setSize(int w, int h) override;

  private:
    uint8_t* data;
    int stride;
  };

  // -=- Managed pixel buffer class
  // -=- 受管像素缓冲类
  // 按指定格式和面积自动分配足够空间

  class ManagedPixelBuffer : public FullFramePixelBuffer {
  public:
    ManagedPixelBuffer();
    ManagedPixelBuffer(const PixelFormat& pf, int width, int height);
    virtual ~ManagedPixelBuffer();

    // 管理像素缓冲的布局
    virtual void setPF(const PixelFormat &pf);
    void setSize(int w, int h) override;

  private:
    uint8_t* data_; // Mirrors FullFramePixelBuffer::data
    // 缓冲区字节数。用 size_t（64 位）而不是 unsigned long——
    // Windows 上 unsigned long 只有 32 位，而缓冲区上限是
    // maxPixelBufferWidth * maxPixelBufferHeight * 4 = 16384²×4 = 1 GiB，
    // 虽然装得下，但边界太近；size_t 与分配用的 new uint8_t[wanted]
    // 里的 uint64_t wanted 类型一致，也免掉一次收窄。
    size_t datasize;
  };

};

#endif // __RFB_PIXEL_BUFFER_H__
