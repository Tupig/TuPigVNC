/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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
// rdr::MemInStream 是从一块给定内存缓冲区读数据的 InStream。
// deleteWhenDone 参数为 true 时，缓冲区会在析构函数里 delete[]。
// 
// 注意它是按 uint8_t* 来 delete[] 的——严格说这也就意味着
// 它应该按 uint8_t* 来 new[]，不过大多数平台上无所谓。
//

#ifndef __RDR_MEMINSTREAM_H__
#define __RDR_MEMINSTREAM_H__

#include <rdr/InStream.h>

namespace rdr {

  class MemInStream : public InStream {

  public:

    MemInStream(const uint8_t* data, size_t len, bool deleteWhenDone_=false)
      : start(data), deleteWhenDone(deleteWhenDone_)
    {
      ptr = start;
      end = start + len;

#ifdef RFB_INSTREAM_CHECK
      // MemInStream 没法再加数据，所以调用方要假定已经
      // new 出了总大小
      avail();
#endif
    }

    virtual ~MemInStream() {
      if (deleteWhenDone)
        delete [] start;
    }

    size_t pos() override { return ptr - start; }
    void reposition(size_t pos) { ptr = start + pos; }

  private:

    bool overrun(size_t /*needed*/) override { throw end_of_stream(); }
    const uint8_t* start;
    bool deleteWhenDone;
  };

}

#endif
