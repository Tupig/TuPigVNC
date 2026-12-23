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
 * along with this software; if not, write to the Free Software Foundation,
 * Inc., 51 Franklin St, Fifth Floor, Boston, MA  02110-1301, USA.
 */

// -=- Logger_fanout - 把同一条消息写到两个目标的 Logger

#ifndef __CORE_LOGGER_FANOUT_H__
#define __CORE_LOGGER_FANOUT_H__

#include <core/Logger.h>

namespace core {

  /*
   * 扇出 logger：把每一条消息同时写给两个目标。
   *
   * 为什么需要（2026-12-24）：
   *   一个 LogWriter 只能挂一个 Logger（见 core/LogWriter.h 的 m_log
   *   是单指针），所以「同一条日志既要进事件日志、又要进文件」这件事
   *   在 LogWriter 那层做不到。
   *
   *   真实场景：被控端以**系统服务**方式运行时，日志目标被设成
   *   "EventLog"（VNCServerService.cxx 的默认设置）。但事件日志有两个
   *   硬伤——要管理员权限才能看、会被系统按大小轮转清掉。而被控端最
   *   需要日志的场景恰恰是「别人连不上我这台机器」，那台机器往往是个
   *   没人盯着、也没管理员随时待命的远程机器。
   *
   * 用法：
   *   Logger* file = Logger::getLogger("file");       // 已注册的文件 logger
   *   Logger* evt  = new Logger_EventLog(srcname);    // 事件日志 logger
   *   Logger* both = new Logger_FanOut(evt, file);
   *   both->registerLogger();
   *   logParams.setParam("*:both:100");                // 挂这个组合 logger
   *
   * 不变量（可判定）：
   *   **每条消息必须同时到达两个目标。**
   *   反例：第一个目标抛异常就跳过第二个 → 两边日志对不上，
   *   排查时会看到「事件日志里有、文件里没有」这种没法解释的现象。
   */
  class Logger_FanOut : public Logger {
  public:
    /*
     * name：组合 logger 对外暴露的名字。
     * 为什么可传：配置里写的是「*:EventLog:0」这种**目标名**，
     * 组合 logger 必须沿用那个名字，配置才不用改。
     * 传 nullptr 用默认名 "fanout"。
     */
    Logger_FanOut(Logger* first, Logger* second, const char* name = nullptr);

    void write(int level, const char* logname, const char* text) override;

  protected:
    Logger* m_first;
    Logger* m_second;
  };

};

#endif // __CORE_LOGGER_FANOUT_H__
