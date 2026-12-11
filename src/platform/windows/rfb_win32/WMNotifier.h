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

// -=- WMNotifier.h
//
// WMNotifier 用来接收「系统状态变了」的回调，比如显示器的
// 尺寸/格式/调色板变了。
// WMNotifier 里有个 Win32 窗口，负责接收系统事件的通知并存起来。
// 每次调 processEvent，就把进来的事件处理掉，并调对应的通知器。

#ifndef __RFB_WIN32_NOTIFIER_H__
#define __RFB_WIN32_NOTIFIER_H__

#include <rfb/SDesktop.h>
#include <rfb_win32/MsgWindow.h>
#include <rfb_win32/DeviceFrameBuffer.h>
#include <rfb_win32/SInput.h>

namespace rfb {

  namespace win32 {

    // -=- Window Message Monitor implementation

    class WMMonitor : MsgWindow {
    public:

      class Notifier {
      public:
        typedef enum {DisplaySizeChanged,
          DisplayPixelFormatChanged} DisplayEventType;
        virtual void notifyDisplayEvent(DisplayEventType evt) = 0;
      };

      WMMonitor();
      virtual ~WMMonitor();

      void setNotifier(Notifier* wmn) {notifier=wmn;}

    protected:
    // - 内部 MsgWindow 回调
      LRESULT processMessage(UINT msg, WPARAM wParam, LPARAM lParam) override;

      Notifier* notifier;
    };

  };

};

#endif // __RFB_WIN32_WMNOTIFIER_H__
