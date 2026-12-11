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

// -=- LaunchProcess.h

// 辅助类：从「当前进程可执行文件所在目录」启动一个指定名字的进程。

#ifndef __RFB_WIN32_LAUNCHPROCESS_H__
#define __RFB_WIN32_LAUNCHPROCESS_H__

#include <string>

#include <windows.h>

namespace rfb {

  namespace win32 {

    class LaunchProcess {
    public:
      LaunchProcess(const char* exeName_, const char* params);
      ~LaunchProcess();

    // start() 用给的命令行启动指定进程。
    // userToken 是 INVALID_HANDLE_VALUE 的话，以当前用户身份启动，
    // 否则以指定用户身份启动。
    // createConsole 为 true 的话，进程创建时多传一个
    // CREATE_CONSOLE_WINDOW 标志。
      void start(HANDLE userToken, bool createConsole=false);

    // 跟子进程脱离。脱离之后，就不该再对「启动它的那个对象」
    // 调任何方法了
      void detach();

    // 等进程退出，最多等到指定超时，退出后把它的句柄关掉。
    // 超时之内退出了就返回 true，并把 returnCode 设好。没退出返回
    // false。出错的话抛异常。
      bool await(DWORD timeoutMs=INFINITE);

      PROCESS_INFORMATION procInfo;
      DWORD returnCode;
    protected:
      std::string exeName;
      std::string params;
    };


  };

};

#endif
