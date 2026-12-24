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

// -=- Currentuser.cxx

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <stdlib.h>

#include <core/LogWriter.h>
#include <core/i18n.h>

#include <rfb_win32/CurrentUser.h>
#include <rfb_win32/Service.h>

#include <lmcons.h>
#include <wtsapi32.h>

using namespace rfb;
using namespace win32;

static core::LogWriter vlog("CurrentUser");


const char* shellIconClass = "Shell_TrayWnd";

BOOL CALLBACK enumWindows(HWND hwnd, LPARAM lParam) {
  char className[16];
  if (GetClassName(hwnd, className, sizeof(className)) &&
      (strcmp(className, shellIconClass) == 0)) {
    vlog.debug("Located tray icon window (%s)", className);
    DWORD processId = 0;
    GetWindowThreadProcessId(hwnd, &processId);
    if (!processId)
      return TRUE;
    Handle process = OpenProcess(MAXIMUM_ALLOWED, FALSE, processId);
    if (!process.h)
      return TRUE;
    if (!OpenProcessToken(process, MAXIMUM_ALLOWED, (HANDLE*)lParam))
      return TRUE;
    vlog.debug("Obtained user token");
    return FALSE;
  }
  return TRUE;
}

BOOL CALLBACK enumDesktops(LPTSTR lpszDesktop, LPARAM lParam) {
  HDESK desktop = OpenDesktop(lpszDesktop, 0, FALSE, DESKTOP_ENUMERATE);
  vlog.debug("Opening \"%s\"", lpszDesktop);
  if (!desktop) {
    vlog.info(_("桌面“%s”无法访问"), lpszDesktop);
    return TRUE;
  }
  BOOL result = EnumDesktopWindows(desktop, enumWindows, lParam);
  if (!CloseDesktop(desktop))
    vlog.info(_("无法关闭桌面：%ld"), GetLastError());
  return result;
}


CurrentUserToken::CurrentUserToken() {
  if (isServiceProcess()) {
  // 试着用终端服务 API 拿到用户令牌
    /* WTSQueryUserToken 的会话 ID：-1 表示「当前会话」，是 API 规定值，
       不能改。显式转换只为消 /W4 的 C4245，值完全相同。 */
    WTSQueryUserToken((ULONG)-1, &h);
  } else {
  // 试着打开用户模式进程的安全令牌
    if (!OpenProcessToken(GetCurrentProcess(), GENERIC_ALL, &h)) {
      DWORD err = GetLastError();
      if (err != ERROR_CALL_NOT_IMPLEMENTED)
        throw core::win32_error(_("获取当前用户令牌失败"), err);
      h = INVALID_HANDLE_VALUE;
    }
  }
}


ImpersonateCurrentUser::ImpersonateCurrentUser() {
  RegCloseKey(HKEY_CURRENT_USER);
  if (!isServiceProcess())
    return;
  if (!token.canImpersonate())
    throw std::runtime_error(_("无法模拟不安全或空令牌"));
  if (!ImpersonateLoggedOnUser(token)) {
    DWORD err = GetLastError();
    if (err != ERROR_CALL_NOT_IMPLEMENTED)
      throw core::win32_error(_("模拟用户失败"), GetLastError());
  }
}

ImpersonateCurrentUser::~ImpersonateCurrentUser() {
  if (!RevertToSelf()) {
    DWORD err = GetLastError();
    if (err != ERROR_CALL_NOT_IMPLEMENTED)
      exit(err);
  }
  RegCloseKey(HKEY_CURRENT_USER);
}


UserName::UserName() {
  char buf[UNLEN+1];
  DWORD len = UNLEN+1;
  if (!GetUserName(buf, &len))
    throw core::win32_error(_("获取当前用户名失败"), GetLastError());
  assign(buf);
}


UserSID::UserSID() {
  CurrentUserToken token;
  if (!token.canImpersonate())
    return;
  setSID(Sid::FromToken(token.h));
}
