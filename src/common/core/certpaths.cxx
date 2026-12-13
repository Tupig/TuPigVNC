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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <cctype>
#include <filesystem>
#include <fstream>
#include <string>
#include <system_error>

#include <core/certpaths.h>

#ifdef _WIN32
#include <core/Platform.h>
#endif

namespace {

namespace fs = std::filesystem;

/*
 * 把内部统一使用的 UTF-8 字节串转成文件系统路径。
 *
 * 为什么必须转：项目内部（core::narrow 的输出，见 PlatformWin32.cxx:46）
 * 一律是 UTF-8 字节串，而 Windows 上 std::filesystem / std::fopen 的
 * **窄字符**重载按系统 ANSI 代码页（简体中文是 GBK）解释路径。安装目录
 * 含中文时（如 D:\我的软件\TuPigVNC），UTF-8 字节被当 GBK 拆开，路径
 * 直接指向不存在的文件——证书明明在那儿却判成缺失，回退到旧位置。
 *
 * 解法是构造 std::filesystem::path 时给**宽字符**串，走宽字符重载；
 * 之后所有基于 path 的操作（status / ifstream / create_directories）
 * 都继承这个编码。Unix 上文件名本来就是 UTF-8 字节串，直接构造即可。
 */
fs::path toPath(const std::string& s)
{
#ifdef _WIN32
  return fs::path(core::widen(s));
#else
  return fs::path(s);
#endif
}

/*
 * 反方向：把文件系统路径转回内部统一的 UTF-8 字节串。
 *
 * 为什么不能直接用 fs::path::string()：Windows 上它按系统 ANSI 代码页
 * 转换，中文路径会变成 GBK 字节串——刚用 toPath 转成宽字符的成果又
 * 被破坏，后续再 toPath 一次就是双重转码，路径彻底错乱。
 * 必须走 wstring() + core::narrow（CP_UTF8）。
 */
std::string fromPath(const fs::path& p)
{
#ifdef _WIN32
  return core::narrow(p.wstring());
#else
  return p.string();
#endif
}

/*
 * 文件状态。
 *
 * 三态而不是两态：C8 要求把「确认缺失」和「存在但读不了」分开。
 * 前者可以回退到旧位置，后者绝对不能——回退就等于拿一份过期的旧证书
 * 顶替，用户以为在用新证书验证。
 */
enum class FileState
{
  Missing,      /* 确认不存在（ENOENT） */
  Readable,     /* 存在且能打开读取 */
  Unreadable,   /* 存在但打不开（权限、被独占、是目录等），或无法判断 */
};

FileState probeFile(const std::string& path)
{
  std::error_code ec;

  /* 先 stat：不存在直接是 Missing，这一步能明确区分「缺失」与其它错误。 */
  auto status = fs::status(toPath(path), ec);
  if (ec)
  {
    /*
     * status 失败分两种：
     *   · ENOENT（文件不存在）→ 确认缺失；
     *   · 其它（权限不足、路径过长、设备错误等）→ 无法确认，
     *     按「不可读」处理，不回退。
     */
    if (ec == std::errc::no_such_file_or_directory)
      return FileState::Missing;
    return FileState::Unreadable;
  }

  /* 目录不是证书文件，按不可读处理（不回退，也不假装读到了）。 */
  if (!fs::is_regular_file(status))
    return FileState::Unreadable;

  /*
   * 存在性已确认，再试真正打开一次。
   *
   * 为什么不能只看 status：文件可能存在但权限不足 / 被独占，
   * 这时选它会在握手阶段失败，而用户完全不知道可以回退。
   * 但**不能**因此回退——C8 明确要求这种情况保持在新位置并报错。
   *
   * 用 ifstream 而不是 fopen：ifstream 接受 std::filesystem::path
   * 重载（C++17 起保证走宽字符），fopen 的窄字符版本会被 ANSI 代码页
   * 坑（见 toPath 注释）。
   */
  std::ifstream probe(toPath(path), std::ios::binary);
  if (!probe)
    return FileState::Unreadable;
  return FileState::Readable;
}

/* 去掉末尾分隔符（保留裸盘符 "C:\" 这种根）。 */
std::string trimTrailingSep(const std::string& s)
{
  std::string result = s;
  while (result.size() > 1
         && (result.back() == '/' || result.back() == '\\'))
  {
    /* 裸盘符 "C:\" 削成 "C:" 会变成「盘符相对路径」，必须保留。 */
    if (result.size() == 3 && result[1] == ':')
      break;
    result.pop_back();
  }
  return result;
}

std::string parentDir(const std::string& dir)
{
  return fromPath(toPath(dir).parent_path());
}

/* 目录最后一段是否是 "bin"（不区分大小写，与 AppPaths.ResolveRoot 一致）。 */
bool lastSegmentIsBin(const std::string& dir)
{
  std::string name = fromPath(toPath(dir).filename());
  if (name.size() != 3)
    return false;
  return std::tolower(static_cast<unsigned char>(name[0])) == 'b'
      && std::tolower(static_cast<unsigned char>(name[1])) == 'i'
      && std::tolower(static_cast<unsigned char>(name[2])) == 'n';
}

std::string joinDir(const std::string& dir, const std::string& name)
{
  if (dir.empty())
    return std::string();
  std::string result = dir;
  /* 统一用平台分隔符；Windows 两种都接受，这里跟随 dir 的写法。 */
  if (result.back() != '/' && result.back() != '\\')
    result.push_back('/');
  result += name;
  return result;
}

} // namespace

