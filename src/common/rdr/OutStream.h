/* Copyright (C) 2002-2003 RealVNC Ltd.  All Rights Reserved.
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
// rdr::OutStream 按 RDR（RFB 数据表示）把数据序列化进缓冲区。
//

#ifndef __RDR_OUTSTREAM_H__
#define __RDR_OUTSTREAM_H__

#include <stdint.h>
#include <string.h> // for memcpy

#include <stdexcept>

#include <rdr/InStream.h>

namespace rdr {

  class OutStream {

  protected:

    OutStream() : ptr(nullptr), end(nullptr), corked(false) {}

  public:

    virtual ~OutStream() {}

    // avail() 返回当前能安全写进流的字节数，
    // 不会阻塞。

    inline size_t avail()
    {
      return end - ptr;
    }

    // writeU/SN() 写入无符号和有符号的 N 位整数。
    //
    // ⚠️ 这里的显式窄化**保持原语义**（2026-12-24 修 /W4 警告）：
    // 原来 `*ptr++ = u >> 8;` 是隐式的 uint16_t/uint32_t → uint8_t 截断，
    // 写成 (uint8_t) 是**同一个截断**（大端协议：每字节取对应那 8 位）。
    // 不能改成不截断的版本——写进流里的就必须是一个字节。

    inline void writeU8( uint8_t  u) { check(1); *ptr++ = u; }
    inline void writeU16(uint16_t u) { check(2); *ptr++ = (uint8_t)(u >> 8);
                                       *ptr++ = (uint8_t)u; }
    inline void writeU32(uint32_t u) { check(4); *ptr++ = (uint8_t)(u >> 24);
                                       *ptr++ = (uint8_t)(u >> 16);
                                       *ptr++ = (uint8_t)(u >> 8);
                                       *ptr++ = (uint8_t)u; }

    inline void writeS8( int8_t  s) { writeU8((uint8_t)s); }
    inline void writeS16(int16_t s) { writeU16((uint16_t)s); }
    inline void writeS32(int32_t s) { writeU32((uint32_t)s); }

    inline void pad(size_t bytes) {
      while (bytes-- > 0) writeU8(0);
    }

    // writeBytes() 精确写入若干个字节。

    void writeBytes(const uint8_t* data, size_t length) {
      while (length > 0) {
        check(1);
        size_t n = length;
        if (length > avail())
          n = avail();
        memcpy(ptr, data, n);
        ptr += n;
        data = (uint8_t*)data + n;
        length -= n;
      }
    }

    // copyBytes() 在流之间高效传输数据

    void copyBytes(InStream* is, size_t length) {
      while (length > 0) {
        check(1);
        size_t n = length;
        if (length > avail())
          n = avail();
        is->readBytes(ptr, n);
        ptr += n;
        length -= n;
      }
    }

    // writeOpaqueN() 写入一个不做字节交换的量。

    inline void writeOpaque8( uint8_t  u) { writeU8(u); }
    inline void writeOpaque16(uint16_t u) { check(2);
                                            *ptr++ = ((uint8_t*)&u)[0];
                                            *ptr++ = ((uint8_t*)&u)[1]; }
    inline void writeOpaque32(uint32_t u) { check(4);
                                            *ptr++ = ((uint8_t*)&u)[0];
                                            *ptr++ = ((uint8_t*)&u)[1];
                                            *ptr++ = ((uint8_t*)&u)[2];
                                            *ptr++ = ((uint8_t*)&u)[3]; }

    // length() 返回流的长度。

    virtual size_t length() = 0;

    // flush() 要求把缓冲里待写的数据送出去。

    virtual void flush() {}

    // cork() 要求暂缓输出，把多次刷新合在一起发。
    // 解除时（enable 为 false）会立刻调用 flush()（是否真送出取决于派生类实现）。

    virtual void cork(bool enable) { corked = enable; if (!enable) flush(); }

    // getptr() 和 setptr() 是「脏」方法，让你直接访问
    // 缓冲区。对那种包在别的流 API 外面的流很有用。
    // 注意 setptr() 传的值不能大于实际写入的字节数，
    // 否则可能引发安全问题。这种情况请改用 pad()。
    //

    inline uint8_t* getptr(size_t length) { check(length); return ptr; }
    inline void setptr(size_t length) { if (length > avail())
                                          throw std::out_of_range("Output stream overflow");
                                        ptr += length; }

  private:

    inline void check(size_t length)
    {
      if (length > avail())
        overrun(length);
    }

    // overrun() 由派生类实现，用来应付「缓冲区里放不下」的情况。
    // 它保证缓冲区里至少有需要的那么多字节空间。

    virtual void overrun(size_t needed) = 0;

  protected:

    uint8_t* ptr;
    uint8_t* end;

    bool corked;
  };

}

#endif
