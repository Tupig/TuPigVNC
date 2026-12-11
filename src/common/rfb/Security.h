/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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
//
// secTypes.h - 各种安全类型用到的常量。
//

#ifndef __RFB_SECTYPES_H__
#define __RFB_SECTYPES_H__

#include <stdint.h>

#include <list>

namespace core {
  class EnumListParameter;
  class StringParameter;
}

namespace rfb {

  const uint8_t secTypeInvalid    = 0;
  const uint8_t secTypeNone       = 1;
  const uint8_t secTypeVncAuth    = 2;

  const uint8_t secTypeRA2        = 5;
  const uint8_t secTypeRA2ne      = 6;

  const uint8_t secTypeSSPI       = 7;
  const uint8_t secTypeSSPIne     = 8;

  const uint8_t secTypeTight      = 16;
  const uint8_t secTypeUltra      = 17;
  const uint8_t secTypeTLS        = 18;
  const uint8_t secTypeVeNCrypt   = 19;

  const uint8_t secTypeDH         = 30;

  const uint8_t secTypeMSLogonII  = 113;

  const uint8_t secTypeRA256      = 129;
  const uint8_t secTypeRAne256    = 130;

// VeNCrypt 子类型
  const int secTypePlain          = 256;
  const int secTypeTLSNone        = 257;
  const int secTypeTLSVnc         = 258;
  const int secTypeTLSPlain       = 259;
  const int secTypeX509None       = 260;
  const int secTypeX509Vnc        = 261;
  const int secTypeX509Plain      = 262;

// RSA-AES 子类型
  const int secTypeRA2UserPass    = 1;
  const int secTypeRA2Pass        = 2;

// 结果类型

  const uint32_t secResultOK = 0;
  const uint32_t secResultFailed = 1;
  const uint32_t secResultTooMany = 2; // deprecated

  class Security {
  public:
    /*
// 创建 Security 实例。
     */
    Security();
    Security(core::EnumListParameter& secTypes);

    /*
// 关于安全类型的说明。
//
// 虽然 RFB 协议规定安全类型是 U8 值，但我们把 VeNCrypt 子类型
// （U32）映射进标准安全类型里，好让用户配置简单点。这样用户只用一个
// 选项，就能同时配 VeNCrypt 子类型和安全类型。
     */

// 启用/禁用某个安全类型
    void EnableSecType(uint32_t secType);
    void DisableSecType(uint32_t secType) { enabledSecTypes.remove(secType); }

    void SetSecTypes(std::list<uint32_t> &secTypes) { enabledSecTypes = secTypes; }

// 检查某个类型是否受支持
    bool IsSupported(uint32_t secType);

// 取启用的安全类型列表（不含 VeNCrypt 子类型）
    const std::list<uint8_t> GetEnabledSecTypes(void);
// 取启用的 VeNCrypt 子类型列表
    const std::list<uint32_t> GetEnabledExtSecTypes(void);

// 输出的 char* 存在静态数组里
    char *ToString(void);

#ifdef HAVE_GNUTLS
    static core::StringParameter GnuTLSPriority;
#endif

  private:
    std::list<uint32_t> enabledSecTypes;
  };

  const char* secTypeName(uint32_t num);
  uint32_t secTypeNum(const char* name);

}

#endif
