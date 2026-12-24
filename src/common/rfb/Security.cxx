/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright (C) 2010 TuPigVNC Team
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

#include <string.h>

#include <algorithm>
#include <stdexcept>

#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>

#include <rfb/Security.h>

using namespace rfb;

static core::LogWriter vlog("Security");

#ifdef HAVE_GNUTLS
core::StringParameter Security::GnuTLSPriority(
  "GnuTLSPriority",
  _("控制 TLS 会话握手算法的 GnuTLS 优先级字符串"),
  "");
#endif

Security::Security()
{
}

Security::Security(core::EnumListParameter &secTypes)
{
  for (core::EnumListEntry type : secTypes) {
    uint32_t typeNum = secTypeNum(type.getValueStr().c_str());
  // 这本来该被 EnumListParameter 过滤掉，但加个保险
    if (typeNum == secTypeInvalid)
      throw std::logic_error("Unknown security type");
    enabledSecTypes.push_back(typeNum);
  }
}

const std::list<uint8_t> Security::GetEnabledSecTypes(void)
{
  std::list<uint8_t> result;

  /* 针对 Vino 那个蠢行为的临时绕法。它不允许在 VeNCrypt 握手时
   * 用基础认证类型，导致客户端没法做机会式加密。至少让「明确
   * 要求加密」的时候能连上。 */
  for (uint32_t type : enabledSecTypes) {
    if (type >= 0x100) {
      result.push_back(secTypeVeNCrypt);
      break;
    }
  }

  /*
   * ⚠️ 显式窄化 = 原来的隐式转换（同值，2026-12-24 修 /W4 警告）。
   * 上面的 `type < 0x100` 保证值域 0..255，赋给 uint8_t 无损。
   */
  for (uint32_t type : enabledSecTypes)
    if (type < 0x100)
      result.push_back((uint8_t)type);

  return result;
}

const std::list<uint32_t> Security::GetEnabledExtSecTypes(void)
{
  std::list<uint32_t> result;

  for (uint32_t type : enabledSecTypes)
    if (type != secTypeVeNCrypt) /* Do not include VeNCrypt type to avoid loops */
      result.push_back(type);

  return result;
}

void Security::EnableSecType(uint32_t secType)
{
  if (std::find(enabledSecTypes.begin(), enabledSecTypes.end(),
                secType) != enabledSecTypes.end())
    return;

  enabledSecTypes.push_back(secType);
}

bool Security::IsSupported(uint32_t secType)
{
  if (std::find(enabledSecTypes.begin(), enabledSecTypes.end(),
                secType) != enabledSecTypes.end())
    return true;
  if (secType == secTypeVeNCrypt)
    return true;

  return false;
}

char *Security::ToString(void)
{
  static char out[128]; /* Should be enough */
  bool firstpass = true;
  const char *name;

  memset(out, 0, sizeof(out));

  for (uint32_t type : enabledSecTypes) {
    name = secTypeName(type);
    if (name[0] == '[') /* Unknown security type */
      continue;

    if (!firstpass)
      strncat(out, ",", sizeof(out) - 1);
    else
      firstpass = false;
    strncat(out, name, sizeof(out) - 1);
  }

  return out;
}

uint32_t rfb::secTypeNum(const char* name)
{
  if (strcasecmp(name, "None") == 0)       return secTypeNone;
  if (strcasecmp(name, "VncAuth") == 0)    return secTypeVncAuth;
  if (strcasecmp(name, "Tight") == 0)      return secTypeTight;
  if (strcasecmp(name, "RA2") == 0)        return secTypeRA2;
  if (strcasecmp(name, "RA2ne") == 0)      return secTypeRA2ne;
  if (strcasecmp(name, "RA2_256") == 0)    return secTypeRA256;
  if (strcasecmp(name, "RA2ne_256") == 0)  return secTypeRAne256;
  if (strcasecmp(name, "SSPI") == 0)       return secTypeSSPI;
  if (strcasecmp(name, "SSPIne") == 0)     return secTypeSSPIne;
  if (strcasecmp(name, "VeNCrypt") == 0)   return secTypeVeNCrypt;
  if (strcasecmp(name, "DH") == 0)         return secTypeDH;
  if (strcasecmp(name, "MSLogonII") == 0)  return secTypeMSLogonII;

  /* VeNCrypt 子类型 */
  if (strcasecmp(name, "Plain") == 0)      return secTypePlain;
  if (strcasecmp(name, "TLSNone") == 0)    return secTypeTLSNone;
  if (strcasecmp(name, "TLSVnc") == 0)     return secTypeTLSVnc;
  if (strcasecmp(name, "TLSPlain") == 0)   return secTypeTLSPlain;
  if (strcasecmp(name, "X509None") == 0)   return secTypeX509None;
  if (strcasecmp(name, "X509Vnc") == 0)    return secTypeX509Vnc;
  if (strcasecmp(name, "X509Plain") == 0)  return secTypeX509Plain;

  return secTypeInvalid;
}

const char* rfb::secTypeName(uint32_t num)
{
  switch (num) {
  case secTypeNone:       return "None";
  case secTypeVncAuth:    return "VncAuth";
  case secTypeTight:      return "Tight";
  case secTypeRA2:        return "RA2";
  case secTypeRA2ne:      return "RA2ne";
  case secTypeRA256:      return "RA2_256";
  case secTypeRAne256:    return "RA2ne_256";
  case secTypeSSPI:       return "SSPI";
  case secTypeSSPIne:     return "SSPIne";
  case secTypeVeNCrypt:   return "VeNCrypt";
  case secTypeDH:         return "DH";
  case secTypeMSLogonII:  return "MSLogonII";

  /* VeNCrypt 子类型 */
  case secTypePlain:      return "Plain";
  case secTypeTLSNone:    return "TLSNone";
  case secTypeTLSVnc:     return "TLSVnc";
  case secTypeTLSPlain:   return "TLSPlain";
  case secTypeX509None:   return "X509None";
  case secTypeX509Vnc:    return "X509Vnc";
  case secTypeX509Plain:  return "X509Plain";
  default:                return _("[未知]");
  }
}
