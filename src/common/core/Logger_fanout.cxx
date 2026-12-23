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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <core/Logger_fanout.h>

using namespace core;

Logger_FanOut::Logger_FanOut(Logger* first, Logger* second, const char* name)
  : Logger(name != nullptr ? name : "fanout"), m_first(first), m_second(second)
{
}

void Logger_FanOut::write(int level, const char* logname, const char* text)
{
  /*
   * 不变量（可判定，与 Logger_fanout.h 的注释同口径）：
   * **每条消息必须同时到达两个目标。**
   *
   * 为什么两个都要写、而且互相不能因为对方失败而跳过：
   *   一个目标失败时，另一个照写——两边日志对不上比少一边更难排查。
   *   （事件日志写失败只是事件查看器里少一条，文件里有；反过来也一样。）
   *
   * 顺序：先写第一个（通常是事件日志），再写第二个（通常是文件）。
   * 两者互不影响，先后只影响「谁先收到」——但第一个抛异常时，
   * 第二个仍要写（用 try/catch 隔开）。
   */
  if (m_first != nullptr) {
    try {
      m_first->write(level, logname, text);
    } catch (...) {
      /* 第一个目标失败不能挡住第二个 */
    }
  }
  if (m_second != nullptr) {
    try {
      m_second->write(level, logname, text);
    } catch (...) {
      /* 同理 */
    }
  }
}
