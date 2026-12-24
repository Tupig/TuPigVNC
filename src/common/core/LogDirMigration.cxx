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

// -=- LogDirMigration.cxx - 被控端日志目录的历史迁移

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <core/LogDirMigration.h>

#ifdef _WIN32
#include <filesystem>
#include <system_error>
#endif

#include <core/Platform.h>

#include <string>
#include <vector>

#ifdef _WIN32
namespace fs = std::filesystem;
#endif

using namespace core;

namespace {

/* 去掉尾分隔符，避免拼出 "C:\dir\\logs" 这种双分隔符。 */
std::string trimTrailingSep(const std::string& p)
{
  std::string r = p;
  while (!r.empty() && (r.back() == '\\' || r.back() == '/'))
    r.pop_back();
  return r;
}

#ifdef _WIN32

/*
 * 路径是 UTF-8 字节串，Windows 上必须转宽字符再交给文件系统——
 * 窄字符重载按系统 ANSI 代码页解释，中文路径会被解歪
 * （同 Logger_file.cxx / certpaths.cxx 的处理）。
 */
fs::path toPath(const std::string& utf8)
{
  return fs::path(core::widen(utf8));
}

#endif /* _WIN32 */

} // namespace

/*
 * 列出被控端的旧日志目录（纯路径计算）。
 *
 * 旧位置（Windows 安装布局）：
 *   · {app}\User\logs      —— 客户端把旧版 {app}\bin\User 整个搬回
 *                            {app}\User 时顺带搬走的被控端历史日志
 *   · {app}\bin\User\logs  —— 被控端旧行为（exe 同级 + User）直接写的
 *
 * 绿色版（exe 直接在 {app}）下没有 bin 层，只有第一条——
 * 但两条都列出来无害：不存在就是「没什么可搬」。
 */
std::vector<std::string> core::legacyLogDirs(const std::string& appRoot)
{
  std::vector<std::string> dirs;
  const std::string root = trimTrailingSep(appRoot);
  if (root.empty())
    return dirs;

  dirs.push_back(root + "\\User\\logs");
  dirs.push_back(root + "\\bin\\User\\logs");
  return dirs;
}

#ifdef _WIN32

/*
 * 把一个源目录里的文件搬到目标目录。
 *
 * 不变量（与 LogDirMigration.h 同口径）：
 *   M1 只搬日志：源目录下的所有**普通文件**都搬；子目录与链接跳过。
 *   M2 同名不覆盖：目标已有同名 → 源改名成 "<名>.bak"（编号递增）。
 *   M3 搬完清源：源目录空了才删；删不掉就保留。
 *   M4 单个失败不中断：跳过该文件，继续后面的。
 *   M5 幂等：源目录不存在 = 没什么可搬，不算错误。
 */
