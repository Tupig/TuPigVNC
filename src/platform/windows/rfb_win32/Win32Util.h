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

// -=- Win32Util.h

// 杂七杂八但挺有用的 Win32 API 工具函数和类。
// 特别是一组包 GDI 对象的类，还有一些处理调色板的。

#ifndef __RFB_WIN32_GDIUTIL_H__
#define __RFB_WIN32_GDIUTIL_H__

namespace rfb {

  namespace win32 {

    struct FileVersionInfo {
      FileVersionInfo(const char* filename=nullptr);
      ~FileVersionInfo();
      const char* getVerString(const char* name, DWORD langId = 0x080904b0);
    private:
      char *buf;
    };

  // 把窗口居中到某个矩形或父窗口上。
  // 还可以顺便把窗口缩放到能放进矩形/父窗口里。
  // 父窗口是 NULL 的话，改用窗口当前所在显示器的工作区。
    void centerWindow(HWND handle, const RECT& r);
    void centerWindow(HWND handle, HWND parent);

  // resizeWindow 绕窗口中心缩放
    void resizeWindow(HWND handle, int width, int height);

  };

};

#endif
