/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011-2023 Pierre Ossman for Cendio AB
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
#include <ctype.h>
#include <stdarg.h>
#include <stdio.h>
#include <string.h>

#include <core/i18n.h>
#include <core/string.h>

namespace core {

  std::string format(const char *fmt, ...)
  {
    va_list ap;
    std::string result;

    va_start(ap, fmt);
    result = vformat(fmt, ap);
    va_end(ap);

    return result;
  }

  std::string vformat(const char *fmt, va_list ap_)
  {
    va_list ap;
    int len;
    char *buf;
    std::string out;

    va_copy(ap, ap_);
    len = vsnprintf(nullptr, 0, fmt, ap);
    va_end(ap);

    if (len < 0)
      return "";

    buf = new char[len+1];

    va_copy(ap, ap_);
    vsnprintf(buf, len+1, fmt, ap);
    va_end(ap);

    out = buf;

    delete [] buf;

    return out;
  }

  std::vector<std::string> split(const char* src,
                                 const char delimiter)
  {
    std::vector<std::string> out;
    const char *start, *stop;

    if (src[0] == '\0')
      return out;

    start = src;
    do {
      stop = strchr(start, delimiter);
      if (stop == nullptr) {
        out.push_back(start);
      } else {
        out.push_back(std::string(start, stop-start));
        start = stop + 1;
      }
    } while (stop != nullptr);

    return out;
  }

  static char intToHex(uint8_t i) {
    if (i<=9)
      return '0'+i;
    else if ((i>=10) && (i<=15))
      return 'a'+(i-10);
    assert(false);
    return '\0';
  }

  void binToHex(const uint8_t* in, size_t inlen,
                char* out, size_t outlen) {
    if (inlen > outlen/2)
      inlen = outlen/2;

    if (inlen > 0) {
      assert(in);
      assert(out);
    }

    for (size_t i=0; i<inlen; i++) {
      out[i*2] = intToHex((in[i] >> 4) & 15);
      out[i*2+1] = intToHex((in[i] & 15));
    }
  }

  std::string binToHex(const uint8_t* in, size_t inlen) {
    char* buffer = new char[inlen*2+1]();
    std::string out;
    binToHex(in, inlen, buffer, inlen*2);
    out = buffer;
    delete [] buffer;
    return out;
  }

  static bool readHexAndShift(char c, uint8_t* v) {
    /*
     * ⚠️ 显式窄化 = 原来的隐式转换（同值，2026-12-24 修 /W4 警告）。
     * tolower 返回 int，赋给 char 取低 8 位——对 ASCII 十六进制字符
     * （'0'..'9' 'a'..'f' 'A'..'F'）结果完全一致。
     */
    c=(char)tolower(c);
    if ((c >= '0') && (c <= '9'))
      *v = (*v << 4) + (c - '0');
    else if ((c >= 'a') && (c <= 'f'))
      *v = (*v << 4) + (c - 'a' + 10);
    else
      return false;
    return true;
  }

  bool hexToBin(const char* in, size_t inlen,
                uint8_t* out, size_t outlen) {
    assert(in || inlen == 0);
    assert(out || outlen == 0);

    if (inlen & 1)
      return false;

    if (inlen > outlen*2)
      inlen = outlen*2;

    for(size_t i=0; i<inlen; i+=2) {
      uint8_t byte = 0;
      if (!readHexAndShift(in[i], &byte) ||
          !readHexAndShift(in[i+1], &byte))
        return false;
      out[i/2] = byte;
    }

    return true;
  }

  std::vector<uint8_t> hexToBin(const char* in, size_t inlen) {
    std::vector<uint8_t> out(inlen/2);
    if (!hexToBin(in, inlen, out.data(), inlen/2))
      return std::vector<uint8_t>();
    return out;
  }

