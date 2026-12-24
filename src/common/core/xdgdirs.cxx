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
#include <core/certpaths.h>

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

/*
 * 「当前进程是否 SYSTEM」的判定接缝（**仅供测试**）。
 *
 * 为什么必须有：默认实现查**进程令牌**（TokenUser 的 SID == S-1-5-18）。
 * 本机跑测试时是普通用户，永远返回 false → 「SYSTEM 时选 ProgramData」
 * 这条分支根本走不到，测了等于没测。
 *
 * 接缝放在「判定」这一层（而不是把路径计算整个替换掉）：
 * 路径计算本身要被真实验证（拼接规则、ProgramData 拼不拼 TuPigVNC），
 * 只把「是不是 SYSTEM」这个二元判断替换掉，两边都能真跑到。
 */
std::function<bool()>& localSystemDetectorRef()
{
  static std::function<bool()> fn = []() { return core::isLocalSystemProcess(); };
  return fn;
}

} // namespace

void core::setLocalSystemDetectorForTest(std::function<bool()> detector)
{
  std::lock_guard<std::mutex> lock(specialFolderMutex());
  localSystemDetectorRef() =
      detector ? std::move(detector) : []() { return core::isLocalSystemProcess(); };
}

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

/*
 * 当前进程是不是以 LocalSystem（SYSTEM 账户）身份运行。
 *
 * 实现：开进程令牌取 TokenUser，比较 SID 是否等于 S-1-5-18
 * （SECURITY_LOCAL_SYSTEM_RID / SECURITY_NT_AUTHORITY）。
 *
 * ⚠️ 为什么不用「看 %LOCALAPPDATA% 指向哪」来判断：
 *   那种间接推断依赖「SYSTEM 的 LocalAppData 是 systemprofile」这个
 *   约定，改了系统配置就不准。查令牌是**直接**判身份。
 *
 * 失败一律当作「不是 SYSTEM」：那会退回 LocalAppData，
 * 是原本的行为，不会让情况变糟。
 */
bool core::isLocalSystemProcess()
{
  HANDLE token = nullptr;
  if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
    return false;

  bool isSystem = false;
  DWORD needed = 0;
  GetTokenInformation(token, TokenUser, nullptr, 0, &needed);
  if (needed > 0) {
    std::vector<unsigned char> buf(needed);
    if (GetTokenInformation(token, TokenUser, buf.data(), needed, &needed)) {
      const TOKEN_USER* tu =
          reinterpret_cast<const TOKEN_USER*>(buf.data());
      SID_IDENTIFIER_AUTHORITY ntAuth = { SECURITY_NT_AUTHORITY };
      PSID systemSid = nullptr;
      if (AllocateAndInitializeSid(&ntAuth, 1,
                                   SECURITY_LOCAL_SYSTEM_RID,
                                   0, 0, 0, 0, 0, 0, 0, &systemSid)) {
        isSystem = EqualSid(tu->User.Sid, systemSid) ? true : false;
        FreeSid(systemSid);
      }
    }
  }
  CloseHandle(token);
  return isSystem;
}
#endif /* _WIN32 */

/*
 * 纯函数：按「当前是不是 SYSTEM 身份」选回退落点。
 *
 * 不变量（对所有合法输入必须成立）：
 *   · isLocalSystem == true  → 结果必须是「普通用户可读」的位置
 *     （programData）；服务进程写的日志要能被本机普通用户看到。
 *   · isLocalSystem == false → 结果必须是「该用户可写」的位置
 *     （localAppData）；普通用户写不进公共数据目录。
 *   · 两个来源都为空 → 返回**空串**（无路可走），调用方据此返回 nullptr。
 *
 * ⚠️ 为什么按身份分两路（2026-12-24）：
 *   服务以 LocalSystem 身份运行时，%LOCALAPPDATA% 指向 **SYSTEM 账户
 *   自己**的 AppData 目录，本机普通用户根本看不到 → 「服务在跑、
 *   日志没人看得见」，而这正是被控端最需要日志的场景（那台机器
 *   往往没人盯着）。
 *   反过来，普通用户自己跑时若落 ProgramData，日志**写不进去**
 *   （ProgramData 默认只有 Users: 只读，继承的写权限只给
 *   CREATOR OWNER）→ 哑掉，是另一种故障。
 *   两个方向都是缺陷，所以不能一刀切用一个目录。
 *
 * 纯函数（不碰文件系统、不读环境变量）→ 可以穷举输入空间。
 *
 * ⚠️ 放在 `#ifdef _WIN32` **之外**：这条不变量与平台无关（是「谁的
 * 数据放谁看得到」的业务规则），放进平台块里就等于在非 Windows
 * 上不成立、也测不了。
 */
