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

// -=- Logger.h - Logger 类。

#ifndef __CORE_LOGGER_H__
#define __CORE_LOGGER_H__

#include <stdarg.h>
#include <stdio.h>

// 每个日志写入器实例都有自己唯一的文本名，
// 挂到某个 Logger 实例上，并会被分配一个特定的日志级别。

namespace core {

  class Logger {
  public:

    // -=- 创建 / 销毁 logger

    Logger(const char* name);
    virtual ~Logger();

    // -=- 取 logger 的名字

    const char *getName() {return m_name;}

    // -=- 向日志写数据

    virtual void write(int level, const char *logname, const char *text) = 0;
    void write(int level, const char *logname, const char* format, va_list ap)
        __attribute__((__format__ (__printf__, 4, 0)));

    // -=- 注册 logger

    void registerLogger();

    // -=- 类字段与函数

    static Logger* loggers;

    static Logger* getLogger(const char* name);

    static void listLoggers();

  private:
    bool registered;
    const char *m_name;
    Logger *m_next;
  };

};

#endif // __CORE_LOGGER_H__
