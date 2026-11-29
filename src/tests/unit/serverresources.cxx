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
 */

/*
 * 被控端界面汉化验证。
 *
 * 为什么需要这个测试：RC 文件和 C++ 源码的编码是两套规则——
 *   · .rc 里的中文由 windres 按 #pragma code_page 转成 UTF-16 进二进制
 *   · .cxx 里的窄字符串由编译器按 -fexec-charset 转成 GBK（Win32 的 ANSI 页）
 *
 * 任何一边写错，编译都能过，跑起来是乱码。这类问题在 CI 里没人会去
 * 逐个数对话框上的字，所以把「二进制里必须有什么」当成断言。
 *
 * 测试直接读 TuPigVNCServer.exe 的字节，不加载不执行它
 * （它是服务端，执行会真的开监听端口）。
 *
 * 注意：本文件里的中文字符串**一律用 \u 转义**写，不写字面量。
 * 因为整个项目开了 -fexec-charset=GBK，字面量会变成 GBK 字节，
 * 而下面的比较函数按 UTF-8/UTF-16 工作，混在一起必然对不上
 * （这个坑是写测试时真踩到的）。
 */

#include <gtest/gtest.h>

#include <windows.h>

/* 共享的 IPC 窗口标题常量。用相对路径 include，测试目录不在 winvnc 的
   include 搜索路径里。 */
#include "../../platform/windows/winvnc/IpcWindowTitle.h"

#include <algorithm>
#include <fstream>
#include <string>
#include <vector>

#ifndef TUPIGVNC_SERVER_EXE
#error "TUPIGVNC_SERVER_EXE 必须由 CMake 注入，指向构建出的服务端可执行文件"
#endif
#ifndef TUPIGVNC_CORE_DLL
#error "TUPIGVNC_CORE_DLL 必须由 CMake 注入，指向构建出的 Core DLL"
#endif

namespace {

std::vector<unsigned char> readFile(const char* path)
{
  std::ifstream in(path, std::ios::binary);
  return std::vector<unsigned char>((std::istreambuf_iterator<char>(in)),
                                    std::istreambuf_iterator<char>());
}

/*
 * 字节序列统一用 unsigned char。
 *
 * 为什么不用 std::string：x86 上 char 是有符号的，
 * 0xA7 会变成 -89，和文件读出来的 unsigned char(167) 比较不相等，
 * 明明存在却查不到（这个坑真踩过，排查了很久）。
 */
using Bytes = std::vector<unsigned char>;

/*
 * Unicode 码点 → UTF-16LE 字节序列。
 * 资源（对话框/菜单）在 PE 里就是这个形式。
 */
Bytes utf16le(const std::u16string& s)
{
  Bytes out;
  for (char16_t c : s) {
    out.push_back((unsigned char)(c & 0xFF));
    out.push_back((unsigned char)((c >> 8) & 0xFF));
  }
  return out;
}

/*
 * Unicode 码点 → UTF-8 字节序列（3 字节以内的 BMP 字符）。
 */
Bytes utf8(const std::u16string& s)
{
  Bytes out;
  for (char16_t c : s) {
    if (c < 0x80) {
      out.push_back((unsigned char)c);
    } else if (c < 0x800) {
      out.push_back((unsigned char)(0xC0 | (c >> 6)));
      out.push_back((unsigned char)(0x80 | (c & 0x3F)));
    } else {
      out.push_back((unsigned char)(0xE0 | (c >> 12)));
      out.push_back((unsigned char)(0x80 | ((c >> 6) & 0x3F)));
      out.push_back((unsigned char)(0x80 | (c & 0x3F)));
    }
  }
  return out;
}

/*
 * Unicode 码点 → GBK 字节序列。
 *
 * 用系统 API 而不是硬编码码表：一开始我手抄了一张表，遇到表外的字
 * 就塞 '?'(0x3F)——结果 Core 测试里 0x3F 必然出现在任何二进制的
 * 别处，导致「GBK 存在」误报，测试完全失效。
 * 系统 API 还会自动兜住「码表不全」的情况：转不出来的字返回 0 字节，
 * 断言自然失败，不会静默通过。
 *
 * 936 = 简体中文 GBK 代码页，所有 Windows 都有。
 */
Bytes gbk(const std::u16string& s)
{
  Bytes out;
  for (char16_t c : s) {
    if (c < 0x80) {
      out.push_back((unsigned char)c);
      continue;
    }
    wchar_t w[2] = { (wchar_t)c, 0 };
    char buf[8] = {0};
    int n = WideCharToMultiByte(936, 0, w, 1, buf, sizeof(buf), nullptr, nullptr);
    if (n <= 0) {
      /* 转不出来：返回空，让断言失败时能看出是「码表问题」。 */
      return Bytes();
    }
    for (int i = 0; i < n; i++)
      out.push_back((unsigned char)buf[i]);
  }
  return out;
}

bool contains(const Bytes& haystack, const Bytes& needle)
{
  if (needle.empty() || needle.size() > haystack.size())
    return false;
  return std::search(haystack.begin(), haystack.end(),
                     needle.begin(), needle.end()) != haystack.end();
}

/* ASCII 字符串（品牌名、英文残留）直接按字节比较。 */
bool contains(const Bytes& haystack, const char* ascii)
{
  Bytes needle(ascii, ascii + std::char_traits<char>::length(ascii));
  return contains(haystack, needle);
}

/* 子串出现次数。用于「两处常量必须一致」这类断言：只查存在性抓不到
   「改一处漏一处」，数次数才能。 */
size_t countOccurrences(const Bytes& haystack, const char* ascii)
{
  Bytes needle(ascii, ascii + std::char_traits<char>::length(ascii));
  if (needle.empty())
    return 0;
  size_t count = 0;
  auto it = haystack.begin();
  while ((it = std::search(it, haystack.end(), needle.begin(), needle.end()))
         != haystack.end()) {
    ++count;
    it += needle.size();
  }
  return count;
}

}  // namespace

