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
#endif

namespace core {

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
   * 获取 VNC 状态（日志）目录。在类 Unix 系统上，为以下之一：
   * - $XDG_STATE_HOME/tigervnc
   * - $HOME/.local/state/tigervnc
   * 在 Windows 上，为安装目录下的 "User" 文件夹
   * （当该文件夹不可写时，回退到 %LOCALAPPDATA%/TuPigVNC）。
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