std::string core::selectFallbackDataDir(DataDirKind kind,
                                        bool isLocalSystem,
                                        const std::string& localAppDataUtf8,
                                        const std::string& programDataUtf8)
{
  /* 只有日志（State）才按身份分路；证书/数据保持原行为。 */
  if (kind == DataDirKind::State && isLocalSystem) {
    /* 服务身份：落公共数据目录，普通用户可读。 */
    if (programDataUtf8.empty())
      return std::string();
    return programDataUtf8 + "\\TuPigVNC";
  }

  /* 普通用户、以及 Config/Data：一律自己的 LocalAppData，必然可写。 */
  if (localAppDataUtf8.empty())
    return std::string();
  return localAppDataUtf8 + "\\TuPigVNC";
}

/*
 * 纯函数：由 exe 所在目录推出日志目录 {app}\logs。
 *
 * 不变量（对所有合法输入必须成立）：
 *   · exeDir 末段是 "bin"（不区分大小写）→ 结果是 exeDir 的**上一级**
 *     + "\logs"（安装布局 {app}\bin\ → {app}\logs）。
 *   · 其它情况 → exeDir + "\logs"（绿色版）。
 *   · exeDir 为空 → 空串。
 *   · 非空结果必须以 "\logs" 结尾。
 *
 * 复用 core::resolveAppRoot（certpaths.h）——它就是托管侧
 * AppPaths.ResolveRoot 的同款算法（末段是 bin 就取上一级），
 * 两边必须同源，不能各写一份。
 */
std::string core::resolveAppLogDir(const std::string& exeDir)
{
  if (exeDir.empty())
    return std::string();

  const std::string root = core::resolveAppRoot(exeDir);
  if (root.empty())
    return std::string();

  /* 根目录结尾不带分隔符（resolveAppRoot 保证），直接拼 "\logs"。 */
  return root + "\\logs";
}

#ifndef WIN32
/*
 * 非 Windows：没有「LocalSystem 身份」这回事（服务模型不同），
 * 永远按普通用户处理。
 *
 * 保留这个函数是为了让调用方（getvncdir 的 Windows 分支之外的
 * 潜在复用点、以及测试代码）不必到处写 #ifdef。
 */
bool core::isLocalSystemProcess()
{
  return false;
}
#endif

static const char* getvncdir(bool userDir, const char *xdg_env, const char *xdg_def,
                             core::DataDirKind kind = core::DataDirKind::Config)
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
   * 回退：按**当前身份**选落点。
   *
   * ⚠️ 同上一处：必须宽字符版 + core::narrow，否则中文用户名下
   * %LOCALAPPDATA% 路径会被解成乱码，回退目录本身就不存在。
   *
   * 选哪一个由 core::selectFallbackDataDir 决定（纯函数，可穷举测）：
   *   · SYSTEM 身份（服务方式运行）→ %ProgramData%\TuPigVNC
   *     本机普通用户可读（实测 ProgramData 子目录继承 Users: 只读），
   *     服务写的日志才有人看得见。
   *   · 普通用户 → %LOCALAPPDATA%\TuPigVNC（必然可写）。
   *
   * ⚠️ 修之前这里是**无条件** LocalAppData：服务以 SYSTEM 跑时它指向
   * SYSTEM 账户自己的 AppData，本机普通用户根本看不到——「服务在跑、
   * 日志没人看得见」，而这正是被控端最需要日志的场景。
   */
  {
    std::string localUtf8;
    std::string programDataUtf8;
    querySpecialFolderUtf8(CSIDL_LOCAL_APPDATA, localUtf8);
    querySpecialFolderUtf8(CSIDL_COMMON_APPDATA, programDataUtf8);

    bool isSystem = false;
    {
      std::function<bool()> copy;
      {
        std::lock_guard<std::mutex> lock(specialFolderMutex());
        copy = localSystemDetectorRef();
      }
      if (copy)
        isSystem = copy();
    }

    const std::string fallback =
        core::selectFallbackDataDir(kind, isSystem, localUtf8, programDataUtf8);
    if (fallback.empty())
      return nullptr;

    /* 长度按 **UTF-8 字节数**算——dir 里可能残留旧内容。 */
    if (fallback.size() >= sizeof(dir))
      return nullptr;
    snprintf(dir, sizeof(dir), "%s", fallback.c_str());

    /*
     * ⚠️ 回退落点必须先建目录（2026-12-24 真机实测踩到）。
     *
     * 安装目录那一支有 core::mkdir_p(dir)，回退这一支**原本没有**。
     * 实测现象：把 exe 同级的 "User" 占成文件（模拟安装目录不可写）
     * 后跑被控端，回退目录 `…\TuPigVNC` **根本不存在**，
     * 一个日志文件都没落。
     *
     * 根因：回退分支只返回路径，不建目录；调用方随后要拼
     * "\\logs" 再 initFileLogger，探测打开失败 → 返回 false →
     * 「*:file:100」根本没设上 → 日志全丢。
     *
     * 所以这里必须 mkdir_p：回退落点是我们**自己**选的目录，
     * 有义务把它建出来。
     *
     * ⚠️ 别被环境变量骗了：回退落点来自 SHGetSpecialFolderPathW
     * （读用户注册表），**不是** %LOCALAPPDATA% 环境变量。
     * 本机 %LOCALAPPDATA% 被别的工具重定向到了别的盘，
     * 按环境变量去查目录会以为「没落盘」，其实是查错了地方。
     */
    core::mkdir_p(dir, 0755);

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
  return getvncdir(false, "XDG_CONFIG_HOME", ".config", DataDirKind::Config);
}

