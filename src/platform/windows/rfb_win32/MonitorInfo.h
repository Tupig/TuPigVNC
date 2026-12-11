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

// 辅助类：用来取某块显示器的信息。


#ifndef __RFB_WIN32_MONITORINFO_H__
#define __RFB_WIN32_MONITORINFO_H__

#include <windows.h>

namespace rfb {
  namespace win32 {

  // 存「离窗口最近的那块显示器」信息的结构体。
    struct MonitorInfo : MONITORINFOEXA {
  // 构造函数：取「跟给的窗口或矩形重叠最多」那块显示器的信息。
      MonitorInfo(HWND hwnd);
      MonitorInfo(const RECT& r);

  // 构造函数：取指定名字那块显示器的信息。显示器名字应该用
  // MonitorInfo 的 szDevice 字段里拿到的，通常是 "\\.\DISPLAY<n>"
  // 这种形式
      MonitorInfo(const char* devName);

  // 把指定窗口移到某块显示器上。
      void moveTo(HWND handle);

  // 把指定矩形或窗口裁剪到显示器的工作区内。
  // 会挪动矩形/窗口，让它尽可能多地落在显示器工作区里，
  // 然后再跟工作区求交。
      void clipTo(HWND handle);
      void clipTo(RECT* r);
    };

  };
};

#endif