LogDirMigrationResult core::migrateLogFiles(const std::string& sourceDir,
                                             const std::string& targetDir)
{
  LogDirMigrationResult result;

  if (sourceDir.empty() || targetDir.empty())
    return result;

  std::error_code ec;
  const fs::path src = toPath(sourceDir);
  const fs::path dst = toPath(targetDir);

  if (!fs::is_directory(src, ec) || ec)
    return result;   // 源不存在 → M5：没什么可搬

  result.sourceExists = true;

  /* 目标目录不存在就建（我们自己选的目录，有义务建出来）。 */
  fs::create_directories(dst, ec);
  if (ec) {
    result.warnings.push_back("无法创建目标目录：" + targetDir +
                              "：" + ec.message());
    return result;
  }

  /* 先把条目快照出来，再逐个搬——避免搬的过程中目录被改动。 */
  std::vector<fs::path> entries;
  {
    fs::directory_iterator it(src, ec);
    if (ec) {
      result.warnings.push_back("无法枚举源目录：" + sourceDir +
                                "：" + ec.message());
      return result;
    }
    for (const auto& e : it)
      entries.push_back(e.path());
  }

  for (const fs::path& entry : entries) {
    std::error_code attrEc;
    const fs::file_status st = fs::symlink_status(entry, attrEc);
    if (attrEc) {
      result.failed++;
      result.warnings.push_back("无法取属性，跳过：" + entry.string());
      continue;
    }

    /* 只搬普通文件：子目录跳过（不递归），链接/联接跳过
       （跟着它搬会搬到链接目标里去，那是意外）。 */
    if (fs::is_symlink(st)) {
      result.failed++;
      result.warnings.push_back("是链接/联接，跳过：" + entry.string());
      continue;
    }
    if (!fs::is_regular_file(st)) {
      continue;   // 子目录等：不是「搬失败」，只是不处理
    }

    const fs::path target = dst / entry.filename();

    /* M2：目标已有同名 → 源改名成 .bak，绝不覆盖目标。 */
    {
      std::error_code existsEc;
      if (fs::exists(target, existsEc) && !existsEc) {
        bool renamed = false;
        for (int n = 0; n < 1000; n++) {
          const std::string suffix = (n == 0)
              ? std::string(".bak")
              : ("." + std::to_string(n) + ".bak");
          const fs::path candidate =
              dst / (entry.filename().string() + suffix);
          std::error_code candEc;
          if (fs::exists(candidate, candEc) && !candEc)
            continue;   // 这个 .bak 号也被占了，试下一个

          std::error_code moveEc;
          fs::rename(entry, candidate, moveEc);
          if (moveEc) {
            result.failed++;
            result.warnings.push_back("改名 .bak 失败：" +
                                      entry.string() + "：" + moveEc.message());
          } else {
            result.renamedToBak++;
          }
          renamed = true;
          break;
        }
        if (!renamed) {
          result.failed++;
          result.warnings.push_back(".bak 编号用尽，保留源文件：" +
                                    entry.string());
        }
        continue;   // 已经改名或失败了，都不再走普通搬移
      }
    }

    /* 普通搬移：同卷 rename，跨卷退化成复制+删源。 */
    {
      std::error_code moveEc;
      fs::rename(entry, target, moveEc);
      if (moveEc) {
        result.failed++;
        result.warnings.push_back("迁移失败：" + entry.string() +
                                  "：" + moveEc.message());
        continue;   // M4：跳过它，继续搬后面的
      }
      result.moved++;
    }
  }

  /* M3：源目录空了才删；删不掉就保留（不硬删）。 */
  {
    std::error_code emptyEc;
    if (fs::is_empty(src, emptyEc) && !emptyEc) {
      std::error_code rmEc;
      fs::remove(src, rmEc);   // 只删空目录（recursive=false 语义）
      if (rmEc)
        result.keptDirs++;
      else
        result.removedDirs++;
    } else {
      result.keptDirs++;
    }
  }

  return result;
}

#else /* !_WIN32 */

/*
 * 非 Windows：被控端日志目录的规则不同（XDG_STATE_HOME），
 * 不存在「{app}\bin\User\logs」这套历史位置 → 什么都不做。
 */
LogDirMigrationResult core::migrateLogFiles(const std::string& sourceDir,
                                             const std::string& targetDir)
{
  (void)sourceDir;
  (void)targetDir;
  return LogDirMigrationResult();
}

#endif /* _WIN32 */

LogDirMigrationResult core::migrateLegacyLogDirs(const std::string& appRoot,
                                                   const std::string& targetDir)
{
  LogDirMigrationResult total;

  for (const std::string& src : legacyLogDirs(appRoot)) {
    const LogDirMigrationResult one = migrateLogFiles(src, targetDir);
    total.sourceExists = total.sourceExists || one.sourceExists;
    total.moved += one.moved;
    total.renamedToBak += one.renamedToBak;
    total.failed += one.failed;
    total.removedDirs += one.removedDirs;
    total.keptDirs += one.keptDirs;
    for (const std::string& w : one.warnings)
      total.warnings.push_back(w);
  }

  return total;
}
