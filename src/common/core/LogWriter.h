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

    /*
     * 取当前挂着的 logger（没挂就是 nullptr）。
     *
     * 为什么公开：属性测试要验证「一次失败的日志配置不得改变任何日志
     * 写入器的目标与级别」——级别能从 getLevel() 看，目标只能从这里看。
     * 只读访问器，不提供 setter。
     */
    Logger* getLog(void) { return m_log; }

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

    /*
     * 只做「检查」不做「应用」。
     *
     * 供 LogParameter::setParam 用：先把整串配置里每一条都验证一遍
     * （logger 名字存在、日志名字存在），全部通过后才真正应用。
     *
     * 为什么要有这个：老实现是一上来就 setLogParams("*::0") 把所有日志
     * 写入器清空，再逐条应用；**中途任何一条失败就直接返回**，
     * 于是「清空」已经生效、后面的配置却没应用上——整个日志系统被
     * 静默关掉。实测踩到过：被控端 Release 分支写 "*:stderr:0"，
     * 而 stderr logger 只在 Debug 分支注册 → 这行失败 → 被控端的
     * 文件日志和事件日志全部哑掉（日志文件 0 字节）。
     *
     * 检查和应用的分离让「失败不留痕迹」成为可能。
     */
    static bool checkLogParams(const char* params);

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
