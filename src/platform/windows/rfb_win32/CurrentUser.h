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

// CurrentUser.h

// 辅助类：给出现在这个会话登录的用户名（如果有用户登录的话）。
// 还让跑在 XP/2K3 等系统下的进程能冒充登录用户，用于安全相关的
// 操作。
// purposes

#ifndef __RFB_WIN32_CURRENT_USER_H__
#define __RFB_WIN32_CURRENT_USER_H__

#include <string>

#include <rfb_win32/Handle.h>
#include <rfb_win32/Security.h>

namespace rfb {

  namespace win32 {

    // CurrentUserToken
  // CurrentUserToken 是个句柄，里面装着安全令牌
    //   for the currently logged-on user, or null if no user is
    //   logged on.
    //
  // canImpersonate() 测一下有没有可以安全冒充的用户令牌。
    //
  // noUserLoggedOn() 测一下是不是**肯定**没有用户登录。

    struct CurrentUserToken : public Handle {
      CurrentUserToken();
      bool canImpersonate() const { return h; }
      bool noUserLoggedOn() const { return !h; }
    };

    // ImpersonateCurrentUser
    // 失败抛异常。
    // 进程不是以服务身份跑的话（平凡地）成功。
    // CurrentUserToken 无效就失败。
    // 冒充不了令牌就失败。
    // 其他情况成功。

    struct ImpersonateCurrentUser {
      ImpersonateCurrentUser();
      ~ImpersonateCurrentUser();
      CurrentUserToken token;
    };

    // UserName
  // 返回线程当前以哪个用户的身份跑。
  // 出错抛 SystemException。

    struct UserName : public std::string {
      UserName();
    };

    // UserSID
  // 返回当前登录用户（也就是会话用户）的 SID

    struct UserSID : public Sid {
      UserSID();
    };

  }

}

#endif
