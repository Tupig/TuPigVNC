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

#ifndef CORE_XDGDIRS_H
#define CORE_XDGDIRS_H

#include <sys/stat.h>

#include <string>

#ifdef _WIN32
#include <functional>
#include <string>
#endif

namespace core {

  /*
   * 「这是哪一类用户数据」的分类——**只影响回退落点**。
   *
   * 为什么要分类（2026-12-24）：
   *   · State（日志）：是**给人看的**。服务以 LocalSystem 身份运行时，
   *     回退到 %LOCALAPPDATA% 会落到 SYSTEM 账户自己的目录，
   *     本机普通用户看不到 → 「服务在跑、日志没人看得见」。
   *   · Config / Data（证书、已知主机等）：是**给机器用的**。
   *     它们由服务自己读，落在哪都能工作；而证书位置一动就可能
   *     影响既有安装的握手，所以**保持原行为**（一律 LocalAppData），
   *     不跟着日志一起改。
   *
   * 分开是为了把改动面收窄到「人能看到的日志」这一件事上。
   */
  enum class DataDirKind {
    Config,
    Data,
    State,
  };

  /*
   * 生成一个用于「目录可写探测」的**唯一**文件名（含 ".write_probe_" 前缀）。
   *
   * 为什么必须唯一：两个实例同时启动探测同一目录时，固定名会让
   * A 建的探针被 B 覆盖、再被 A 删掉 → 其中一个误判「不可写」而把
   * 配置写到另一个位置。更糟的是，如果用户目录里本来就有个叫
   * ".write_probe" 的文件，固定名会**截断并删掉**它。
   *
   * 暴露成公开函数是为了**可测**：连续两次调用必须返回不同名字，
   * 这是固定名与唯一名的确定性差异（不依赖线程调度运气）。
   */
  std::string makeWriteProbeName();

  /*
   * 目录是否可写：存在、是目录、且能在里面创建并删除探测文件。
   *
   * 这是 getvncconfigdir() 判断「要不要回退 %LOCALAPPDATA%」的依据
   * ——目录存在不代表可写（Program Files 下普通用户可读不可写）。
   * 不存在、是文件、无权限都返回 false。
   */
  bool isWritableDir(const std::string& dir);

  /*
   * 获取用户主目录。
   * 如果设置了 HOME 环境变量，则使用它。
   * 否则通过 getpwuid 函数获取主目录。
   *
   * 失败时返回 NULL。
   */
  const char* getuserhomedir();

  /*
   * 回退落点选择（**纯函数**：不碰文件系统、不读环境变量）。
   *
   * 不变量（对所有合法输入必须成立）：
   *   · kind == State 且 isLocalSystem == true
   *     → 结果必须是「普通用户可读」的位置（programData）；
   *       服务进程写的日志要能被本机普通用户看到。
   *   · kind == State 且 isLocalSystem == false
   *     → 结果必须是「该用户可写」的位置（localAppData）；
   *       普通用户写不进公共数据目录。
   *   · kind == Config / Data → 结果**恒为** localAppData（保持原行为）。
   *     证书、已知主机这些是给机器用的，服务自己读得到就行；
   *     改了位置可能让既有安装的握手出问题，不跟着日志一起动。
   *   · 该身份对应的来源为空 → 返回**空串**（无路可走），
   *     调用方据此返回 nullptr。
   *
   * 为什么必须按身份区分（2026-12-24）：
   *   服务以 LocalSystem 身份运行时，%LOCALAPPDATA% 指向
   *   **SYSTEM 账户自己的**AppData 目录——本机普通用户根本看不到，
   *   于是「服务在跑、日志没人看得见」，这正是被控端最需要日志的
   *   场景（那台机器往往没人盯着）。
   *   反过来，普通用户自己跑时若落 ProgramData，日志写不进去
   *   （哑掉），那是另一种故障。
   *   两个方向都是缺陷，所以不能一刀切用一个目录。
   */
  std::string selectFallbackDataDir(DataDirKind kind,
                                    bool isLocalSystem,
                                    const std::string& localAppDataUtf8,
                                    const std::string& programDataUtf8);

  /*
   * 当前进程是否以 **LocalSystem（SYSTEM 账户）** 身份运行。
   *
   * 服务方式运行的被控端就是 SYSTEM 身份（CreateService 默认
   * SERVICE_AUTO_START + LocalSystem）。SYSTEM 的 %LOCALAPPDATA%
   * 指向它**自己账户的** AppData 目录，本机普通用户完全看不到。
   *
   * 非 Windows 恒返回 false（那边没有这个身份模型）。
   */
  bool isLocalSystemProcess();

#ifdef _WIN32
  /*
   * **仅供测试**：替换「当前进程是否 SYSTEM」的判定实现。
   *
   * 传 nullptr 恢复默认实现（查进程令牌）。
   *
   * 为什么需要：默认实现依赖真实令牌，本机跑测试时是普通用户，
   * 永远返回 false → 「SYSTEM 时选 ProgramData」这条分支测不到。
   * 接缝让测试能注入 true，把该分支真正跑到。
   */
  void setLocalSystemDetectorForTest(std::function<bool()> detector);
#endif

  /*
   * 获取 VNC 配置目录。在类 Unix 系统上，为以下之一：
   * - $XDG_CONFIG_HOME/tigervnc
   * - $HOME/.config/tigervnc
   * 在 Windows 上，为安装目录下的 "User" 文件夹
   * （当该文件夹不可写时，回退到 %LOCALAPPDATA%/TuPigVNC）。
   *
   * 失败时返回 NULL。
   */
  const char* getvncconfigdir();

