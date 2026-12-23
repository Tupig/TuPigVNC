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

// -=- Service.h
//
// Win32 服务模式代码。
// 从这段代码派生出你的服务，让它去处理那些烦人的 Win32 服务 API。

#ifndef __RFB_WIN32_SERVICE_H__
#define __RFB_WIN32_SERVICE_H__

#include <windows.h>

namespace core {
  // 前向声明：只需要指针，不需要完整类型。
  class Logger;
}

namespace rfb {

  namespace win32 {

    //
    // -=- Service
    //

  // 服务的应用基类。

    class Service {
    public:

      Service(const char* name_);
      virtual ~Service();

      const char* getName() {return name;}
      SERVICE_STATUS& getStatus() {return status;}

      void setStatus(DWORD status);
      void setStatus();

  // - 初始化完之后启动服务
      void start();

  // - 服务主过程——覆写它来实现服务
      virtual DWORD serviceMain(int argc, char* argv[]) = 0;

  // - 服务控制通知

  // 操作系统要关机时收到通知
      virtual void osShuttingDown() {};

  // 服务参数变化时收到通知
      virtual void readParams() {};

  // 让 serviceMain() 例程返回
      virtual void stop() {};

    public:
      SERVICE_STATUS_HANDLE status_handle;
      SERVICE_STATUS status;
    protected:
      const char* name;
    };

    class ServiceHandle {
    public:
      ServiceHandle(SC_HANDLE h) : handle(h) {}
      ~ServiceHandle() {CloseServiceHandle(handle);}
      operator SC_HANDLE() const {return handle;}
    protected:
      SC_HANDLE handle;
    };

    // -=- Routines used by desktop back-end code to manage desktops/window stations

    bool desktopChangeRequired();

    bool changeDesktop();

    // -=- Routines used by the SInput Keyboard class to emulate Ctrl-Alt-Del
    bool emulateCtrlAltDel();

    // -=- Routines to initialise the Event Log target Logger
    //
    // secondTarget：可选的**第二写入目标**（一般是文件 logger）。
    // 传 nullptr = 只写事件日志（老行为）。
    //
    // 为什么需要（2026-12-24）：被控端以**系统服务**方式运行时，
    // 事件日志是唯一去处——但它有两个硬伤：
    //   · 要管理员权限才能在事件查看器里看到；
    //   · 会被系统按大小轮转清掉。
    // 而被控端最需要日志的场景恰恰是「别人连不上我这台机器」，
    // 那台机器往往是个没人盯着、也没管理员随时待命的远程机器。
    // 所以服务模式下同时写一份文件日志，普通用户也能直接看。
    //
    // 传第二目标时：每条消息先写事件日志，再写第二目标。
    // 一个 LogWriter 只能挂一个 logger（见 core/LogWriter.h 的 m_log），
    // 扇出只能做在 logger 这一层。
    bool initEventLogLogger(const char* srcname, core::Logger* secondTarget = nullptr);

    // -=- Routines to register/unregister the service
  // 这些例程还负责登记所需的事件源信息等等。
  // *** 真该接受 char 型 argv

    bool registerService(const char* name, const char* display,
                         const char* desc, int argc, char** argv);
    bool unregisterService(const char* name);

    bool startService(const char* name);
    bool stopService(const char* name);

    // -=- Get the state of the named service (one of the NT service state values)
    DWORD getServiceState(const char* name);

    // -=- Convert a supplied service state value to a printable string e.g. Running, Stopped...
    const char* serviceStateName(DWORD state);

    // -=- Routine to determine whether the host process is running a service
    bool isServiceProcess();

  };

};

#endif // __RFB_WIN32_SERVICE_NT_H__
