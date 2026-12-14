/* Copyright (C) 2010 TightVNC Team.  All Rights Reserved.
 * Copyright 2021-2023 Pierre Ossman for Cendio AB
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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <assert.h>
#include <errno.h>
#include <sys/types.h>
#include <sys/stat.h>

#ifndef WIN32
#include <pwd.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#else
#include <windows.h>
#include <wininet.h> /* MinGW 需要它 */
#include <shlobj.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>
#include <string>
#include <filesystem>
#include <fstream>
#include <system_error>
#define stat _stat
#define mkdir(path, mode) mkdir(path)
#endif

#include <core/xdgdirs.h>
#include <core/Platform.h>

#include <chrono>
#include <random>

#ifdef _WIN32
#include <functional>
#include <mutex>
#include <string>

/*
 * 「取系统特殊文件夹」的可注入接缝（**仅供测试**）。
 *
 * 为什么要注入：本机用户名是 ASCII 时，`SHGetSpecialFolderPath`（ANSI 版）
 * 和 `SHGetSpecialFolderPathW`（宽字符版）返回的**字节完全相同**——
 * 中文用户名机器上才会分叉。直接调真实 API 的测试在 ASCII 机器上
 * 恒绿，证明不了任何东西（VNC大脑 明确不接受恒绿用例）。
 *
 * 接缝故意放在**「取路径 + 转 UTF-8」这一整段**（而不是只放宽字符层）：
 * 缺陷的实质是「ANSI 版 API 返回系统代码页字节，而下游按 UTF-8 解」，
 * 差异发生在**从系统取路径的那一刻**。如果接缝只暴露宽字符，
 * 测试注入的假 provider 会**整段绕开**真正被修的代码，ANSI 变异
 * 就测不出来（VNC大脑 实测确认过这一点）。
 *
 * 所以注入的是「给定 CSIDL，返回**已经是 UTF-8 的字节串**」——
 * 默认实现里才调 `SHGetSpecialFolderPathW` + `core::narrow`。
 * 这样「默认实现到底用 ANSI 版还是宽字符版」就直接落在被测试的
 * 代码路径上。
 */
namespace {

std::mutex& specialFolderMutex()
{
  static std::mutex m;
  return m;
}

/*
 * 生产实现：宽字符版 API + core::narrow（CP_UTF8）。
 *
 * ⚠️ 这里**必须**是 `SHGetSpecialFolderPathW`——用 ANSI 版
 * `SHGetSpecialFolderPath` 会返回系统代码页字节（简体中文 = GBK），
 * 而调用方按 UTF-8 解，中文用户名下整个路径变成乱码。
 * 本机 ASCII 用户名下两者碰巧相同，所以这个错误只能靠代码审查和
 * 下面的注入用例守（用例注入的假 provider 不参与这条路径）。
 */
std::function<bool(int, std::string&)> makeDefaultSpecialFolderProvider()
{
  return [](int csidl, std::string& outUtf8) -> bool {
    wchar_t buf[PATH_MAX];
    if (SHGetSpecialFolderPathW(nullptr, buf, csidl, FALSE) == FALSE)
      return false;
    outUtf8 = core::narrow(std::wstring(buf));
    return true;
  };
}

std::function<bool(int, std::string&)>& specialFolderProviderRef()
{
  static std::function<bool(int, std::string&)> fn =
      makeDefaultSpecialFolderProvider();
  return fn;
}

/* 取特殊文件夹，返回 **UTF-8 字节串**。 */
bool querySpecialFolderUtf8(int csidl, std::string& outUtf8)
{
  std::function<bool(int, std::string&)> copy;
  {
    std::lock_guard<std::mutex> lock(specialFolderMutex());
    copy = specialFolderProviderRef();
  }
  return copy && copy(csidl, outUtf8);
}

} // namespace

void core::setSpecialFolderProviderForTest(
    std::function<bool(int csidl, std::string& utf8Out)> provider)
{
  std::lock_guard<std::mutex> lock(specialFolderMutex());
  specialFolderProviderRef() =
      provider ? std::move(provider) : makeDefaultSpecialFolderProvider();
}

/*
 * **仅供测试**：走**默认（生产）实现**取特殊文件夹，返回 UTF-8 字节串。
 *
 * 和 `setSpecialFolderProviderForTest` 的区别：那条测的是「注入的假
 * provider 之后下游怎么处理」，这条测的是**生产实现本身**——也就是
 * 「到底用不用宽字符版 API、有没有正确转 UTF-8」。ANSI 变异会直接
 * 打红这条。
 */
bool core::querySpecialFolderDefaultForTest(int csidl, std::string& outUtf8)
{
  return makeDefaultSpecialFolderProvider()(csidl, outUtf8);
}
#endif /* _WIN32 */

