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

// -=- VNC server 4.0 for Windows (WinVNC4)

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <string.h>

#include "VNCServerWin32.h"
#include "VNCServerService.h"
#include "AddNewClientDialog.h"

#include <core/Logger_file.h>
#include <core/Logger_stdio.h>
#include <core/LogWriter.h>
#include <core/xdgdirs.h>
#include <string>
#include <core/i18n.h>
#include <core/string.h>

#include <rfb_win32/AboutDialog.h>
#include <rfb_win32/MsgBox.h>

#include <network/TcpSocket.h>

using namespace winvnc;
using namespace core;
using namespace rfb;
using namespace win32;

static LogWriter vlog("main");

const char* rfb::win32::AppName = "TuPigVNC Server";

/*
 * IPC 窗口标题：命令行（-connect / -disconnect）用 FindWindow 靠这个
 * 字符串找到正在运行的服务端。必须和 STrayIcon.cxx 里 SetWindowText
 * 设置的完全一致，改一处就得改两处——不一致的后果是命令行控制静默失效。
 */
static const char* IPC_WINDOW_TITLE = "TuPigVNC::IPC_Interface";


extern bool runAsService;
static bool runServer = true;
static bool close_console = false;


//
// -=- processParams
//     Read in the command-line parameters and interpret them.
//

static void programInfo() {
  win32::FileVersionInfo inf;
  printf("%s - %s，版本 %s\n",
    inf.getVerString("ProductName"),
    inf.getVerString("FileDescription"),
    inf.getVerString("FileVersion"));
  printf("构建时间：%s\n", BUILD_TIMESTAMP);
  printf("%s\n\n", inf.getVerString("LegalCopyright"));
}

static void programUsage() {
  printf(
    "命令行参数：\n"
    "  -connect [<主机[::端口]>]            - 让服务端反向连接到正在监听的查看器。\n"
    "  -disconnect                          - 断开服务端上的所有客户端。\n"
    "  -register <选项...>                 - 把 VNC 服务端注册成系统服务。\n"
    "  -unregister                          - 从系统服务列表里移除 VNC 服务端。\n"
    "  -start                               - 启动 VNC 服务端系统服务。\n"
    "  -stop                                - 停止 VNC 服务端系统服务。\n"
    "  -status                              - 查询 VNC 服务当前状态。\n"
    "  -help                                - 显示这份用法说明。\n"
    "  -noconsole                           - 无控制台运行（不输出到 stderr/stdout）\n"
    "  <参数名>=<值>                       - 设置指定的配置项。\n"
    "    （命令行指定的参数会覆盖其它配置方式设置的值。）\n");
  printf("\n%s\n", "可用的日志名称：");
  LogWriter::listLogWriters();
  printf("\n%s\n", "日志输出目标：");
  Logger::listLoggers();
  printf("\n%s\n", "可用的配置参数：");
  Configuration::listParams(79, 14);
}

static void MsgBoxOrLog(const char* msg, bool isError=false) {
  if (close_console) {
    MsgBox(nullptr, msg, (isError ? MB_ICONERROR : MB_ICONINFORMATION) | MB_OK);
  } else {
    if (isError) {
      try {
        vlog.error("%s", msg);
        return;
      } catch (...) {
      }
    }
    fprintf(stderr, "%s\n", msg);
  }
}

