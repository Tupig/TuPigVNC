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
#include <build_time.h>   /* BUILD_TIMESTAMP：会变的值单独成头，避免带动全量重编 */
#endif

#include <string.h>

#include "VNCServerWin32.h"
#include "VNCServerService.h"
#include "AddNewClientDialog.h"
#include "IpcWindowTitle.h"

#include <core/Logger_file.h>
#include <core/Logger_stdio.h>
#include <core/LogDirMigration.h>
#include <core/LogWriter.h>
#include <core/certpaths.h>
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


extern bool runAsService;
static bool runServer = true;
static bool close_console = false;


//
// -=- processParams
  // 读入并解释命令行参数。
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
          HWND hwnd = FindWindow(nullptr, kIpcWindowTitle);
          if (!hwnd)
            throw std::runtime_error("找不到正在运行的 VNC 服务端");
          COPYDATASTRUCT copyData;
          copyData.dwData = 1; // *** AddNewClient
          copyData.cbData = static_cast<DWORD>(strlen(host));
          copyData.lpData = (void*)host;
          printf("正在向 VNC 服务端发送连接请求…\n");
          if (!SendMessage(hwnd, WM_COPYDATA, 0, (LPARAM)&copyData))
            MsgBoxOrLog("连接失败。", true);
        }
      } else if (strcasecmp(argv[i], "-disconnect") == 0) {
        runServer = false;
        HWND hwnd = FindWindow(nullptr, kIpcWindowTitle);
        if (!hwnd)
          throw std::runtime_error("找不到正在运行的 VNC 服务端");
        COPYDATASTRUCT copyData;
        copyData.dwData = 2; // *** DisconnectClients
        copyData.lpData = nullptr;
        copyData.cbData = 0;
        printf("正在向 VNC 服务端发送断开请求…\n");
        if (!SendMessage(hwnd, WM_COPYDATA, 0, (LPARAM)&copyData))
          MsgBoxOrLog("断开客户端失败。", true);
      } else if (strcasecmp(argv[i], "-start") == 0) {
        printf("正在尝试启动服务…\n");
        runServer = false;
        if (rfb::win32::startService(VNCServerService::Name))
          MsgBoxOrLog("服务已启动");
      } else if (strcasecmp(argv[i], "-stop") == 0) {
        printf("正在尝试停止服务…\n");
        runServer = false;
        if (rfb::win32::stopService(VNCServerService::Name))
          MsgBoxOrLog("服务已停止");
      } else if (strcasecmp(argv[i], "-status") == 0) {
        printf("正在查询服务状态…\n");
        runServer = false;
        std::string result;
        DWORD state = rfb::win32::getServiceState(VNCServerService::Name);
        result = format("服务「%s」当前状态：%s",
                        VNCServerService::Name,
                        rfb::win32::serviceStateName(state));
        MsgBoxOrLog(result.c_str());
      } else if (strcasecmp(argv[i], "-service") == 0) {
        printf("以系统服务方式运行\n");
        runServer = false;
        runAsService = true;

      } else if (strcasecmp(argv[i], "-service_run") == 0) {
        printf("以系统服务方式运行\n");
        runAsService = true;

      } else if (strcasecmp(argv[i], "-register") == 0) {
        printf("正在尝试注册服务…\n");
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
                                        "通过 VNC/RFB 协议提供对本机的远程访问。",
                                        argc-(j+1), &argv[j+1]))
          MsgBoxOrLog("服务注册成功");
      } else if (strcasecmp(argv[i], "-unregister") == 0) {
        printf("正在尝试注销服务…\n");
        runServer = false;
        if (rfb::win32::unregisterService(VNCServerService::Name))
          MsgBoxOrLog("服务已注销");

      } else if (strcasecmp(argv[i], "-noconsole") == 0) {
        close_console = true;
        vlog.info(_("正在关闭控制台"));
        if (!FreeConsole())
          vlog.info(_("无法关闭控制台：%lu"), GetLastError());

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

    // 不行。给他们看用法，别跑服务端了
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
  // - 初始化可用的日志器
    //freopen("\\\\drupe\\tjr\\WinVNC4.log","ab",stderr);

    /*
     * initStdIOLoggers() 必须**无条件**调用，不能只在 _DEBUG 分支里调。
     *
     * 为什么：下面 Release 分支写 `*:stderr:0`，而 LogParameter::setParam
     * 会按名字去找名为 "stderr" 的 logger。找不到 → 这一行失败。
     * 老实现里 setParam 失败前已经执行了 `*::0` 把所有日志关掉，
     * 于是被控端的文件日志和事件日志**全部哑掉**——
     * 实测 TuPigVNCServer.log 是 0 字节，每次启动还打两行
     * 「无效的日志目标：stderr」。
     *
     * 现在：stderr logger 一定注册 → `*:stderr:0` 不再失败；
     * stderr 只在 Debug 下重定向到控制台，Release 下即使注册了
     * 也不会有输出（WinMain 是 GUI 子系统，没有控制台）。
     */
    initStdIOLoggers();

#ifdef _DEBUG
    AllocConsole();
	freopen("CONIN$", "rb", stdin);
	freopen("CONOUT$", "wb", stdout);
	freopen("CONOUT$", "wb", stderr);
    setbuf(stderr, nullptr);
    logParams.setParam("*:stderr:100");
#else
    logParams.setParam("*:stderr:0");
#endif

    /*
     * 日志目录：{app}\logs —— 与客户端**完全一致**（2026-12-24 已批准
     * 「日志都应该在 {app}\logs 目录下」）。
     *
     * 原来这里用 getvncstatedir() + "\logs"，算出来是「exe 同级 + User」
     * 即 {app}\bin\User\logs，和客户端的 {app}\logs 对不上；再加上客户端
     * 把旧版 {app}\bin\User 整个搬回 {app}\User 时顺带搬走了被控端的
     * 历史日志，同一台机器上日志散成三处：
     *   {app}\logs（客户端）
     *   {app}\bin\User\logs（被控端）
     *   {app}\User\logs（迁移带来的被控端历史日志）
     * 现在统一到 getvnclogdir()（内部再处理不可写时的按身份回退）。
     */
    {
      const char* logdir = getvnclogdir();
      if (logdir != nullptr) {
        /*
         * 历史迁移：把旧位置的被控端日志搬到新位置，再清掉旧目录
         * （2026-12-24 已批准：「已安装目录上已经有 {app}\User\logs 和
         * {app}\bin\User\logs 的，都应该迁移到 {app}\logs 后清理掉」）。
         *
         * 客户端启动时也做同一件事（见托管侧 LogDirMigration 调用点）——
         * 两边都做是**幂等**的：谁先搬谁搬，后来的看到源已空就不动。
         * 服务可能先于客户端启动，所以不能只靠客户端。
         *
         * 迁移失败绝不影响启动：日志写不进去顶多没日志，
         * 但被控端起不来就是彻底不能用。
         */
        try {
          const char* installRoot = getvncinstallroot();
          if (installRoot != nullptr) {
            const std::string appRoot = core::resolveAppRoot(installRoot);
            if (!appRoot.empty()) {
              const core::LogDirMigrationResult mig =
                  core::migrateLegacyLogDirs(appRoot, logdir);
              if (mig.moved > 0 || mig.renamedToBak > 0 || mig.failed > 0) {
                fprintf(stderr,
                        "[logdir] 历史日志迁移：搬走 %d 个、改名保留 %d 个、失败 %d 个（目标 %s）\n",
                        mig.moved, mig.renamedToBak, mig.failed, logdir);
              }
              for (const std::string& w : mig.warnings)
                fprintf(stderr, "[logdir] %s\n", w.c_str());
            }
          }
        } catch (std::exception& e) {
          fprintf(stderr, "[logdir] 历史日志迁移异常：%s\n", e.what());
        }

        if (initFileLogger((std::string(logdir) + "\\TuPigVNCServer.log").c_str())) {
          /*
           * initFileLogger 只是把 "file" 这个 logger 注册进去，
           * **不会**把任何日志写入器指向它——见 Logger_file.h:79
           * 「调用后需再 setLogParams("*:file:<level>") 把日志导向 file」。
           *
           * 这一句以前从来没写过，所以被控端的文件日志一直是 0 字节。
           * 级别取 100（debug 全量），与客户端 2026-12-17 定的
           * 「全项目日志级别统一 debug」一致，被控端出问题时能看到完整现场。
           */
          logParams.setParam("*:file:100");
        }
      }
    }
    rfb::win32::initEventLogLogger(VNCServerService::Name,
                                   core::Logger::getLogger("file"));

  // - 默认只把错误记到 stderr
    

  // - 打印程序信息并处理命令行
    programInfo();

	int argc = __argc;
	char **argv = __argv;
    processParams(argc, argv);

  // - 需要的话跑服务端
    if (runServer) {
  // 启动网络子系统并跑服务端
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
