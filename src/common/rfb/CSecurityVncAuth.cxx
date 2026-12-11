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
// CSecurityVncAuth
//
// XXX 不是线程安全的，因为 d3des 不是——这个要操心吗？
//

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <string.h>
#include <stdio.h>

#include <rfb/CConnection.h>
#include <rfb/CSecurityVncAuth.h>
#include <rfb/Security.h>
extern "C" {
#include <rfb/d3des.h>
}

#include <rdr/InStream.h>
#include <rdr/OutStream.h>

using namespace rfb;

static const int vncAuthChallengeSize = 16;

bool CSecurityVncAuth::processMsg()
{
  rdr::InStream* is = cc->getInStream();
  rdr::OutStream* os = cc->getOutStream();

  if (!is->hasData(vncAuthChallengeSize))
    return false;

  // 读取挑战值并取到用户密码
  uint8_t challenge[vncAuthChallengeSize];
  is->readBytes(challenge, vncAuthChallengeSize);
  std::string passwd;
  cc->getUserPasswd(nullptr, &passwd);

  // 算出正确的响应
  uint8_t key[8];
  for (size_t i=0; i<8; i++)
    key[i] = i<passwd.size() ? passwd[i] : 0;
  deskey(key, EN0);
  for (int j = 0; j < vncAuthChallengeSize; j += 8)
    des(challenge+j, challenge+j);

  // 把响应发给服务端
  os->writeBytes(challenge, vncAuthChallengeSize);
  os->flush();
  return true;
}
