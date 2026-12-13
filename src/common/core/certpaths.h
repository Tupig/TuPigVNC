/* Copyright (C) 2026 TuPigVNC Team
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

#ifndef CORE_CERTPATHS_H
#define CORE_CERTPATHS_H

#include <string>

namespace core {

  /*
   * X.509 证书文件的安装布局搜索（验收表 C6 / C8）。
   *
   * 为什么放在 core 层：真正的调用方 CSecurityTLS.cxx 只在 GNUTLS_FOUND
   * 时编译，而本机构建里没有 gnutls 本体——把逻辑留在那里就既编不到也
   * 验不了。这里的代码不依赖 GnuTLS，任何平台都能编、能测。
   *
   * 两个候选位置：
   *   · 新位置（首选）：{app}\User
   *       其中 {app} 由 exe 目录推出：exe 在 {app}\bin\ 时上一级就是
   *       {app}，绿色版（exe 直接在根）时 exe 目录本身就是 {app}。
   *       算法与托管侧 AppPaths.ResolveRoot 完全一致（见该文件注释），
   *       两边必须同源。
   *   · 旧位置（兼容） ：exe 同级 + User
   *       也就是「exe 所在目录」直接拼 User，**不经过** resolveAppRoot。
   *       这是旧版 getvncconfigdir() 在安装目录可写时的实际结果。
   *
   * 为什么旧位置不能写成 {app}\bin\User：那只是安装布局下的**巧合**。
   * 绿色版 exe 就在根、没有 bin 层，旧位置本来就该等于新位置
   * （{app}\User），回退才有意义；写死 bin 会造出一个从来没人放过
   * 文件的 {app}\bin\User，回退等于没有。
   *
   * ⚠️ 本头文件只做**纯路径计算 + 文件存在性判断**，不处理
   * 「安装目录不可写时回退到 %LOCALAPPDATA%」——那条回退属于
   * getvncconfigdir() 的职责，由调用方组合（见 CSecurityTLS.cxx）。
   * 验收表 C6 明确要求两者分开验，不混进证书搜索顺序。
   */

  /*
   * 证书文件的选中位置。
   *
   * 为什么要区分「没找到」和「找到了但读不了」：
   *   C8 要求「无法读」与「缺失」分开处理——新位置**确认缺失**才回退
   *   到旧位置；新位置存在但打不开时**不能**回退（否则会用一份过期的
   *   旧证书顶替，用户以为在验证新证书）。
   */
  enum class CertSource
  {
    /* 新位置（{app}\User）。两处都没有、或无法判断时也选它。 */
    NewLocation,
    /* 旧位置（exe 同级 \User）。仅当新位置确认缺失、旧位置可用时。 */
    OldLocation,
  };

  /*
   * 由 **exe 所在目录** 推出应用根目录 {app}。
   *
   * 规则与 AppPaths.ResolveRoot 同款：
   *   · 末段是 bin（不区分大小写）→ 取上一级；
   *   · 否则原样返回（绿色版）。
   * exeDir 为空时返回空串。
   */
  std::string resolveAppRoot(const std::string& exeDir);

  /* {app}\User（新位置）。exeDir 为空时返回空串。 */
  std::string newCertDir(const std::string& exeDir);

  /*
   * exe 同级 + User（旧位置）。
   *
   * 直接对 exeDir 拼 "User"，**不经过** resolveAppRoot——这就是旧版
   * getvncconfigdir() 在安装目录可写时返回的目录。
   * exeDir 为空时返回空串。
   */
  std::string oldCertDir(const std::string& exeDir);

  /*
   * 为某个证书文件挑选位置。**纯搜索**，两个目录都从参数来。
   *
   * 为什么要传两个目录而不是 exeDir：旧位置在「安装目录可写」时是
   * exe 同级 \User，不可写时是 %LOCALAPPDATA%\TuPigVNC（旧版证书就
   * 放在那里）。把目录作为参数，调用方才能把这个平台相关的回退
   * 做在 core 外面，本函数保持纯函数、可测。
   *
   * 判据（逐条对应验收表 C6）：
   *   · 新位置文件存在且可读  → NewLocation
   *   · 新位置文件确认缺失、旧位置文件存在且可读 → OldLocation
   *   · 两处都缺失            → NewLocation（默认路径，不引入第三处）
   *   · 新位置存在但不可读 / 无法确认是否缺失 → NewLocation（C8：不回退）
   *   · 新旧路径相同（绿色版 exe 就在根、没有 bin 层）→ 只查一次
   *
   * 只做判断，不缓存——「初始化选一次」由调用方（全局参数构造）保证。
   * 这样本函数是纯函数，测试可以任意调用。
   *
   * fileName 是文件名（如 "x509_ca.pem"），不含路径分隔符。
   */
  CertSource selectCertSource(const std::string& newDir,
                              const std::string& oldDir,
                              const std::string& fileName);

  /*
   * 便捷入口：选出完整路径。语义同 selectCertSource。
   * 两个目录都为空时返回空串（对应 C10：目录不可得）。
   *
   * 同样不缓存——CA 和 CRL 各自调用一次，各得各的结果，
   * 不会共用同一个静态缓冲（那会让两个文件互相覆盖）。
   */
  std::string selectCertPath(const std::string& newDir,
                             const std::string& oldDir,
                             const std::string& fileName);

} // namespace core

#endif /* CORE_CERTPATHS_H */
