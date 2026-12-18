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

// -=- Logger_file.cxx - 输出到文件的 Logger 实例

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <limits.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>

/*
 * ⚠️ Windows 上的编码陷阱（这就是本文件为什么要转宽字符）：
 *
 * m_filename / m_logDir 里存的是 **UTF-8 字节串**（来自 core::narrow，
 * 见 xdgdirs.cxx 的 getvncconfigdir）。而 fopen / stat / rename 的
 * **窄字符重载在 Windows 上按系统 ANSI 代码页解释**（简体中文 = GBK）。
 *
 * 路径里有中文（例如装在 D:\我的软件\TuPigVNC）时，UTF-8 字节被当 GBK
 * 拆开 → 指向一个不存在的路径 → fopen 返回 NULL → 日志静默丢失，
 * 而 initFileLogger 还返回 true 骗人。
 *
 * 所以本文件所有文件操作都走 **std::filesystem + 宽字符路径**
 * （fs::path 在 Windows 上由 wchar_t 构造），和 certpaths.cxx 的
 * toPath/fromPath 同一套做法。
 */
#ifdef _WIN32
#include <filesystem>
#include <string>
#include <core/Platform.h>
namespace fs = std::filesystem;
#endif

#include <core/Logger_file.h>
#include <core/xdgdirs.h>

using namespace core;

#ifdef _WIN32
namespace {

/* UTF-8 字节串 -> 宽字符路径。Windows 上 fs::path 的宽字符构造是 UTF-16。 */
fs::path toPath(const char* utf8)
{
  return fs::path(core::widen(std::string(utf8)));
}

/* 宽字符路径 -> UTF-8 字节串（写回 m_filename 用）。 */
std::string fromPath(const fs::path& p)
{
  return core::narrow(p.wstring());
}

/* 删除文件，忽略「本来就不存在」。返回是否删除成功（不存在也算成功）。 */
bool removeIfExists(const fs::path& p)
{
  std::error_code ec;
  fs::remove(p, ec);
  /* remove 对不存在的路径返回 false 且 ec 为 0（并不算错） */
  return !ec;
}

/* 文件大小；取不到返回 -1。 */
long long fileSize(const fs::path& p)
{
  std::error_code ec;
  auto n = fs::file_size(p, ec);
  if (ec)
    return -1;
  return static_cast<long long>(n);
}

/* 改名；失败返回 false（不抛）。 */
bool renameFile(const fs::path& from, const fs::path& to)
{
  std::error_code ec;
  fs::rename(from, to, ec);
  return !ec;
}

} /* namespace */
#endif /* _WIN32 */

Logger_File::Logger_File(const char* loggerName)
  : Logger(loggerName), indent(13), width(79),
    m_maxBytes(20 * 1024 * 1024), m_fileDay(0), m_file(nullptr),
    m_lastLogTime(0)
{
  m_filename[0] = '\0';
  m_logDir[0] = '\0';
}

Logger_File::~Logger_File()
{
  closeFile();
}

void Logger_File::write(int /*level*/, const char *logname, const char *message)
{
  if (m_logDir[0] != '\0') {
    // 滚动日志模式：跨日 / 超上限自动切新文件
    rotateIfNeeded();
    if (!m_file)
      return;
  } else if (!m_file) {
    // 固定文件名模式：首次写入时备份旧文件并新建
    if (m_filename[0] == '\0')
      return;
#ifdef _WIN32
    /*
     * 先把旧日志改名成 .bak 再新建（保留上一次运行的日志）。
     * 用宽字符路径——m_filename 是 UTF-8，直接喂给 rename 会按
     * ANSI 代码页解释，中文目录下改名失败、旧日志被覆盖。
     */
    char bakFilename[PATH_MAX];
    if (snprintf(bakFilename, sizeof(bakFilename),
                 "%s.bak", m_filename) >= (int)sizeof(bakFilename)) {
      removeIfExists(toPath(m_filename));
    } else {
      const fs::path src = toPath(m_filename);
      const fs::path bak = toPath(bakFilename);
      removeIfExists(bak);
      renameFile(src, bak);
    }
    m_file = _wfopen(toPath(m_filename).c_str(), L"w+");
#else
    char bakFilename[PATH_MAX];
    if (snprintf(bakFilename, sizeof(bakFilename),
                 "%s.bak", m_filename) >= (int)sizeof(bakFilename)) {
      remove(m_filename);
    } else {
      remove(bakFilename);
      rename(m_filename, bakFilename);
    }
    m_file = fopen(m_filename, "w+");
#endif
    if (!m_file) return;
  }

  time_t current = time(nullptr);
  if (current != m_lastLogTime) {
    m_lastLogTime = current;
    fprintf(m_file, "\n%s", ctime(&m_lastLogTime));
  }

  fprintf(m_file," %s:", logname);
  // column / wordLen 都是「打印出来的字符数」，用 size_t 更贴合
  // strlen 的返回值类型，也避免 size_t→int 的收窄告警（C4267/C4244）。
  // indent/width 是 int，比较时统一转成 size_t。
  size_t column = strlen(logname) + 2;
  if (column < static_cast<size_t>(indent)) {
    fprintf(m_file,"%*s",indent-static_cast<int>(column),"");
    column = static_cast<size_t>(indent);
  }
  while (true) {
    const char* s = strchr(message, ' ');
    size_t wordLen;
    if (s) wordLen = s-message;
    else wordLen = strlen(message);

    if (column + wordLen + 1 > static_cast<size_t>(width)) {
      fprintf(m_file,"\n%*s",indent,"");
      column = static_cast<size_t>(indent);
    }
    fprintf(m_file," %.*s",static_cast<int>(wordLen),message);
    column += wordLen + 1;
    message += wordLen + 1;
    if (!s) break;
  }
  fprintf(m_file,"\n");
  fflush(m_file);
}

