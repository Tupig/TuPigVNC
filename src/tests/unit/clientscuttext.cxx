/* Copyright 2025 TuPigVNC contributors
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

/*
 * CMsgWriter::writeClientCutText 的编码检测回归。
 *
 * 发送侧现在先判 isValidUTF8：合法 UTF-8 原样发字节（中文往返不丢），
 * 否则才 utf8ToLatin1。这个测试钉死这两条分支的语义——不构造 CMsgWriter
 * 的完整依赖，直接测它用的编码函数组合。
 */

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <gtest/gtest.h>

#include <string>

#include <core/string.h>

// 复刻 writeClientCutText 里的分支：合法 UTF-8 原样，否则转 Latin-1。
static std::string EncodeClientCutText(const char* str)
{
  if (core::isValidUTF8(str))
    return std::string(str);
  return core::utf8ToLatin1(str);
}

TEST(ClientCutText, asciiUnchanged)
{
  // 纯 ASCII 两条分支等价，必须原样输出。
  EXPECT_EQ(EncodeClientCutText("hello"), "hello");
  EXPECT_EQ(EncodeClientCutText(""), "");
  EXPECT_EQ(EncodeClientCutText("a b c 123"), "a b c 123");
}

TEST(ClientCutText, chineseUtf8Preserved)
{
  // 中文是合法 UTF-8 → 原样发字节，不能被压成 '?'。
  // 「中文」的 UTF-8 字节是 E4 B8 AD E6 96 87。
  const std::string chinese = "\xE4\xB8\xAD\xE6\x96\x87";
  EXPECT_EQ(EncodeClientCutText(chinese.c_str()), chinese);

  // 混排：ASCII + 中文 + 换行，逐字节不变。
  const std::string mixed = "abc\xE4\xB8\xAD\xE6\x96\x87\ndef";
  EXPECT_EQ(EncodeClientCutText(mixed.c_str()), mixed);
}

TEST(ClientCutText, invalidUtf8FallsBackToLatin1)
{
  // 0xC3 0x28 不是合法 UTF-8（0xC3 期待续字节，0x28 是 '('）。
  // isValidUTF8 返回 false，走 utf8ToLatin1 分支。
  // 上游 utf8ToUCS4 把非法两字节序列整个吃掉、输出单个 '?'——这是
  // 既有行为，测试只钉「回退到 Latin-1 路径」这件事，不钉具体替换字符
  // 数量（那属于上游实现细节，改了不该让本回归失败）。
  const char invalid[] = { (char)0xC3, '(', '\0' };
  EXPECT_EQ(EncodeClientCutText(invalid).find('\0'), std::string::npos);
  EXPECT_EQ(EncodeClientCutText(invalid), "?");
}

TEST(ClientCutText, multiLinePreserved)
{
  // 多行（LF）必须原样保留，不能吞掉换行。
  EXPECT_EQ(EncodeClientCutText("line1\nline2\n"), "line1\nline2\n");
}
