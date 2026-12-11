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

// -=- SDisplayCorePolling.h
//
// SDisplayCore 的一种实现：就是分块轮询屏幕来检测变化。
// 这个 Core 会定期通知 SDisplay 的 updateEvent，让它回调 Core，
// 把变化传给 VNC 服务端。


#ifndef __RFB_SDISPLAY_CORE_POLLING_H__
#define __RFB_SDISPLAY_CORE_POLLING_H__

#include <rfb_win32/SDisplay.h>
#include <rfb_win32/IntervalTimer.h>
#include <rfb_win32/WMWindowCopyRect.h>

namespace rfb {
  namespace win32 {

    class SDisplayCorePolling : public SDisplayCore, protected MsgWindow {
    public:
      SDisplayCorePolling(SDisplay* display, UpdateTracker* ut, int pollIntervalMs=50);
      ~SDisplayCorePolling();

  // - 由 SDisplay 调用来把屏幕尺寸告诉 Core
      void setScreenRect(const core::Rect& screenRect_) override;

  // - 由 SDisplay 调用来把更新冲给指定的跟踪器
      void flushUpdates() override;

      const char* methodName() const override { return "Polling"; }

    protected:
  // - MsgWindow 的覆写
  // processMessage 用来服务光标定时器和轮询定时器
      LRESULT processMessage(UINT msg, WPARAM wParam, LPARAM lParam) override;

  // - 用来跟踪桌面状态的钩子子组件
      WMCopyRect copyrect;

  // - 后台全屏轮询相关的字段
      IntervalTimer pollTimer;
      static const unsigned int pollTimerId;
      core::Rect screenRect;
      int pollInterval;
      int pollNextY;
      int pollIncrementY;
      bool pollNextStrip;

  // - 指回拥有它的 SDisplay 的句柄，以及要冲给谁（UpdateTracker）
      SDisplay* display;
      UpdateTracker* updateTracker;
    };

  };
};

#endif
