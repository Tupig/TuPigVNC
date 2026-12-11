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

// -=- WMPoller.h
//
// 轮询前台窗口。pollOnlyConsoles 标志置上的话，
// 先检查前台窗口的窗口类，只有是控制台才轮询它。
// pollAllWindows 标志置上的话，就遍历可见窗口、轮询可见的部分。
// pollOnlyConsoles 也置上的话，就只轮询控制台窗口的可见部分。

#ifndef __RFB_WIN32_WM_POLLER_H__
#define __RFB_WIN32_WM_POLLER_H__

#include <windows.h>

#include <core/Configuration.h>

#include <rfb/UpdateTracker.h>

namespace rfb {

  namespace win32 {

    class WMPoller {
    public:
      WMPoller() : ut(nullptr) {}

      bool processEvent();
      bool setUpdateTracker(UpdateTracker* ut);

      static core::BoolParameter poll_console_windows;
    protected:
      struct PollInfo {
        core::Region poll_include;
        core::Region poll_exclude;
      };
      static bool checkPollWindow(HWND w);
      static void pollWindow(HWND w, PollInfo* info);
      static BOOL CALLBACK enumWindowProc(HWND w, LPARAM lp);
      UpdateTracker* ut;
    };

  };

};

#endif // __RFB_WIN32_WM_POLLER_H__
