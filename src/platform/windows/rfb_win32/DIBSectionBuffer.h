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

// -=- DIBSectionBuffer.h

// DIBSectionBuffer 用起来很像标准 PixelBuffer，但它关联着屏幕上的
// 某个具体窗口，需要的话可以用标准 Win32 绘图操作直接画进那个窗口。

#ifndef __RFB_WIN32_DIB_SECTION_BUFFER_H__
#define __RFB_WIN32_DIB_SECTION_BUFFER_H__

#include <windows.h>

#include <core/Region.h>

#include <rfb/PixelBuffer.h>
#include <rfb/Exception.h>

namespace rfb {

  namespace win32 {

    //
    // -=- DIBSectionBuffer
    //

    class DIBSectionBuffer : public FullFramePixelBuffer {
    public:
      DIBSectionBuffer(HWND window);
      DIBSectionBuffer(HDC device);
      virtual ~DIBSectionBuffer();

    public:
      HBITMAP bitmap;
    protected:
      void initBuffer(const PixelFormat& pf, int w, int h);
      HWND window;
      HDC device;
    };

  };

};

#endif // __RFB_WIN32_DIB_SECTION_BUFFER_H__