const char* core::getvncdatadir()
{
  return getvncdir(false, "XDG_DATA_HOME", ".local/share", DataDirKind::Data);
}

const char* core::getvncstatedir()
{
  /*
   * 状态目录。**按身份分路**：
   * 服务以 SYSTEM 身份跑时落 %ProgramData%\TuPigVNC，
   * 本机普通用户可读（实测 ProgramData 子目录继承 Users: 只读）。
   *
   * ⚠️ 注意：Windows 上被控端的日志目录**不走这里**，走
   * getvnclogdir()（{app}\logs）——那才是和客户端一致的位置。
   * 这个函数保留给「状态类数据」的通用用途。
   */
  return getvncdir(false, "XDG_STATE_HOME", ".local/state", DataDirKind::State);
}

/*
 * 日志目录。
 *
 * Windows（安装布局）：{app}\logs —— 与客户端**完全一致**
 * （客户端 RunLog 走 AppPaths.LogDir = RootDir + "logs"）。
 *
 * 不写这里是踩过的坑（2026-12-24）：
 *   被控端原来用 getvncstatedir()，它算的是「exe 同级 + User」，
 *   在安装布局下就是 {app}\bin\User —— 和客户端的 {app}\logs 对不上。
 *   再加上客户端把旧版 {app}\bin\User 整个搬回 {app}\User 时顺带
 *   搬走了被控端的历史日志，同一台机器上日志散成**三处**：
 *     {app}\logs（客户端）
 *     {app}\bin\User\logs（被控端新行为）
 *     {app}\User\logs（迁移带来的被控端历史日志）
 *   用户排查时不知道该看哪个。已批准的决定（2026-12-24）：
 *   「日志都应该在 {app}\logs 目录下」。
 *
 * Unix：保持 getvncstatedir() 原样（XDG_STATE_HOME 语义正确，
 * 不该被 Windows 的安装布局规则污染）。
 */
const char* core::getvnclogdir()
{
#ifdef WIN32
  static char dir[PATH_MAX];

  /* exe 目录 → {app}\logs（纯函数，规则与客户端同源）。 */
  wchar_t exePathW[PATH_MAX];
  DWORD n = GetModuleFileNameW(nullptr, exePathW, PATH_MAX);
  if (n > 0 && n < PATH_MAX) {
    /* 去掉文件名，只留目录。 */
    wchar_t* slash = wcsrchr(exePathW, L'\\');
    if (slash == nullptr)
      slash = wcsrchr(exePathW, L'/');
    if (slash != nullptr) {
      *slash = L'\0';
      const std::string exeDirUtf8 = core::narrow(std::wstring(exePathW));
      const std::string logDir = core::resolveAppLogDir(exeDirUtf8);
      if (!logDir.empty() && logDir.size() < sizeof(dir)) {
        snprintf(dir, sizeof(dir), "%s", logDir.c_str());
        core::mkdir_p(dir, 0755);

        /*
         * 可写才用。装在 Program Files 下时普通用户可能写不了
         * （安装器给 {app}\logs 授了 users-modify，但用户手动装到
         * 别的位置就不一定）→ 走下面的回退。
         */
        if (core::isWritableDir(dir))
          return dir;
      }
    }
  }

  /*
   * 回退：按身份分路（与 getvncdir 的回退同一套规则）。
   *   · SYSTEM（服务方式）→ %ProgramData%\TuPigVNC\logs
   *     本机普通用户可读——服务写的日志要有人看得见。
   *   · 普通用户 → %LOCALAPPDATA%\TuPigVNC\logs（必然可写）。
   */
  {
    std::string localUtf8;
    std::string programDataUtf8;
    querySpecialFolderUtf8(CSIDL_LOCAL_APPDATA, localUtf8);
    querySpecialFolderUtf8(CSIDL_COMMON_APPDATA, programDataUtf8);

    bool isSystem = false;
    {
      std::function<bool()> copy;
      {
        std::lock_guard<std::mutex> lock(specialFolderMutex());
        copy = localSystemDetectorRef();
      }
      if (copy)
        isSystem = copy();
    }

    /* 复用同一套纯函数，保证两处回退规则**不会走样**。 */
    const std::string fallback =
        core::selectFallbackDataDir(DataDirKind::State, isSystem,
                                    localUtf8, programDataUtf8);
    if (fallback.empty())
      return nullptr;

    std::string logDir = fallback + "\\logs";
    if (logDir.size() >= sizeof(dir))
      return nullptr;
    snprintf(dir, sizeof(dir), "%s", logDir.c_str());
    /* 回退落点是我们自己选的目录，有义务把它建出来。 */
    core::mkdir_p(dir, 0755);
    return dir;
  }
#else
  return getvncstatedir();
#endif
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
