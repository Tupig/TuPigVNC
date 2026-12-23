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

// -=- LogWriter.cxx - 客户端日志接口

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <stdlib.h>
#include <string.h>

#include <core/Configuration.h>
#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>

using namespace core;

LogParameter core::logParams;

LogWriter::LogWriter(const char* name)
  : m_name(name), m_level(0), m_log(nullptr), m_next(log_writers) {
  log_writers = this;
}

LogWriter::~LogWriter() {
  // *** 这个 logger 这里应该去掉！
}

void LogWriter::setLog(Logger *logger) {
  m_log = logger;
}

void LogWriter::setLevel(int level) {
  m_level = level;
}

void
LogWriter::listLogWriters(int /*width*/) {
  // *** 宽度这里还得处理……
  LogWriter* current = log_writers;
  fprintf(stderr, "  ");
  while (current) {
    fprintf(stderr, "%s", current->m_name);
    current = current->m_next;
    if (current) fprintf(stderr, ", ");
  }
  fprintf(stderr, "\n");
}

LogWriter* LogWriter::log_writers;

LogWriter*
LogWriter::getLogWriter(const char* name) {
  LogWriter* current = log_writers;
  while (current) {
    if (strcasecmp(name, current->m_name) == 0) return current;
      current = current->m_next;
    }
  return nullptr;
}

bool LogWriter::setLogParams(const char* params) {
  std::vector<std::string> parts;
  parts = split(params, ':');
  if (parts.size() != 3)
    return false;
  int level = atoi(parts[2].c_str());
  Logger* logger = nullptr;
  if (!parts[1].empty()) {
    logger = Logger::getLogger(parts[1].c_str());
    if (!logger) {
      fprintf(stderr, _("无效的日志目标：%s\n"), parts[1].c_str());
      return false;
    }
  }
  if (parts[0] == "*") {
    LogWriter* current = log_writers;
    while (current) {
      current->setLog(logger);
      current->setLevel(level);
      current = current->m_next;
    }
    return true;
  } else {
    LogWriter* logwriter = getLogWriter(parts[0].c_str());
    if (!logwriter) {
      fprintf(stderr, _("无效的日志名称：%s\n"), parts[0].c_str());
    } else {
      logwriter->setLog(logger);
      logwriter->setLevel(level);
      return true;
    }
  }
  return false;
}

bool LogWriter::checkLogParams(const char* params) {
  std::vector<std::string> parts;
  parts = split(params, ':');
  if (parts.size() != 3)
    return false;
  if (!parts[1].empty() && !Logger::getLogger(parts[1].c_str()))
    return false;
  if (parts[0] != "*" && !getLogWriter(parts[0].c_str()))
    return false;
  return true;
}


LogParameter::LogParameter()
  : StringListParameter("Log",
    _("指定哪些日志输出应定向到哪个目标日志记录器，以及输出级别，格式为 <日志>:<目标>:<级别>[, ...]"),
    {})
{
}

bool LogParameter::setParam(const char* v) {
  if (immutable) return true;
  if (!StringListParameter::setParam(v))
    return false;

  /*
   * 先把整串配置全部验证一遍，通过了才应用。
   *
   * 不变量（与 src/common/core/LogWriter.h 的 checkLogParams 注释同口径）：
   * **一次失败的日志配置不得改变任何日志写入器的目标与级别。**
   *
   * 老实现是一上来就 setLogParams("*::0") 把所有日志写入器清空，
   * 再逐条 setLogParams 应用；中途任何一条失败就直接 return false，
   * 于是「清空」已经生效、后面的配置却没应用上——整个日志系统被
   * **静默关掉**，而且没有任何报错能说明「日志为什么没了」。
   *
   * 实测踩到过：被控端 Release 分支写 `*:stderr:0`，而 stderr logger
   * 只在 Debug 分支注册 → 这行失败 → 被控端的文件日志和事件日志
   * 全哑（TuPigVNCServer.log 是 0 字节）。
   *
   * 现在改成：先 checkLogParams 全过 → 才执行 setLogParams。
   * 失败时保持原状态，调用方可以重试或换配置。
   */
  for (const char* part : *this) {
    if (part[0] == '\0')
      continue;
    if (!LogWriter::checkLogParams(part)) {
      fprintf(stderr, _("参数 %s：无效值“%s”"),
              getName(), v);
      fprintf(stderr, "\n");
      return false;
    }
  }

  // 全部验证通过，现在才真正应用：先关掉全部，再按配置逐条打开。
  LogWriter::setLogParams("*::0");
  for (const char* part : *this) {
    if (part[0] == '\0')
      continue;
    if (!LogWriter::setLogParams(part)) {
      fprintf(stderr, _("参数 %s：无效值“%s”"),
              getName(), v);
      fprintf(stderr, "\n");
      return false;
    }
  }
  return true;
}