static void processParams(int argc, char** argv) {
  for (int i=1; i<argc; i++) {
    try {

      if (strcasecmp(argv[i], "-connect") == 0) {
        runServer = false;
        const char *host = nullptr;
        if (i+1 < argc) {
          host = argv[i+1];
          i++;
        } else {
          AddNewClientDialog ancd;
          if (ancd.showDialog())
            host = ancd.getHostName();
        }
        if (host != nullptr) {
          HWND hwnd = FindWindow(nullptr, IPC_WINDOW_TITLE);
          if (!hwnd)
            throw std::runtime_error("找不到正在运行的 VNC 服务端");
          COPYDATASTRUCT copyData;
          copyData.dwData = 1; // *** AddNewClient
          copyData.cbData = strlen(host);
          copyData.lpData = (void*)host;
          printf(_("Sending connect request to VNC Server...\n"));
          if (!SendMessage(hwnd, WM_COPYDATA, 0, (LPARAM)&copyData))
            MsgBoxOrLog("连接失败。", true);
        }
      } else if (strcasecmp(argv[i], "-disconnect") == 0) {
        runServer = false;
        HWND hwnd = FindWindow(nullptr, IPC_WINDOW_TITLE);
        if (!hwnd)
          throw std::runtime_error("找不到正在运行的 VNC 服务端");
        COPYDATASTRUCT copyData;
        copyData.dwData = 2; // *** DisconnectClients
        copyData.lpData = nullptr;
        copyData.cbData = 0;
        printf(_("Sending disconnect request to VNC Server...\n"));
        if (!SendMessage(hwnd, WM_COPYDATA, 0, (LPARAM)&copyData))
          MsgBoxOrLog("断开客户端失败。", true);
      } else if (strcasecmp(argv[i], "-start") == 0) {
        printf(_("Attempting to start service...\n"));
        runServer = false;
        if (rfb::win32::startService(VNCServerService::Name))
          MsgBoxOrLog(_("Started service successfully"));
      } else if (strcasecmp(argv[i], "-stop") == 0) {
        printf(_("Attempting to stop service...\n"));
        runServer = false;
        if (rfb::win32::stopService(VNCServerService::Name))
          MsgBoxOrLog(_("Stopped service successfully"));
      } else if (strcasecmp(argv[i], "-status") == 0) {
        printf(_("Querying service status...\n"));
        runServer = false;
        std::string result;
        DWORD state = rfb::win32::getServiceState(VNCServerService::Name);
        result = format(_("The service \"%s\" is in the state: %s"),
                        VNCServerService::Name,
                        rfb::win32::serviceStateName(state));
        MsgBoxOrLog(result.c_str());
      } else if (strcasecmp(argv[i], "-service") == 0) {
        printf(_("Run in service mode\n"));
        runServer = false;
        runAsService = true;

      } else if (strcasecmp(argv[i], "-service_run") == 0) {
        printf(_("Run in service mode\n"));
        runAsService = true;

      } else if (strcasecmp(argv[i], "-register") == 0) {
        printf(_("Attempting to register service...\n"));
        runServer = false;
        int j = i;
        i = argc;

        // 清理旧版本留下的服务：TigerVNC 的 WinVNC4、以及早期
        // 用过的「TuPigVNC Server」显示名。升级时不能留两套服务，
        // 否则两个服务抢同一个端口，谁也起不来。
        try {
          rfb::win32::unregisterService("WinVNC4");
        } catch (core::win32_error&) {
          // 没有旧服务时卸载失败是正常的。
        }
        try {
          rfb::win32::unregisterService("TuPigVNC Server");
        } catch (core::win32_error&) {
        }
        try {
          rfb::win32::unregisterService(VNCServerService::Name);
        } catch (core::win32_error&) {
        }

        if (rfb::win32::registerService(VNCServerService::Name,
                                        "TuPigVNC Server",
                                        "Provides remote access to this machine via the VNC/RFB protocol.",
                                        argc-(j+1), &argv[j+1]))
          MsgBoxOrLog(_("Registered service successfully"));
      } else if (strcasecmp(argv[i], "-unregister") == 0) {
        printf(_("Attempting to unregister service...\n"));
        runServer = false;
        if (rfb::win32::unregisterService(VNCServerService::Name))
          MsgBoxOrLog(_("Unregistered service successfully"));

      } else if (strcasecmp(argv[i], "-noconsole") == 0) {
        close_console = true;
        vlog.info(_("Closing console"));
        if (!FreeConsole())
          vlog.info(_("Unable to close console: %lu"), GetLastError());

      } else if ((strcasecmp(argv[i], "-help") == 0) ||
        (strcasecmp(argv[i], "--help") == 0) ||
        (strcasecmp(argv[i], "-h") == 0) ||
        (strcasecmp(argv[i], "/?") == 0)) {
        runServer = false;
        programUsage();
        break;

      } else {
        int ret;

        ret = Configuration::handleParamArg(argc, argv, i);
        if (ret > 0) {
          i += ret - 1;
          continue;
        }

        // Nope.  Show them usage and don't run the server
        runServer = false;
        programUsage();
        break;
      }

    } catch (std::exception& e) {
      MsgBoxOrLog(e.what(), true);
    }
  }
}


//
// -=- main
//

int WINAPI WinMain(HINSTANCE /*inst*/, HINSTANCE /*prevInst*/, char* /*cmdLine*/, int /*cmdShow*/) {
  int result = 0;

  try {
    // - Initialise the available loggers
    //freopen("\\\\drupe\\tjr\\WinVNC4.log","ab",stderr);
#ifdef _DEBUG
    AllocConsole();
	freopen("CONIN$", "rb", stdin);
	freopen("CONOUT$", "wb", stdout);
	freopen("CONOUT$", "wb", stderr);
    setbuf(stderr, nullptr);
	initStdIOLoggers();
	logParams.setParam("*:stderr:100");
#else
	logParams.setParam("*:stderr:0");
#endif
    /* 日志统一写入用户状态目录下的 logs 子目录，
     * 避免在磁盘根目录（如 C:\temp）中散落文件。 */
    {
      const char* statedir = getvncstatedir();
      if (statedir != nullptr) {
        std::string logdir = std::string(statedir) + "\\logs";
        mkdir_p(logdir.c_str(), 0700);
        initFileLogger((logdir + "\\TuPigVNCServer.log").c_str());
      }
    }
    rfb::win32::initEventLogLogger(VNCServerService::Name);

    // - By default, just log errors to stderr
    

    // - Print program details and process the command line
    programInfo();

	int argc = __argc;
	char **argv = __argv;
    processParams(argc, argv);

    // - Run the server if required
    if (runServer) {
      // Start the network subsystem and run the server
      VNCServerWin32 server;
      result = server.run();
    } else if (runAsService) {
      VNCServerService service;
      service.start();
      result = service.getStatus().dwWin32ExitCode;
    }

    vlog.debug("WinVNC service destroyed");
  } catch (std::exception& e) {
    MsgBoxOrLog(e.what(), true);
  }

  vlog.debug("WinVNC process quitting");
  return result;
}
