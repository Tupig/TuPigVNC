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
// CSecurity——客户端处理安全握手的类。某个具体安全类型的派生类
// 覆写 processMsg() 方法。
//
// 安全类型定下来之后第一次调 processMsg()，之后只要服务端有数据
// 可读就一直调。需要更多数据时返回 false；安全握手结束、现在在等
// 服务端的 SecurityResult 消息时返回 true。失败的话应该抛合适的
// 异常。
//
// 注意：第一次调 processMsg() 时，不保证 CConnection 的 InStream
// 上有数据可读；但之后的调用保证至少有一个字节可以无阻塞地读出来。
//
// description 是一个字符串，描述这个会话用了什么级别的加密；不用
// 加密的话是 null。

#ifndef __RFB_CSECURITY_H__
#define __RFB_CSECURITY_H__

namespace rfb {
  class CConnection;
  class CSecurity {
  public:
    CSecurity(CConnection* cc_) : cc(cc_) {}
    virtual ~CSecurity() {}
    virtual bool processMsg() = 0;
    virtual int getType() const = 0;
    virtual bool isSecure() const { return false; }

  protected:
    CConnection* cc;
  };
}
#endif
