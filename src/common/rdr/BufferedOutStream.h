/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011-2020 Pierre Ossman for Cendio AB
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
// 带缓冲的输出流基类
//

#ifndef __RDR_BUFFEREDOUTSTREAM_H__
#define __RDR_BUFFEREDOUTSTREAM_H__

#include <sys/time.h>

#include <rdr/OutStream.h>

namespace rdr {

  class BufferedOutStream : public OutStream {

  public:
    virtual ~BufferedOutStream();

    size_t length() override;
    void flush() override;

    // hasBufferedData() 检查还有没有数据等着刷出去

    bool hasBufferedData();

  private:
    // flushBuffer() 尝试把缓冲中的数据送出去。返回 true 表示
    // 输出有进展，可以再调用；即使有进展，也可能一个字节
    // 都没送出。

    virtual bool flushBuffer() = 0;

    void overrun(size_t needed) override;

  private:
    size_t bufSize;
    size_t offset;
    uint8_t* start;

    struct timeval lastSizeCheck;
    size_t peakUsage;

    bool emulateCork;

  protected:
    uint8_t* sentUpTo;

  protected:
    BufferedOutStream(bool emulateCork=true);
  };

}

#endif