void Logger_File::rotateIfNeeded()
{
  time_t now = time(nullptr);

  struct tm tmNow;
  struct tm tmStart;
#ifdef WIN32
  localtime_s(&tmNow, &now);
  localtime_s(&tmStart, &m_fileDay);
#else
  localtime_r(&now, &tmNow);
  localtime_r(&m_fileDay, &tmStart);
#endif

  bool needRotate = (m_file == nullptr);

  if (!needRotate) {
    // 跨日：年份或一年中的第几天变化
    if (tmNow.tm_year != tmStart.tm_year || tmNow.tm_yday != tmStart.tm_yday)
      needRotate = true;
    // 超过单文件上限
    if (!needRotate) {
#ifdef _WIN32
      long long size = fileSize(toPath(m_filename));
      if (size >= 0 && size > m_maxBytes)
        needRotate = true;
#else
      struct stat st;
      if (stat(m_filename, &st) == 0 && st.st_size > m_maxBytes)
        needRotate = true;
#endif
    }
  }

  if (!needRotate)
    return;

  // 生成新文件名：目录/年月日时分秒.log
  char base[64];
  strftime(base, sizeof(base), "%Y%m%d%H%M%S.log", &tmNow);

  char newPath[PATH_MAX];
  if (snprintf(newPath, sizeof(newPath), "%s/%s", m_logDir, base)
      >= (int)sizeof(newPath))
    return;

  closeFile();
  snprintf(m_filename, sizeof(m_filename), "%s", newPath);
  m_fileDay = now;

  /* 确保日志目录存在（首次运行时安装目录下可能还没有 logs） */
  core::mkdir_p(m_logDir, 0755);

#ifdef _WIN32
  m_file = _wfopen(toPath(m_filename).c_str(), L"w+");
#else
  m_file = fopen(m_filename, "w+");
#endif
}

void Logger_File::setLogDir(const char* dir, long maxBytes)
{
  closeFile();
  m_logDir[0] = '\0';
  if (dir && strlen(dir) < sizeof(m_logDir))
    strcpy(m_logDir, dir);
  m_maxBytes = (maxBytes > 0) ? maxBytes : (20L * 1024 * 1024);
}

const char* Logger_File::ensureRotated()
{
  if (m_logDir[0] == '\0')
    return nullptr;
  rotateIfNeeded();
  return m_filename;
}

void Logger_File::setFilename(const char* filename)
{
  closeFile();
  m_filename[0] = '\0';
  if (strlen(filename) >= sizeof(m_filename))
    return;
  strcpy(m_filename, filename);
}

void Logger_File::setFile(FILE* file)
{
  closeFile();
  m_file = file;
}

void Logger_File::closeFile()
{
  if (m_file) {
    fclose(m_file);
    m_file = nullptr;
  }
}

static Logger_File logger("file");

bool core::initFileLogger(const char* filename)
{
  logger.setFilename(filename);
  logger.registerLogger();
  /*
   * 返回值语义：**真的打开了文件**才返回 true。
   *
   * 以前无条件 return true——路径不可写（Program Files 下无权限、盘符
   * 不存在）时 fopen 失败，调用方以为日志起来了，实际全丢。
   * 现在显式打开一次探测：成功就留着这个 FILE*，失败返回 false。
   */
  return logger.openNow();
}

const char* core::initRollingFileLogger(const char* dir, long maxBytes)
{
  logger.setLogDir(dir, maxBytes);
  logger.registerLogger();
  return logger.ensureRotated();
}

bool Logger_File::openNow()
{
  if (m_filename[0] == '\0')
    return false;

  if (m_file)
    return true;

  /*
   * 只做**可写性探测**，不保留句柄。
   *
   * 为什么不直接留着：write() 的固定文件名分支里有「先把上一次的日志
   * 改名成 .bak，再以 w+ 新建」的语义。这里若把 m_file 打开，write()
   * 会看到 m_file 非空而**跳过备份**，旧日志就被静默替换了。
   *
   * 探测本身会顺手创建空文件——这正是调用方想要的（能确认日志路径
   * 真的可用），只是之后第一次 write() 会把它改名成 .bak 再新建，
   * 留一个空的 .bak，无害。
   */
#ifdef _WIN32
  FILE* probe = _wfopen(toPath(m_filename).c_str(), L"a");
#else
  FILE* probe = fopen(m_filename, "a");
#endif
  if (!probe)
    return false;
  fclose(probe);
  return true;
}
