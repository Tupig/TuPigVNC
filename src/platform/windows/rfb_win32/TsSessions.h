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

// 跟 Windows 版本无关的终端服务会话发现与操作 API。
// 这段代码最终会被完整的 TS 兼容方案取代。

#ifndef __RFB_WIN32_TSSESSIONS_H__
#define __RFB_WIN32_TSSESSIONS_H__

#include <windows.h>

namespace rfb {

  namespace win32 {

    struct SessionId {
      DWORD id;
    };

  // 取指定进程的会话 ID
    struct ProcessSessionId : SessionId {
      ProcessSessionId(DWORD processId = -1);
    };

  // 当前进程的会话 ID
    extern ProcessSessionId mySessionId;

  // 当前控制台会话的 ID
    struct ConsoleSessionId : SessionId {
      ConsoleSessionId();
    };

  // 检查进程当前是不是在控制台会话里
    bool inConsoleSession();

  // 把指定会话设成控制台会话。
  // sessionId 是 -1 的话，把进程自己的会话设成控制台会话。
    void setConsoleSession(DWORD sessionId = -1);

  };

};

#endif