  std::string convertLF(const char* src, size_t bytes)
  {
    size_t sz;
    std::string out;

    const char* in;
    size_t in_len;

    // 算出输出长度
    sz = 0;
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      if (*in != '\r') {
        sz++;
        in++;
        in_len--;
        continue;
      }

      if ((in_len < 2) || (*(in+1) != '\n'))
        sz++;

      in++;
      in_len--;
    }

    // 预分配空间
    out.reserve(sz);

    // 开始转换
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      if (*in != '\r') {
        out += *in++;
        in_len--;
        continue;
      }

      if ((in_len < 2) || (*(in+1) != '\n'))
        out += '\n';

      in++;
      in_len--;
    }

    return out;
  }

  std::string convertCRLF(const char* src, size_t bytes)
  {
    std::string out;
    size_t sz;

    const char* in;
    size_t in_len;

    // 算出输出长度
    sz = 0;
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      sz++;

      if (*in == '\r') {
        if ((in_len < 2) || (*(in+1) != '\n'))
          sz++;
      } else if (*in == '\n') {
        if ((in == src) || (*(in-1) != '\r'))
          sz++;
      }

      in++;
      in_len--;
    }

    // 预分配空间
    out.reserve(sz);

    // 开始转换
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      if (*in == '\n') {
        if ((in == src) || (*(in-1) != '\r'))
          out += '\r';
      }

      out += *in;

      if (*in == '\r') {
        if ((in_len < 2) || (*(in+1) != '\n'))
          out += '\n';
      }

      in++;
      in_len--;
    }

    return out;
  }

  size_t ucs4ToUTF8(unsigned src, char dst[5]) {
    if (src < 0x80) {
      *dst++ = (char)(src);
      *dst++ = '\0';
      return 1;
    } else if (src < 0x800) {
      *dst++ = (char)(0xc0 | (src >> 6));
      *dst++ = (char)(0x80 | (src & 0x3f));
      *dst++ = '\0';
      return 2;
    } else if ((src >= 0xd800) && (src < 0xe000)) {
      return ucs4ToUTF8(0xfffd, dst);
    } else if (src < 0x10000) {
      *dst++ = (char)(0xe0 | (src >> 12));
      *dst++ = (char)(0x80 | ((src >> 6) & 0x3f));
      *dst++ = (char)(0x80 | (src & 0x3f));
      *dst++ = '\0';
      return 3;
    } else if (src < 0x110000) {
      *dst++ = (char)(0xf0 | (src >> 18));
      *dst++ = (char)(0x80 | ((src >> 12) & 0x3f));
      *dst++ = (char)(0x80 | ((src >> 6) & 0x3f));
      *dst++ = (char)(0x80 | (src & 0x3f));
      *dst++ = '\0';
      return 4;
    } else {
      return ucs4ToUTF8(0xfffd, dst);
    }
  }

  size_t utf8ToUCS4(const char* src, size_t max, unsigned* dst) {
    size_t count, consumed;

    *dst = 0xfffd;

    if (max == 0)
      return 0;

    consumed = 1;
    size_t seqLen;          /* 本序列应有的总字节数（1..4） */

    if ((*src & 0x80) == 0) {
      *dst = *src;
      count = 0;
      seqLen = 1;
    } else if ((*src & 0xe0) == 0xc0) {
      *dst = *src & 0x1f;
      count = 1;
      seqLen = 2;
    } else if ((*src & 0xf0) == 0xe0) {
      *dst = *src & 0x0f;
      count = 2;
      seqLen = 3;
    } else if ((*src & 0xf8) == 0xf0) {
      *dst = *src & 0x07;
      count = 3;
      seqLen = 4;
    } else {
      // 非法序列，把后续的延续字节全部吃掉
      src++;
      max--;
      while ((max-- > 0) && ((*src++ & 0xc0) == 0x80))
        consumed++;
      return consumed;
    }

    src++;
    max--;

    /* 不变量（#91，可判定）：**返回值（消耗字节数）必须落在 [1, 调用方给的
       max] 区间内**。调用方一律按 `bytes -= len` / `in_len -= len` 推进，
       len 一旦大于剩余字节数，size_t 立刻下溢成天文数字，下一轮就会以
       「还剩 1.8×10^19 字节」继续读 —— 越界读。

       2026-12-31 修：原实现先 `consumed++` 再判断 `max == 0`，
       被截断的序列返回的 consumed = max+1。
       实测输入 "A\xe4"（合法 ASCII + 截断的 3 字节序列首字节）：
         pos=0 bytes=2 len=1 ucs=0x0041
         pos=1 bytes=1 len=2 ucs=0xfffd   ← len 超过剩余 1 字节
         bytes 下溢 = 18446744073709551615
       单独解 "\xe4" 也返回 used=2（实际只有 1 字节）。

       修法：截断时只返回**实际已消耗**的字节数（码点仍置 0xfffd，
       非法判定不变）。「消耗量在界内」由属性测试 U3 覆盖：
       logs/tests/native/test_utf8.cxx。 */
    while (count--) {
      /* 截断或位型不对：只消耗已经读到的字节，不把「期望长度」算进去。
         consumed 此时已含首字节（>=1），且必然 <= max。 */
      if ((max == 0) || ((*src & 0xc0) != 0x80)) {
        *dst = 0xfffd;
        return consumed;
      }

      consumed++;

      *dst <<= 6;
      *dst |= *src & 0x3f;

      src++;
      max--;
    }

    /* 不变量（可判定）：utf8ToUCS4 对**任何**输入，只要字节序列不是
       RFC 3629 定义的「最短形式合法 UTF-8」，就必须把 *dst 置为 0xfffd
       （= 判非法）。共四条拒绝条件，缺任何一条都会让 isValidUTF8 误判：

       ① 截断 / 延续字节位型不对      —— 上面的 while 循环已覆盖
       ② 超长编码（overlong）        —— 下面第 1 条
       ③ 超出 Unicode 码点上限         —— 下面第 2 条
       ④ UTF-16 代理区 U+D800..U+DFFF —— 下面第 3 条

       2026-12-21 修：原实现只有 ④，漏了 ②③。
       实测 `isValidUTF8("\xC0\x80")` 返回 true —— 这是经典的
       「同一字符多种编码」绕过手法，只按一种形式做过滤的检查会被绕过。
       属性测试 logs/issue46-probe/encoding-boundary.cxx 的 I-4 覆盖，
       变异验证：把下面任一条删掉，对应用例立刻变红。 */

    // ② 超长编码：各长度下首字节允许的最小码点。
    //   2 字节最小 U+0080（首字节 C2；C0/C1 必然超长）
    //   3 字节最小 U+0800（首字节 E0 时第二字节至少 A0）
    //   4 字节最小 U+10000（首字节 F0 时第二字节至少 90）
    // 直接用解码出的码点与「该长度能表示的最小值」比较，比逐字节判断更简洁。
    static const unsigned kMinForLen[5] = { 0, 0x00, 0x80, 0x800, 0x10000 };
    if (*dst < kMinForLen[seqLen]) {
      *dst = 0xfffd;
      return consumed;
    }

    // ③ 超出 Unicode 码点上限（U+10FFFF）。
    // F5..F7 开头的 4 字节序列必然越界；F4 开头时若第二字节 > 8F 也越界。
    // 用码点判定等价且不易漏。
    if (*dst > 0x10FFFF) {
      *dst = 0xfffd;
      return consumed;
    }

    // ④ UTF-16 代理区码点（不是合法 Unicode 标量值）
    if ((*dst >= 0xd800) && (*dst < 0xe000))
      *dst = 0xfffd;

    return consumed;
  }

  size_t ucs4ToUTF16(unsigned src, wchar_t dst[3]) {
    /*
     * ⚠️ 显式窄化 = 原来的隐式转换（同值，2026-12-24 修 /W4 警告）。
     * 这里的分支条件保证 src < 0x10000（BMP 范围），
     * 写进 wchar_t（Windows 上 16 位）不丢信息。
     */
    if ((src < 0xd800) || ((src >= 0xe000) && (src < 0x10000))) {
      *dst++ = (wchar_t)src;
      *dst++ = L'\0';
      return 1;
    } else if ((src >= 0x10000) && (src < 0x110000)) {
      src -= 0x10000;
      *dst++ = (wchar_t)(0xd800 | ((src >> 10) & 0x03ff));
      *dst++ = (wchar_t)(0xdc00 | (src & 0x03ff));
      *dst++ = L'\0';
      return 2;
    } else {
      return ucs4ToUTF16(0xfffd, dst);
    }
  }

  size_t utf16ToUCS4(const wchar_t* src, size_t max, unsigned* dst) {
    *dst = 0xfffd;

    if (max == 0)
      return 0;

    if ((*src < 0xd800) || (*src >= 0xe000)) {
      *dst = *src;
      return 1;
    }

    if (*src & 0x0400) {
      size_t consumed;

      // 非法序列，把后续的延续字节全部吃掉
      consumed = 0;
      while ((max > 0) && (*src & 0x0400)) {
        src++;
        max--;
        consumed++;
      }

      return consumed;
    }

    *dst = *src++;
    max--;

    // 非法或被截断的序列？
    if ((max == 0) || ((*src & 0xfc00) != 0xdc00)) {
      *dst = 0xfffd;
      return 1;
    }

    *dst = 0x10000 + ((*dst & 0x03ff) << 10);
    *dst |= *src & 0x3ff;

    return 2;
  }

  std::string latin1ToUTF8(const char* src, size_t bytes) {
    std::string out;
    size_t sz;

    const char* in;
    size_t in_len;

    // 算出输出长度
    sz = 0;
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      char buf[5];
      sz += ucs4ToUTF8(*(const unsigned char*)in, buf);
      in++;
      in_len--;
    }

    // 预分配空间
    out.reserve(sz);

    // 开始转换
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      char buf[5];
      ucs4ToUTF8(*(const unsigned char*)in, buf);
      out += buf;
      in++;
      in_len--;
    }

    return out;
  }

  std::string utf8ToLatin1(const char* src, size_t bytes) {
    std::string out;
    size_t sz;

    const char* in;
    size_t in_len;

    // 算出输出长度
    sz = 0;
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      size_t len;
      unsigned ucs;

      len = utf8ToUCS4(in, in_len, &ucs);
      in += len;
      in_len -= len;
      sz++;
    }

    // 预分配空间
    out.reserve(sz);

    // 开始转换
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      size_t len;
      unsigned ucs;

      len = utf8ToUCS4(in, in_len, &ucs);
      in += len;
      in_len -= len;

      if (ucs > 0xff)
        out += '?';
      else
        out += (unsigned char)ucs;
    }

    return out;
  }

  std::string utf16ToUTF8(const wchar_t* src, size_t units)
  {
    std::string out;
    size_t sz;

    const wchar_t* in;
    size_t in_len;

    // 算出输出长度
    sz = 0;
    in = src;
    in_len = units;
    while ((in_len > 0) && (*in != '\0')) {
      size_t len;
      unsigned ucs;
      char buf[5];

      len = utf16ToUCS4(in, in_len, &ucs);
      in += len;
      in_len -= len;

      sz += ucs4ToUTF8(ucs, buf);
    }

    // 预分配空间
    out.reserve(sz);

    // 开始转换
    in = src;
    in_len = units;
    while ((in_len > 0) && (*in != '\0')) {
      size_t len;
      unsigned ucs;
      char buf[5];

      len = utf16ToUCS4(in, in_len, &ucs);
      in += len;
      in_len -= len;

      ucs4ToUTF8(ucs, buf);
      out += buf;
    }

    return out;
  }

  std::wstring utf8ToUTF16(const char* src, size_t bytes)
  {
    std::wstring out;
    size_t sz;

    const char* in;
    size_t in_len;

    // 算出输出长度
    sz = 0;
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      size_t len;
      unsigned ucs;
      wchar_t buf[3];

      len = utf8ToUCS4(in, in_len, &ucs);
      in += len;
      in_len -= len;

      sz += ucs4ToUTF16(ucs, buf);
    }

    // 预分配空间
    out.reserve(sz);

    // 开始转换
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      size_t len;
      unsigned ucs;
      wchar_t buf[3];

      len = utf8ToUCS4(in, in_len, &ucs);
      in += len;
      in_len -= len;

      ucs4ToUTF16(ucs, buf);
      out += buf;
    }

    return out;
  }

  std::string utf8ToAscii(const char* src, size_t bytes)
  {
    std::string out;
    size_t sz;

    const char* in;
    size_t in_len;

    // 算出输出长度
    sz = 0;
    in = src;
    in_len = bytes;
    while ((in_len > 0) && (*in != '\0')) {
      size_t len;
      unsigned ucs;

      len = utf8ToUCS4(in, in_len, &ucs);
      in += len;
      in_len -= len;
      sz++;
    }

    // 预分配空间
    out.reserve(sz);

    // 开始转换
    in = src;
    in_len = bytes;
    while (in_len > 0 && *in != '\0') {
      size_t len;
      unsigned ucs;

      len = utf8ToUCS4(in, in_len, &ucs);
      in += len;
      in_len -= len;

      if (ucs <= 0x7f) {
        out += (unsigned char)ucs;
      } else {
        out += "?";
      }
    }

    return out;
  };

  bool isValidUTF8(const char* str, size_t bytes)
  {
    while ((bytes > 0) && (*str != '\0')) {
      size_t len;
      unsigned ucs;

      len = utf8ToUCS4(str, bytes, &ucs);
      str += len;
      bytes -= len;

      if (ucs == 0xfffd)
        return false;
    }

    return true;
  }

  bool isValidUTF16(const wchar_t* wstr, size_t units)
  {
    while ((units > 0) && (*wstr != '\0')) {
      size_t len;
      unsigned ucs;

      len = utf16ToUCS4(wstr, units, &ucs);
      wstr += len;
      units -= len;

      if (ucs == 0xfffd)
        return false;
    }

    return true;
  }

  bool isValidAscii(const char *str, size_t bytes)
  {
    while ((bytes > 0) && (*str != '\0')) {
      if (!isascii(*str))
        return false;
      str++;
    }

    return true;
  }

  static std::string doPrefix(long long value, const char *unit,
                              unsigned divisor, const char **prefixes,
                              size_t prefixCount, int precision) {
    char buffer[256];
    double newValue;
    size_t prefix;

    newValue = static_cast<double>(value);
    prefix = 0;
    while (newValue >= divisor) {
      if (prefix >= prefixCount)
        break;
      newValue /= divisor;
      prefix++;
    }

    snprintf(buffer, sizeof(buffer), "%.*g %s%s", precision, newValue,
             (prefix == 0) ? "" : prefixes[prefix-1], unit);
    buffer[sizeof(buffer)-1] = '\0';

    return buffer;
  }

  static const char *siPrefixes[] =
    { "k", "M", "G", "T", "P", "E", "Z", "Y" };
  static const char *iecPrefixes[] =
    { "Ki", "Mi", "Gi", "Ti", "Pi", "Ei", "Zi", "Yi" };

  std::string siPrefix(long long value, const char *unit,
                       int precision) {
    return doPrefix(value, unit, 1000, siPrefixes,
                    sizeof(siPrefixes)/sizeof(*siPrefixes),
                    precision);
  }

  std::string iecPrefix(long long value, const char *unit,
                        int precision) {
    return doPrefix(value, unit, 1024, iecPrefixes,
                    sizeof(iecPrefixes)/sizeof(*iecPrefixes),
                    precision);
  }
};
