/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2014-2020 Pierre Ossman for Cendio AB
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
// rdr::InStream 从一块按 RDR（RFB 数据表示）
// 存放的缓冲区里拆数据。
//

#ifndef __RDR_INSTREAM_H__
#define __RDR_INSTREAM_H__

#include <stdint.h>
#include <string.h> // for memcpy

#include <stdexcept>

// 检查调用方是不是正确使用了 InStream，
// 写新的协议处理代码时很有用
#ifdef _DEBUG
#define RFB_INSTREAM_CHECK
#endif

namespace rdr {

  class end_of_stream : public std::runtime_error {
  public:
    end_of_stream() noexcept : std::runtime_error("End of stream") {}
  };

  class InStream {

  public:

    virtual ~InStream() {}

    // avail() 返回当前能直接从流里拿到的
    // 字节数。

    inline size_t avail() {
#ifdef RFB_INSTREAM_CHECK
      checkedBytes = end - ptr;
#endif

      return end - ptr;
    }

    // hasData() 检查缓冲区里是否至少有 "length" 个字节。
    // 不够的话会尝试马上去多读一些，仍不够就返回 false

    inline bool hasData(size_t length) {
#ifdef RFB_INSTREAM_CHECK
      checkedBytes = 0;
#endif

      if (length > (size_t)(end - ptr)) {
        if (restorePoint != nullptr) {
          bool ret;
          size_t restoreDiff;

          restoreDiff = ptr - restorePoint;
          ptr = restorePoint;

          ret = overrun(length + restoreDiff);

          restorePoint = ptr;
          ptr += restoreDiff;

          if (!ret)
            return false;
        } else {
          if (!overrun(length))
            return false;
        }
      }

#ifdef RFB_INSTREAM_CHECK
      checkedBytes = length;
#endif

      return true;
    }

    inline bool hasDataOrRestore(size_t length) {
      if (hasData(length))
        return true;
      gotoRestorePoint();
      return false;
    }

    inline void setRestorePoint() {
#ifdef RFB_INSTREAM_CHECK
      if (restorePoint != nullptr)
        throw std::logic_error("Nested use of input stream restore point");
#endif
      restorePoint = ptr;
    }
    inline void clearRestorePoint() {
#ifdef RFB_INSTREAM_CHECK
      if (restorePoint == nullptr)
        throw std::logic_error("Incorrect clearing of input stream restore point");
#endif
      restorePoint = nullptr;
    }
    inline void gotoRestorePoint() {
#ifdef RFB_INSTREAM_CHECK
      if (restorePoint == nullptr)
        throw std::logic_error("Incorrect activation of input stream restore point");
#endif
      ptr = restorePoint;
      clearRestorePoint();
    }

    // readU/SN() 读取无符号和有符号的 N 位整数。
    //
    // ⚠️ 这里的显式窄化**保持原语义**（2026-12-24 修 /W4 警告）：
    // 原来 `return b0 << 8 | b1;` 是隐式的 int → uint16_t 转换
    // （按 C++ 转换规则取低 16 位），写成显式 (uint16_t) 是同一个值。
    //
    // 为什么中间变量用 int：`*ptr++` 是 uint8_t，赋给 int 是**整型提升**
    // （值域 0..255，无损），这样 `b0 << 24` 才不会在 int 溢出——
    // 保留 int 是有意为之，不能改成 uint8_t。

    inline uint8_t  readU8()  { check(1); return *ptr++; }
    inline uint16_t readU16() { check(2);
                                int b0 = *ptr++; int b1 = *ptr++;
                                return (uint16_t)(b0 << 8 | b1); }
    inline uint32_t readU32() { check(4);
                                int b0 = *ptr++; int b1 = *ptr++;
                                int b2 = *ptr++; int b3 = *ptr++;
                                return (uint32_t)(b0 << 24 | b1 << 16 | b2 << 8 | b3); }

    inline int8_t  readS8()  { return (int8_t) readU8();  }
    inline int16_t readS16() { return (int16_t)readU16(); }
    inline int32_t readS32() { return (int32_t)readU32(); }

    // skip() 跳过流里的若干字节

    inline void skip(size_t bytes) {
      check(bytes);
      ptr += bytes;
    }

    // readBytes() 精确读取若干个字节。

    void readBytes(uint8_t* data, size_t length) {
      check(length);
      memcpy(data, ptr, length);
      ptr += length;
    }

    // readOpaqueN() 读取一个不做字节交换的量。

    inline uint8_t  readOpaque8()  { return readU8(); }
    inline uint16_t readOpaque16() { check(2); uint16_t r;
                                     ((uint8_t*)&r)[0] = *ptr++;
                                     ((uint8_t*)&r)[1] = *ptr++;
                                     return r; }
    inline uint32_t readOpaque32() { check(4); uint32_t r;
                                     ((uint8_t*)&r)[0] = *ptr++;
                                     ((uint8_t*)&r)[1] = *ptr++;
                                     ((uint8_t*)&r)[2] = *ptr++;
                                     ((uint8_t*)&r)[3] = *ptr++;
                                     return r; }

    // pos() 返回流里的位置。

    virtual size_t pos() = 0;

    // getptr() 和 setptr() 是「脏」方法，让你直接访问
    // 缓冲区。对那种包在别的流 API 外面的流很有用。
    //

    inline const uint8_t* getptr(size_t length) { check(length);
                                                  return ptr; }
    inline void setptr(size_t length) { if (length > avail())
                                          throw std::out_of_range("Input stream overflow");
                                        skip(length); }

  private:

    const uint8_t* restorePoint;
    size_t checkedBytes;

    inline void check(size_t bytes) {
#ifdef RFB_INSTREAM_CHECK
      if (bytes > checkedBytes)
        throw std::logic_error("Input stream used without underrun check");
      checkedBytes -= bytes;
#endif
      if (bytes > (size_t)(end - ptr))
        throw std::out_of_range("InStream buffer underrun");
    }

    // overrun() 由派生类实现，用来应付「可用数据不够」的情况。
    // 它会尽量保证缓冲区里至少有需要的那么多字节数据。
    // 成功满足请求返回 true，否则返回 false。

    virtual bool overrun(size_t needed) = 0;

  protected:

    InStream() : restorePoint(nullptr), checkedBytes(0)
    {
      (void)checkedBytes;
    }
    const uint8_t* ptr;
    const uint8_t* end;
  };

}

#endif