/*
 * RC 对话框/菜单里的中文必须是 UTF-16LE 进二进制。
 * 这条能抓住：code_page 写错、源文件存成 GBK、windres 不认中文。
 */
TEST(ServerResources, DialogStringsAreUtf16)
{
  auto exe = readFile(TUPIGVNC_SERVER_EXE);
  ASSERT_FALSE(exe.empty()) << "读不到服务端可执行文件: " << TUPIGVNC_SERVER_EXE;

  /* \u 转义，不受 -fexec-charset 影响 */
  const std::u16string strings[] = {
    u"TuPigVNC 控制面板",                      /* 控制面板 */
    u"TuPigVNC 托盘菜单",                      /* 托盘菜单 */
    u"仅查看",                                     /* 仅查看 */
    u"完全控制",                               /* 完全控制 */
    u"已连接的客户端",              /* 已连接的客户端 */
    u"允许这次连接吗",              /* 允许这次连接吗 */
    u"添加新客户端",                    /* 添加新客户端 */
  };

  for (const auto& s : strings) {
    Bytes needle = utf16le(s);
    EXPECT_TRUE(contains(exe, needle))
        << "资源里缺少（UTF-16LE），码点:";
    if (!contains(exe, needle))
      for (char16_t c : s) fprintf(stderr, " U+%04X", (unsigned)c);
    if (!contains(exe, needle)) fprintf(stderr, "\n");
  }
}

/*
 * 状态列文案必须是 GBK 进二进制——这些走 Win32 的 A 版 API
 * （ListView_SetItemText 等），UTF-8 会显示成乱码。
 */
TEST(ServerResources, StatusStringsAreGbk)
{
  auto exe = readFile(TUPIGVNC_SERVER_EXE);
  ASSERT_FALSE(exe.empty());

  const std::u16string strings[] = {
    u"IP 地址",                          /* IP 地址 */
    u"状态",                             /* 状态 */
    u"仅查看",                       /* 仅查看 */
    u"完全控制",                 /* 完全控制 */
    u"停止刷新",                 /* 停止刷新 */
    u"未知",                             /* 未知 */
    u"未在监听",                    /* 未在监听 */
    u"找不到正在运行的 VNC 服务端",   /* 命令行 -connect 找不到窗口 */
    u"服务已启动",                    /* -start 成功 */
    u"服务注册成功",                /* -register 成功 */
    u"正在向 VNC 服务端发送连接请求…",  /* -connect 进度 */
    u"确定要关闭 VNC 服务端吗？",      /* 托盘退出确认 */
  };

  for (const auto& s : strings) {
    Bytes needle = gbk(s);
    EXPECT_TRUE(contains(exe, needle)) << "GBK 字节未命中，长度 " << needle.size();
  }
}

