/* Copyright (C) 2005 Martin Koegler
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

#include <rfb/CConnection.h>
#include <rfb/CSecurityPlain.h>

#include <rdr/OutStream.h>

using namespace rfb;

bool CSecurityPlain::processMsg()
{
   rdr::OutStream* os = cc->getOutStream();

  std::string username;
  std::string password;

  cc->getUserPasswd(&username, &password);

  // 返回给服务端的响应
  //
  // 长度字段在协议里是 uint32。用户名/密码超过 4 GiB 不现实，但窄化
  // 会静默截断成错误长度，让服务端按错误边界解析——这里明确拒绝。
  if (username.size() > 0xFFFFFFFFu || password.size() > 0xFFFFFFFFu)
    throw std::runtime_error("用户名或密码过长，无法发送");
  os->writeU32(static_cast<uint32_t>(username.size()));
  os->writeU32(static_cast<uint32_t>(password.size()));
  os->writeBytes((const uint8_t*)username.data(), username.size());
  os->writeBytes((const uint8_t*)password.data(), password.size());
  os->flush();
  return true;
}
