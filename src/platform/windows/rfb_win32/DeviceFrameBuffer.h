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

// -=- DeviceFrameBuffer.h
//
// DeviceFrameBuffer 类把「给定设备上下文句柄（HDC）」的像素数据
// 封装起来

// *** 这个接口得整理一下，把不同的坐标系分清楚

#ifndef __RFB_WIN32_DEVICE_FRAME_BUFFER_H__
#define __RFB_WIN32_DEVICE_FRAME_BUFFER_H__

#include <windows.h>

#include <core/Configuration.h>
#include <core/Region.h>

#include <rfb_win32/DIBSectionBuffer.h>

#include <rfb/Cursor.h>
#include <rfb/Exception.h>

namespace rfb {

  class VNCServer;

  namespace win32 {

    // -=- DeviceFrameBuffer interface

// 构造 DeviceFrameBuffer 时传一个 HDC，它指向某个窗口或整个显示。
// 还可以传一个矩形，指定「设备相对坐标」里哪块才是要当成桌面的
// 实际矩形。

// 坐标系的坑到这儿就开始烦人了。坐标可能有三种不同的「原点」：
//
// Desktop - VNC 坐标，左上角永远是 (0,0)
// Device - 设备上下文坐标。左上角**通常**是 (0,0)，但也可能是别的。
// Window - 相对于所给 DC 里指定子矩形的坐标。
// Screen - 相对于整个 Windows 虚拟屏幕的坐标。虚拟屏幕包含所有
//          属于 Windows 桌面的显示器。

// data 成员指向当前显示数据的内部镜像。调 grab 系列函数可以把
// 缓冲里单独的矩形或区域刷新到最新。

    class DeviceFrameBuffer : public DIBSectionBuffer {
    public:
      DeviceFrameBuffer(HDC deviceContext, const core::Rect& area_={});
      virtual ~DeviceFrameBuffer();

    // - FrameBuffer 的覆写

      virtual void grabRect(const core::Rect& rect);
      void grabRegion(const core::Region& region) override;

    // - DeviceFrameBuffer 专有方法

      void setCursor(HCURSOR c, VNCServer* server);

    // 设 grabRect 出错时该忽略还是抛异常。
    // 只有确定你会用别的方式捕获错误时才这么设！
      void setIgnoreGrabErrors(bool ie) {ignoreGrabErrors=ie;}
      
      static core::BoolParameter useCaptureBlt;

    protected:
    // 把给的桌面坐标翻译成设备相对坐标。
    // 这个平移可能受启动时传入的子矩形影响。
      core::Point desktopToDevice(const core::Point p) const {return p.translate(deviceCoords.tl);}

      HDC device;
      core::Rect deviceCoords;
      bool ignoreGrabErrors;
    };

  };

};

#endif // __RFB_WIN32_DEVICE_FRAME_BUFFER_H__
