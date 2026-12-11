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

// -=- SDisplayCoreWMHooks.h
//
// SDisplayCore 的一种实现：用 WMHooks 抓取显示上的变化。
// 一检测到变化就通知 SDisplay 的 updateEvent，这样它就能先做些
// 杂活（比如确认当前活跃桌面是对的），然后再把变化从 Core 冲给
// VNC 服务端。变化到 VNC 服务端之前，SDisplay 会先裁剪一遍。


#ifndef __RFB_SDISPLAY_CORE_WMHOOKS_H__
#define __RFB_SDISPLAY_CORE_WMHOOKS_H__

#include <rfb_win32/SDisplayCorePolling.h>
#include <rfb_win32/WMHooks.h>
#include <rfb_win32/WMPoller.h>

namespace rfb {
  namespace win32 {

    class SDisplayCoreWMHooks : public SDisplayCorePolling {
    public:
      SDisplayCoreWMHooks(SDisplay* display, UpdateTracker* ut);
      ~SDisplayCoreWMHooks();

  // - 由 SDisplay 调用来把更新冲给指定的跟踪器
      void flushUpdates() override;

      const char* methodName() const override { return "VNC Hooks"; }

    protected:
  // - MsgWindow 的覆写
  // processMessage 用来服务光标定时器和轮询定时器
      LRESULT processMessage(UINT msg, WPARAM wParam, LPARAM lParam) override;

  // - 用来跟踪桌面状态的钩子子组件
      WMHooks hooks;
      WMPoller poller;
      IntervalTimer cursorTimer;
      IntervalTimer consolePollTimer;
      bool pollConsoles;
      static const unsigned int consolePollTimerId;
      static const unsigned int cursorTimerId;
    };

  };
};

#endif
