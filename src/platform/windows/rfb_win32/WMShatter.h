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

// -=- WMShatter.h
//
// WMShatter 提供 IsSafeWM 例程：传进来的窗口消息能安全地交给
// DispatchMessage、或者在窗口过程里处理，它才返回 true。
//
// 当然，这么干纯粹是为了防「shatter 攻击」打到 VNC 服务端上——那种
// 攻击专挑 Win32 窗口消息系统设计上的幼稚之处下手。
//
// 这里的 API 设计得尽量面向未来：万一哪天他们想出了正经办法来判断
// 消息安不安全，直接在这儿重写实现就行……

#ifndef __RFB_WIN32_SHATTER_H__
#define __RFB_WIN32_SHATTER_H__

#include <windows.h>

namespace rfb {
  namespace win32 {

    bool IsSafeWM(HWND window, UINT msg, WPARAM wParam, LPARAM lParam);

    LRESULT SafeDefWindowProc(HWND wnd, UINT msg, WPARAM wParam, LPARAM lParam);

    LRESULT SafeDispatchMessage(const MSG* msg);

  };
};

#endif // __RFB_WIN32_SHATTER_H__
