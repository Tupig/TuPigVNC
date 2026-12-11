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
// SSecurity——服务端处理安全握手的类。某个具体安全类型的派生类
// 覆写 processMsg() 等方法。
// 安全类型定下来之后第一次调 processMsg()，之后只要客户端有数据
// 可读就一直调。需要更多数据时返回 false，认证成功时返回 true。
// 认证失败应该抛 auth_error——这会给客户端发一条「失败」的安全结果，
// 原因用异常里的 str()。其他类型的失败应该抛别的异常，那会导致
// 连接被中断。
//
// processMsg() 绝不能阻塞（至少绝不能阻塞到客户端认证完）——
// 这是为了防止拒绝服务攻击。注意：第一次调 processMsg() 时，
// 不保证 SConnection 的 InStream 上有数据可读；但之后的调用保证
// 至少有一个字节可以无阻塞地读出来。
// blocking.
//
// getType() 应该返回这个 SSecurity 实现对应的 secType 值。
//

#ifndef __RFB_SSECURITY_H__
#define __RFB_SSECURITY_H__

#include <rfb/AccessRights.h>

namespace rfb {

  class SConnection;

  class SSecurity {
  public:
    SSecurity(SConnection* sc_) : sc(sc_) {}
    virtual ~SSecurity() {}
    virtual bool processMsg() = 0;
    virtual int getType() const = 0;
    virtual const char* getUserName() const = 0;

    virtual AccessRights getAccessRights() const { return AccessDefault; }

  protected:
    SConnection* sc;
  };

}
#endif
