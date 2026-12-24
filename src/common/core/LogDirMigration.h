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

// -=- LogDirMigration - 被控端日志目录的历史迁移
//
// 背景（2026-12-24）：
//   被控端的日志目录换过两次位置，同一台机器上会散成三处：
//     · {app}\logs          —— 客户端日志（一直是这里）
//     · {app}\bin\User\logs —— 被控端旧行为（exe 同级 + User）
//     · {app}\User\logs     —— 客户端把旧版 {app}\bin\User 整个搬回
//                              {app}\User 时顺带搬走的被控端历史日志
//   已批准：「日志都应该在 {app}\logs 目录下」，并且
//   「已安装目录上已经有 {app}\User\logs 和 {app}\bin\User\logs 的，
//     都应该迁移到 {app}\logs 后清理掉」。
//
// 为什么放在 core 层：
//   被控端（TuPigVNCServer.exe）和客户端都要做这件事——服务可能先于
//   客户端启动，所以不能只靠客户端。放在 core 层让两边**共用同一套
//   规则**，不会走样。
//
// 不变量（写进代码注释，可判定）：
//   M1 **只搬日志**：源目录下的**所有文件**都要搬到目标目录；
//      但**只处理**源目录本身（不递归搬子目录之外的东西）。
//   M2 **同名不覆盖**：目标已有同名文件时，源文件改名成
//      "<名>.bak"（编号递增直到不冲突），**绝不覆盖**目标。
//      ——目标里的可能是用户正在看的新日志，覆盖它等于丢现场。
//   M3 **搬完清源**：源目录里的文件搬走后，源目录本身若为空则删除。
//      删不掉（还有别的文件 / 没权限）就**保留**，不硬删。
//   M4 **单个失败不中断**：一个文件搬失败（占用、权限）只跳过它，
//      继续搬后面的；失败数要能被调用方看到。
//   M5 **幂等**：源目录不存在时什么都不做（不是错误）。
//      两边（客户端 / 被控端）都做这件事也不会互相破坏——
//      谁先跑谁搬，后跑的看到源已空就什么都不做。

#ifndef __CORE_LOGDIRMIGRATION_H__
#define __CORE_LOGDIRMIGRATION_H__

#include <string>
#include <vector>

namespace core {

  /*
   * 一次迁移的结果（供调用方记录与测试断言）。
   */
  struct LogDirMigrationResult {
    /* 源目录是否存在（不存在 = 没什么可搬的，不算错误）。 */
    bool sourceExists = false;
    /* 成功搬走的文件数。 */
    int moved = 0;
    /* 因同名而改名成 .bak 的文件数。 */
    int renamedToBak = 0;
    /* 搬失败的文件数（占用 / 权限等）。 */
    int failed = 0;
    /* 搬空后被删掉的源目录数（通常 0 或 1）。 */
    int removedDirs = 0;
    /* 保留下来（还非空 / 没权限删）的源目录数。 */
    int keptDirs = 0;

    /* 失败原因（每条一行），供日志记录。 */
    std::vector<std::string> warnings;
  };

  /*
   * 把 **一个** 源目录里的文件搬到目标目录。
   *
   * 目标目录不存在会被创建。源目录不存在返回「什么都没做」的结果
   * （不报错，见不变量 M5）。
   *
   * 只搬**普通文件**（不搬子目录、不搬链接/联接）——
   * 被控端的日志目录里只会有日志文件；遇到别的东西保守跳过。
   *
   * @param sourceDir 源目录（UTF-8 字节串）。
   * @param targetDir 目标目录（UTF-8 字节串）。
   */
  LogDirMigrationResult migrateLogFiles(const std::string& sourceDir,
                                        const std::string& targetDir);

  /*
   * 把**所有**已知的被控端旧日志目录都迁到目标目录。
   *
   * 旧位置（Windows 安装布局）：
   *   · {app}\User\logs      —— 客户端迁移带过来的历史日志
   *   · {app}\bin\User\logs  —— 被控端旧行为直接写的
   *
   * appRoot 是应用根目录（{app}，不带尾分隔符）。
   * 目标目录 = appRoot + "\logs"。
   *
   * 两条源路径都要处理；一条不存在就是「没什么可搬」。
   */
  LogDirMigrationResult migrateLegacyLogDirs(const std::string& appRoot,
                                              const std::string& targetDir);

  /*
   * 列出被控端的旧日志目录（纯路径计算，不碰文件系统）。
   *
   * 供调用方遍历与测试断言。
   */
  std::vector<std::string> legacyLogDirs(const std::string& appRoot);

} // namespace core

#endif /* __CORE_LOGDIRMIGRATION_H__ */