  /*
   * 获取用于 X.509 已知主机的 VNC 数据目录。
   * 在类 Unix 系统上，为以下之一：
   * - $XDG_DATA_HOME/tigervnc
   * - $HOME/.local/share/tigervnc
   * 在 Windows 上，为安装目录下的 "User" 文件夹
   * （当该文件夹不可写时，回退到 %LOCALAPPDATA%/TuPigVNC）。
   *
   * 失败时返回 NULL。
   */
  const char* getvncdatadir();

  /*
   * 获取 VNC **日志**目录（Windows 安装布局）。
   *
   * 布局规则（2026-12-24 已批准：「日志都应该在 {app}\logs 目录下」）：
   *   · 安装布局（exe 在 {app}\bin\）→ {app}\logs
   *     —— 与客户端的日志目录**完全一致**（客户端 RunLog 走 AppPaths.LogDir）。
   *   · 绿色版（exe 直接在 {app}）→ {app}\logs（同样成立）。
   *
   * 为什么不能沿用 getvncstatedir()：
   *   getvncstatedir() 算的是「exe 同级 + User」，即 {app}\bin\User——
   *   和客户端的 {app}\logs 对不上，同一台机器上日志散在两个地方，
   *   用户找日志要同时看 {app}\logs 和 {app}\bin\User\logs。
   *   （历史上还有第三处：{app}\User\logs——那是客户端把旧版
   *   {app}\bin\User 整个搬回 {app}\User 时顺带搬过去的。）
   *
   * 不可写时的回退按身份分路（见 selectFallbackDataDir）：
   *   · LocalSystem（服务方式）→ %ProgramData%\TuPigVNC\logs
   *     本机普通用户可读——服务写的日志要有人看得见。
   *   · 普通用户 → %LOCALAPPDATA%\TuPigVNC\logs（必然可写）。
   *
   * 非 Windows：返回 getvncstatedir()（Unix 的 XDG_STATE_HOME 语义正确，
   * 不该被 Windows 的安装布局规则污染）。
   *
   * 失败时返回 NULL。
   */
  const char* getvnclogdir();

  /*
   * 由 **exe 所在目录** 推出日志目录 {app}\logs（**纯函数**）。
   *
   * 不变量（对所有合法输入必须成立）：
   *   · exeDir 的末段是 "bin"（不区分大小写）→ 结果是 **exeDir 的上一级**
   *     + "\logs"（即安装布局 {app}\bin\ → {app}\logs）。
   *   · 其它情况 → 结果是 exeDir + "\logs"（绿色版）。
   *   · exeDir 为空 → 返回**空串**（无路可走）。
   *   · 结果必须以 "\logs" 结尾（可判定）。
   *
   * 为什么要有这个函数（2026-12-24）：
   *   被控端日志要和客户端落在**同一个目录**（{app}\logs），不然同一台
   *   机器上日志散成 {app}\logs / {app}\bin\User\logs / {app}\User\logs
   *   三处，用户排查时不知道该看哪个。
   *   这条规则必须和托管侧 AppPaths.ResolveRoot 同源，所以单独抽成
   *   纯函数、可穷举测试，而不是散在路径拼接里。
   */
  std::string resolveAppLogDir(const std::string& exeDir);

  /*
   * 获取 VNC 状态（日志）目录。在类 Unix 系统上，为以下之一：
   * - $XDG_STATE_HOME/tigervnc
   * - $HOME/.local/state/tigervnc
   * 在 Windows 上，为安装目录下的 "User" 文件夹
   * （当该文件夹不可写时回退）。
   *
   * ⚠️ Windows 的回退落点**按当前身份分路**（见 selectFallbackDataDir）：
   *   · 以 LocalSystem 身份运行（= 服务方式）→ %ProgramData%\TuPigVNC
   *     本机普通用户可读——服务写的日志要有人看得见。
   *   · 普通用户 → %LOCALAPPDATA%\TuPigVNC（必然可写）。
   *
   * 失败时返回 NULL。
   */
  const char* getvncstatedir();

  /*
   * 获取 VNC 安装根目录（包含可执行文件的文件夹）。
   * 用于滚动日志目录。在 Windows 上为 exe 所在文件夹；
   * 其他平台返回 NULL。
   *
   * 失败时返回 NULL。
   */
  const char* getvncinstallroot();

  /*
   * 递归创建目录。便于创建上述目录所需的嵌套目录结构。
   */
  int mkdir_p(const char *path, mode_t mode);

#ifdef _WIN32
  /*
   * **仅供测试**：替换「取系统特殊文件夹」的实现。
   *
   * 接缝签名是「给定 CSIDL，返回 **UTF-8 字节串**」——故意放在
   * 「取路径 + 转码」这一整段，而不是只放宽字符层。缺陷的实质是
   * 「ANSI 版 API 返回系统代码页字节、而下游按 UTF-8 解」，差异发生在
   * **从系统取路径的那一刻**；接缝只暴露宽字符的话，注入的假 provider
   * 会整段绕开真正被修的代码。
   *
   * 传 nullptr 恢复默认实现。
   */
  void setSpecialFolderProviderForTest(
      std::function<bool(int csidl, std::string& utf8Out)> provider);

  /*
   * **仅供测试**：走**生产实现**取特殊文件夹，返回 UTF-8 字节串。
   *
   * 用来钉「生产实现必须用宽字符版 API 并正确转 UTF-8」这个契约
   * ——ANSI 变异（`SHGetSpecialFolderPath` + 代码页转换）会打红它。
   * 本机用户名是 ASCII 时，这条用例的价值在于**结构/语义**而非
   * 运行期差异；但它能防住「有人把实现改回 ANSI 版」。
   */
  bool querySpecialFolderDefaultForTest(int csidl, std::string& outUtf8);
#endif
}

#endif /* CORE_XDGDIRS_H */
