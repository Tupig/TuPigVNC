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

// -=- WMHooks.h

#ifndef __RFB_WIN32_WM_HOOKS_H__
#define __RFB_WIN32_WM_HOOKS_H__

#include <windows.h>

#include <rfb/UpdateTracker.h>

#include <rfb_win32/Win32Util.h>

namespace rfb {

  namespace win32 {

    // -=- WMHooks
// 用 wm_hooks 这个 DLL 拦窗口消息，拿到「屏幕上可能变了什么」的
// **线索**。更新通过 Win32 事件通知，用 getUpdates 方法取出来，
// 这个方法是线程安全的。
    class WMHooks {
    public:
      WMHooks();
      ~WMHooks();

    // 指定要通知的事件对象。钩子子系统没起的话就起起来，
    // 起不来返回 false。
      bool setEvent(HANDLE updateEvent);

    // 把新更新拷进 UpdateTracker。加了新更新返回 true，
    // 否则返回 false。
      bool getUpdates(UpdateTracker* ut);

#ifdef _DEBUG
    // 拿到「任何被挂钩窗口」在给定范围内的消息通知
      void setDiagnosticRange(UINT min, UINT max);
#endif

    // * 内部通知函数
      void NotifyHooksRegion(const core::Region& r);
    protected:
      HANDLE updateEvent;
      bool updatesReady;
      SimpleUpdateTracker updates;
    };

    // -=- Support for filtering out local input events while remote connections are
    // 活跃。为了可移植性用 SetWindowsHookEx 实现。
    class WMBlockInput {
    public:
      WMBlockInput();
      ~WMBlockInput();
      bool blockInputs(bool block);
    protected:
      bool active;
    };

  };

};

#endif // __RFB_WIN32_WM_HOOKS_H__
