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

// -=- LogWriter.h - 日志写入类。

#ifndef __CORE_LOG_WRITER_H__
#define __CORE_LOG_WRITER_H__

#include <stdarg.h>

#include <core/Configuration.h>
#include <core/Logger.h>

// 每个日志写入器实例都有自己唯一的文本名，
// 挂到某个 Log 实例上，并会被分配一个特定的日志级别。

#define DEF_LOGFUNCTION(name, level) \
  inline void v##name(const char* fmt, va_list ap) \
    __attribute__((__format__ (__printf__, 2, 0))) \
  { \
    if (m_log && (level <= m_level))        \
      m_log->write(level, m_name, fmt, ap); \
  } \
  inline void name(const char* fmt, ...) \
    __attribute__((__format__ (__printf__, 2, 3))) \
  { \
    if (m_log && (level <= m_level)) {     \
      va_list ap; va_start(ap, fmt);       \
      m_log->write(level, m_name, fmt, ap);\
      va_end(ap);                          \
    }                                      \
  }

namespace core {

  class LogWriter {
  public:
    LogWriter(const char* name);
    ~LogWriter();

    const char *getName() {return m_name;}

    void setLog(Logger *logger);
    void setLevel(int level);
    int getLevel(void) { return m_level; }

    inline void write(int level, const char* format, ...)
      __attribute__((__format__ (__printf__, 3, 4)))
    {
      if (m_log && (level <= m_level)) {
        va_list ap;
        va_start(ap, format);
        m_log->write(level, m_name, format, ap);
        va_end(ap);
      }
    }

    static const int LEVEL_ERROR  = 0;
    static const int LEVEL_INFO   = 30;
    static const int LEVEL_DEBUG  = 100;

    DEF_LOGFUNCTION(error, LEVEL_ERROR)
    DEF_LOGFUNCTION(info, LEVEL_INFO)
    DEF_LOGFUNCTION(debug, LEVEL_DEBUG)

    // -=- 诊断与辅助例程

    static void listLogWriters(int width=79);

    // -=- 类字段与函数

    static LogWriter* log_writers;

    static LogWriter* getLogWriter(const char* name);

    static bool setLogParams(const char* params);

  private:
    const char* m_name;
    int m_level;
    Logger* m_log;
    LogWriter* m_next;
  };

  class LogParameter : public StringListParameter {
  public:
    LogParameter();
    using StringListParameter::setParam;
    bool setParam(const char* v) override;
    // 我们故意不继承 setParam(std::list)，因为我们要强制调用方
    // 用上面那个方法来解析这些值
  };
  extern LogParameter logParams;

};

#endif // __CORE_LOG_WRITER_H__