static const char* getvncdir(bool userDir, const char *xdg_env, const char *xdg_def)
{
  static char dir[PATH_MAX], legacy[PATH_MAX];

#ifndef WIN32
  struct stat st;
  char *homedir, *xdgdir;
  uid_t uid;
  struct passwd *passwd;

  homedir = getenv("HOME");
  if (homedir == nullptr) {
    uid = getuid();
    passwd = getpwuid(uid);
    if (passwd == nullptr) {
      /* 这里要不要输出错误信息？ */
      return nullptr;
    }
    homedir = passwd->pw_dir;
  }

  if (userDir)
    return homedir;

  xdgdir = getenv(xdg_env);
  if (xdgdir != nullptr && xdgdir[0] == '/')
    snprintf(dir, sizeof(dir), "%s/tigervnc", xdgdir);
  else
    snprintf(dir, sizeof(dir), "%s/%s/tigervnc", homedir, xdg_def);

  snprintf(legacy, sizeof(legacy), "%s/.vnc", homedir);

  return (stat(dir, &st) != 0 && stat(legacy, &st) == 0) ? legacy : dir;
#else
  (void) xdg_def;
  (void) xdg_env;

  /*
   * 用户主目录（~）：保持不变。
   *
   * ⚠️ 必须用宽字符版 SHGetSpecialFolderPathW + core::narrow：
   * 非 W 版是 ANSI API，返回**系统代码页**字节（简体中文 = GBK），
   * 而调用方按 UTF-8 解释（core::widen 用 CP_UTF8）——用户名含中文时
   * 整个路径被解成乱码。本机用户名是 ASCII 时两种编码碰巧一致，
   * 所以这个缺陷在 ASCII 机器上复现不出来，只能靠代码语义保证。
   */
  if (userDir) {
    std::string homeUtf8;
    if (!querySpecialFolderUtf8(CSIDL_PROFILE, homeUtf8))
      return nullptr;
    if (homeUtf8.size() >= sizeof(dir))
      return nullptr;
    snprintf(dir, sizeof(dir), "%s", homeUtf8.c_str());
    return dir;
  }

  /*
   * TuPigVNC：所有配置（选项、连接历史、日志、证书等）统一存到
   * 「安装目录\User」下，方便绿色迁移和备份。
   *
   * 如果安装目录不可写（例如装在 Program Files 但当前用户没有
   * 管理员权限），则回退到 %LOCALAPPDATA%\TuPigVNC，保证程序仍
   * 能正常保存配置。
   */
  {
    wchar_t exePathW[PATH_MAX];
    DWORD n = GetModuleFileNameW(nullptr, exePathW, PATH_MAX);
    if (n > 0 && n < PATH_MAX) {
      /* 去掉文件名，保留 exe 所在目录（含末尾分隔符） */
      wchar_t* slash = wcsrchr(exePathW, L'\\');
      if (slash == nullptr)
        slash = wcsrchr(exePathW, L'/');
      if (slash != nullptr) {
        *(slash + 1) = L'\0';
        std::string userDirUtf8 =
          core::narrow(std::wstring(exePathW) + L"User");
        snprintf(dir, sizeof(dir), "%s", userDirUtf8.c_str());
        core::mkdir_p(dir, 0755);

        /*
         * 试写探测文件，确认目录真的可写。
         *
         * 用唯一名（core::makeWriteProbeName），不能写死 ".write_probe"：
         *   · 用户目录里本来就有同名文件时，固定名会把它**截断并删掉**；
         *   · 两个实例同时启动探测时，会互相删对方刚建的文件，
         *     其中一个误判「不可写」而回退 LocalAppData——
         *     两个实例的配置/日志落到不同地方。
         * 与托管侧 HistoryStore.ResolveStateDir 的做法一致
         * （那边用 ".write_probe_" + Guid）。
         */
        if (core::isWritableDir(dir))
          return dir;
      }
    }
  }

  /*
   * 回退：%LOCALAPPDATA%\TuPigVNC（当前用户必然可写）。
   *
   * ⚠️ 同上一处：必须宽字符版 + core::narrow，否则中文用户名下
   * %LOCALAPPDATA% 路径会被解成乱码，回退目录本身就不存在。
   * 长度按 **UTF-8 字节数**算（localUtf8.size()），不是 strlen(dir)
   * ——dir 里可能残留旧内容。
   */
  {
    std::string localUtf8;
    if (!querySpecialFolderUtf8(CSIDL_LOCAL_APPDATA, localUtf8))
      return nullptr;
    if (localUtf8.size() + strlen("\\TuPigVNC") >= sizeof(dir))
      return nullptr;
    snprintf(dir, sizeof(dir), "%s\\TuPigVNC", localUtf8.c_str());
    return dir;
  }
#endif
}

const char* core::getuserhomedir()
{
  return getvncdir(true, nullptr, nullptr);
}

const char* core::getvncconfigdir()
{
  return getvncdir(false, "XDG_CONFIG_HOME", ".config");
}