std::string core::resolveAppRoot(const std::string& exeDir)
{
  if (exeDir.empty())
    return std::string();

  const std::string trimmed = trimTrailingSep(exeDir);
  if (lastSegmentIsBin(trimmed))
  {
    const std::string parent = parentDir(trimmed);
    if (!parent.empty())
      return trimTrailingSep(parent);
  }

  /*
   * 裸盘符（exe 解压到 E:\ 根）：trimTrailingSep 会削成 "E:"，
   * 必须补回分隔符，否则拼出来是「盘符相对路径」。与 AppPaths 同款。
   */
  if (trimmed.size() == 2 && trimmed[1] == ':')
    return trimmed + '\\';
  return trimmed;
}

std::string core::newCertDir(const std::string& exeDir)
{
  const std::string root = resolveAppRoot(exeDir);
  if (root.empty())
    return std::string();
  return joinDir(root, "User");
}

std::string core::oldCertDir(const std::string& exeDir)
{
  /*
   * 旧位置 = **exe 同级** + User。
   *
   * 不做 resolveAppRoot 换算——这不是「{app}\bin\User」的另一种写法，
   * 而是旧版 getvncconfigdir() 在安装目录可写时的**真实算法**：
   * GetModuleFileNameW 抹掉文件名，再拼 "User"。
   *
   * 两者只在安装布局（exe 在 bin 下）下巧合相同：
   *   · 安装布局 exeDir={app}\bin → 旧位 {app}\bin\User（= resolveAppRoot 后 +bin）
   *   · 绿色版   exeDir={app}     → 旧位 {app}\User（= 新位置，只查一次）
   * 写死 bin 会让绿色版的旧位置指向从来没人放过文件的 {app}\bin\User，
   * 回退等于没有。
   */
  const std::string dir = trimTrailingSep(exeDir);
  if (dir.empty())
    return std::string();
  return joinDir(dir, "User");
}

core::CertSource core::selectCertSource(const std::string& newDir,
                                         const std::string& oldDir,
                                         const std::string& fileName)
{
  /*
   * 新位置不可得（C10）：没有可选的位置，返回新位置让调用方拼出空串。
   * 不抛异常——配置参数初始化阶段不能因为路径问题让进程起不来。
   */
  if (newDir.empty() || fileName.empty())
    return CertSource::NewLocation;

  const std::string newPath = joinDir(newDir, fileName);

  /*
   * 旧位置不可得（调用方给不出目录）→ 只能选新位置，没有回退可言。
   */
  if (oldDir.empty())
    return CertSource::NewLocation;

  const std::string oldPath = joinDir(oldDir, fileName);
  if (newPath == oldPath)
    return CertSource::NewLocation;

  const FileState newState = probeFile(newPath);

  /* 新位置可用（存在且能读）→ 选新。这是最常见的情况，先判。 */
  if (newState == FileState::Readable)
    return CertSource::NewLocation;

  /*
   * 新位置存在但读不了 → 保持新位置（C8）。
   *
   * 注意这里**不能**回退：用户装了新证书但权限不对，回退到旧证书会
   * 让握手悄悄用一份过期的信任链，比直接失败危险得多。
   */
  if (newState == FileState::Unreadable)
    return CertSource::NewLocation;

  /* 到这里 newState == Missing：确认新位置没有这个文件，才看旧位置。 */
  if (probeFile(oldPath) == FileState::Readable)
    return CertSource::OldLocation;

  /*
   * 两处都没有（或旧位置也读不了）→ 新位置。
   *
   * 「不擅自引入第三个目录」：默认路径就是新位置，找不到文件时
   * 让调用方按这个路径去报错，而不是偷偷换到 %LOCALAPPDATA% 之类
   * 的地方——那是「目录不可写」的回退，与证书搜索是两回事。
   */
  return CertSource::NewLocation;
}

std::string core::selectCertPath(const std::string& newDir,
                                  const std::string& oldDir,
                                  const std::string& fileName)
{
  if (newDir.empty())
    return std::string();

  /* 每次调用各算各的，不共用静态缓冲：CA 和 CRL 要能选到不同位置。 */
  const std::string& dir = selectCertSource(newDir, oldDir, fileName)
                               == CertSource::OldLocation
                           ? oldDir
                           : newDir;
  return joinDir(dir, fileName);
}
