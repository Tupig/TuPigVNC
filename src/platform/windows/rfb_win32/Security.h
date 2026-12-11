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

// Security.h

// VNC 用到的一些 Windows NT 安全结构体/函数的包装类

#ifndef __RFB_WIN32_SECURITY_H__
#define __RFB_WIN32_SECURITY_H__

#include <stdint.h>
#include <vector>
#include <rfb_win32/LocalMem.h>
#include <aclapi.h>

namespace rfb {

  namespace win32 {

    struct Trustee : public TRUSTEE {
      Trustee(const char* name,
              TRUSTEE_FORM form=TRUSTEE_IS_NAME,
              TRUSTEE_TYPE type=TRUSTEE_IS_UNKNOWN);
    };

    struct ExplicitAccess : public EXPLICIT_ACCESS {
      ExplicitAccess(const char* name,
                     TRUSTEE_FORM type,
                     DWORD perms,
                     ACCESS_MODE mode,
                     DWORD inherit=0);
    };

  // 构建访问控制列表用的辅助类
    struct AccessEntries {
      AccessEntries();
      ~AccessEntries();
      void allocMinEntries(int count);
      void addEntry(const char* trusteeName,
                    DWORD permissions,
                    ACCESS_MODE mode);
      void addEntry(const PSID sid,
                    DWORD permissions,
                    ACCESS_MODE mode);

      EXPLICIT_ACCESS* entries;
      int entry_count;
    };

  // 处理 SID 用的辅助类
    struct Sid : std::vector<uint8_t> {
      Sid() {}
      operator PSID() const {return (PSID)data();}

      static PSID copySID(const PSID sid);

      void setSID(const PSID sid);

      void getUserNameAndDomain(char** name, char** domain);

      struct Administrators;
      struct SYSTEM;
      struct FromToken;

    private:
      Sid(const Sid&);
      Sid& operator=(const Sid&);
    };
      
    struct Sid::Administrators : public Sid {
      Administrators();
    };
    struct Sid::SYSTEM : public Sid {
      SYSTEM();
    };
    struct Sid::FromToken : public Sid {
      FromToken(HANDLE h);
    };

  // 处理和释放 ACL 用的辅助类
    struct AccessControlList : public LocalMem {
      AccessControlList(int size) : LocalMem(size) {}
      AccessControlList(PACL acl_=nullptr) : LocalMem(acl_) {}
      operator PACL() {return (PACL)ptr;}
    };

  // 按给的条目（以及给的话，现有 ACL）新建一个 ACL
    PACL CreateACL(const AccessEntries& ae, PACL existing_acl=nullptr);

  // 自相对安全描述符的内存管理辅助类
    struct SecurityDescriptorPtr : LocalMem {
      SecurityDescriptorPtr(int size) : LocalMem(size) {}
      SecurityDescriptorPtr(PSECURITY_DESCRIPTOR sd_=nullptr) : LocalMem(sd_) {}
      PSECURITY_DESCRIPTOR takeSD() {return (PSECURITY_DESCRIPTOR)takePtr();}
    };

    // 新建一个自相对安全描述符，所有者是 SYSTEM/Administrators，
    // DACL 用给的、SACL 为空。返回值可以赋给 SecurityDescriptorPtr
    // 来管理。
    PSECURITY_DESCRIPTOR CreateSdWithDacl(const PACL dacl);

  }

}

#endif