const char* core::getvncdatadir()
{
  return getvncdir(false, "XDG_DATA_HOME", ".local/share");
}

const char* core::getvncstatedir()
{
  return getvncdir(false, "XDG_STATE_HOME", ".local/state");
}

const char* core::getvncinstallroot()
{
#ifdef WIN32
  static char dir[PATH_MAX];
  wchar_t exePathW[PATH_MAX];
  DWORD n = GetModuleFileNameW(nullptr, exePathW, PATH_MAX);
  if (n == 0 || n >= PATH_MAX)
    return nullptr;
  wchar_t* slash = wcsrchr(exePathW, L'\\');
  if (slash == nullptr)
    slash = wcsrchr(exePathW, L'/');
  if (slash == nullptr)
    return nullptr;
  *slash = L'\0';
  std::string utf8 = core::narrow(std::wstring(exePathW));
  snprintf(dir, sizeof(dir), "%s", utf8.c_str());
  return dir;
#else
  return nullptr;
#endif
}

int core::mkdir_p(const char *path_, mode_t mode)
{
#ifdef WIN32
  /*
   * Windows 上路径分隔符既可能是 '\' 也可能是 '/'，还可能是盘符
   * 或 UNC 前缀，手写的逐级 mkdir 很容易漏判。改用标准库处理，
   * 这些情况全部由它负责。
   *
   * 路径按 UTF-8 处理，先转成宽字符再交给文件系统，否则用户名等
   * 含非 ASCII 字符时会被当成 ANSI 代码页而乱码。
   */
  (void)mode;

  std::error_code ec;
  std::filesystem::create_directories(core::widen(path_), ec);
  return ec ? -1 : 0;
#else
  char *path = strdup(path_);
  char *p;

  /* POSIX 路径必然以 '/' 分隔，逐级创建以应用正确的权限位。 */
  for (p = path + 1; *p; p++) {
    if (*p == '/') {
      *p = '\0';
      if (mkdir(path, mode) == -1) {
        if (errno != EEXIST) {
          free(path);
          return -1;
        }
      }
      *p = '/';
    }
  }

  if (mkdir(path, mode) == -1) {
    free(path);
    return -1;
  }

  free(path);

  return 0;
#endif
}

std::string core::makeWriteProbeName()
{
  /*
   * 随机源用 random_device + 时钟混合：random_device 在部分 MinGW
   * 实现上是确定性的，加时间戳避免同一毫秒内两个进程拿到同一个值。
   *
   * static 是故意的——同一个进程内复用引擎，但每次调用都推进状态，
   * 因此连续调用必然得到不同结果（测试钉的就是这一点）。
   */
  static std::mt19937_64 rng(
      std::random_device{}()
      ^ static_cast<unsigned long long>(
            std::chrono::steady_clock::now().time_since_epoch().count()));

  char buf[32];
  std::snprintf(buf, sizeof(buf), ".write_probe_%016llx",
                static_cast<unsigned long long>(rng()));
  return std::string(buf);
}

bool core::isWritableDir(const std::string& dir)
{
  if (dir.empty())
    return false;

#ifdef WIN32
  /*
   * Windows：路径是 UTF-8 字节串，必须转宽字符再交给文件系统。
   * 窄字符版本按系统 ANSI 代码页解释，中文安装目录会指向错误位置
   * （见 certpaths.cxx 里 toPath 的说明）。
   */
  std::error_code ec;
  const std::filesystem::path dirPath = core::widen(dir);
  if (!std::filesystem::is_directory(dirPath, ec) || ec)
    return false;

  const std::filesystem::path probe =
      dirPath / core::widen(core::makeWriteProbeName());
  {
    std::ofstream out(probe, std::ios::binary);
    if (!out)
      return false;
    out << "";
    if (!out) {
      /* 写得进去但落盘失败（磁盘满、配额）也算不可写。 */
      out.close();
      std::error_code ignored;
      std::filesystem::remove(probe, ignored);
      return false;
    }
  }

  /*
   * 清理探针。删除失败不影响「可写」判断——文件已经建成功了。
   * 用 error_code 重载而不是抛异常版本：权限不足时它抛的是
   * filesystem_error，从清理路径冒出去会把「可写」误判成「不可写」，
   * 同时探针残留越积越多。
   */
  std::error_code removeEc;
  std::filesystem::remove(probe, removeEc);
  return true;
#else
  /* Unix：文件名本来就是字节串，直接用。 */
  struct stat st;
  if (stat(dir.c_str(), &st) != 0 || !S_ISDIR(st.st_mode))
    return false;

  const std::string probe = dir + "/" + core::makeWriteProbeName();
  FILE* fp = fopen(probe.c_str(), "w");
  if (fp == nullptr)
    return false;
  fclose(fp);
  remove(probe.c_str());
  return true;
#endif
}