/*
 * Core DLL 必须保持 UTF-8。
 *
 * 为什么单独测这个：Core 的中文错误信息通过 P/Invoke 的
 * LPUTF8Str 传给 C#，C# 按 UTF-8 解。如果哪天有人把
 * -fexec-charset=GBK 加到全局（图省事），Core 里的中文就
 * 变成 GBK，界面上会显示成乱码，但编译和大部分测试都发现不了。
 *
 * 这个坑我真踩过：一开始就是全局设 GBK，被 CI 的
 * StatusStringsAreGbk 挡住之后才发现会误伤 Core。
 */
TEST(ServerResources, CoreDllStaysUtf8)
{
  auto core = readFile(TUPIGVNC_CORE_DLL);
  ASSERT_FALSE(core.empty()) << "读不到 Core DLL: " << TUPIGVNC_CORE_DLL;

  const std::u16string strings[] = {
    u"无法绑定监听端口",
    u"select 等待连接失败",
    u"等待反向连接超时",
  };

  for (const auto& s : strings) {
    /* UTF-8 必须在 */
    EXPECT_TRUE(contains(core, utf8(s))) << "Core 里缺少 UTF-8 中文错误信息";

    /* GBK 不能出现 */
    Bytes gbkBytes = gbk(s);
    EXPECT_FALSE(gbkBytes.empty()) << "GBK 转换失败（测试自身问题）";
    EXPECT_FALSE(contains(core, gbkBytes))
        << "Core 里有 GBK 字节——说明 -fexec-charset=GBK 漏到了全局，"
           "C# 按 UTF-8 解会乱码";
  }
}

/*
 * 英文残留检查：这些是上游 TigerVNC 的原文，汉化后不该再出现。
 * 大小写敏感，避免误伤协议名（如 "VNC"、"RFB"）。
 */
TEST(ServerResources, NoEnglishLeftovers)
{
  auto exe = readFile(TUPIGVNC_SERVER_EXE);
  ASSERT_FALSE(exe.empty());

  const char* leftovers[] = {
    "Control panel",
    "Tray Menu",
    "View-only",
    "Kill clients",
    "Authorised clients list",
    "Accept connection?",
  };

  for (const char* s : leftovers) {
    EXPECT_FALSE(contains(exe, s)) << "还有英文残留：" << s;
  }
}

/*
 * 品牌一致性：服务端可执行文件名和 IPC 窗口标题必须带 TuPigVNC，
 * 不能残留上游的 winvnc4 / winvnc::IPC_Interface。
 * 这两个字符串是命令行控制（-connect / -disconnect）靠 FindWindow
 * 找窗口用的，改一处不改另一处会让命令行控制静默失效。
 */
TEST(ServerResources, BrandingIsConsistent)
{
  auto exe = readFile(TUPIGVNC_SERVER_EXE);
  ASSERT_FALSE(exe.empty());

  /* IPC 窗口标题是 IpcWindowTitle.h 里的单一定义（kIpcWindowTitle），
     winvnc.cxx 的 FindWindow 和 STrayIcon.cxx 的 SetWindowText 共享它。
     直接测常量本身的值——这是编译期契约，可移植，不依赖二进制里
     字符串被合并几次（MinGW 存 2 份、MSVC 合并成 1 份，数次数必然假失败）。

     为什么要单独测这个常量：两个 TU 曾各写一份字面量，改一处漏一处，
     FindWindow 就找不到窗口。现在共用一个 constexpr，从架构上不可能
     不一致；这条断言确保这个常量本身带对品牌、不是空串或残留旧名。 */
  EXPECT_STREQ(winvnc::kIpcWindowTitle, "TuPigVNC::IPC_Interface");
  EXPECT_EQ(countOccurrences(exe, "winvnc::IPC_Interface"), 0)
      << "二进制里还有旧 IPC 标题 winvnc::IPC_Interface";

  /* 嵌入式 manifest 里的程序名：任务管理器、事件查看器、
     兼容性疑难解答都会读它，显示成别人的品牌很难看。
     这个坑真踩过：manifest 文件名改了但 RC 里没跟着改，
     二进制里一直躺着 "TuPigVNC.winvnc4.exe"。 */
  EXPECT_TRUE(contains(exe, "TuPigVNC.Server"))
      << "manifest 里的程序名没改过来";
  EXPECT_FALSE(contains(exe, "winvnc4"))
      << "二进制里还有 winvnc4 残留（manifest 或别处）";
}
