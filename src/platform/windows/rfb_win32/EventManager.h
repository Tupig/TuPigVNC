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

// -=- EventManager.h

// Win32 事件管理器。调用方提供「事件 + 处理函数」对，然后在主循环里
// 用 getMessage() 代替 ::GetMessage()。事件触发时 EventManager 就调
// 对应的处理函数。
// 事件的所有权仍在调用方手里。
// 重置事件是处理函数自己的责任。

#ifndef __RFB_WIN32_EVENT_MGR_H__
#define __RFB_WIN32_EVENT_MGR_H__

#include <rfb_win32/Win32Util.h>

namespace rfb {
  namespace win32 {

    class EventHandler {
    public:
      virtual ~EventHandler() {}
      virtual void processEvent(HANDLE event) = 0;
    };

    class EventManager {
    public:
      EventManager();
      virtual ~EventManager();

  // 添加一个 Win32 事件和它的处理函数
  // 注意：处理函数必须对事件调 ResetEvent。
  // 注意：调用方保留事件的所有权。
      virtual bool addEvent(HANDLE event, EventHandler* ecb);

  // 移除一个 Win32 事件
      virtual void removeEvent(HANDLE event);

      // getMessage
  // 等线程消息队列上有消息可用，然后返回它。等待期间如果注册的
  // 事件被置上了，返回前会先调它们的处理函数。
  // 消息是 WM_QUIT 时返回零，出错返回 -1，其他情况返回 >0。
      virtual BOOL getMessage(MSG* msg, HWND hwnd, UINT minMsg, UINT maxMsg);

    protected:
      // checkTimeouts
  // 派生类应该覆写它做额外处理，返回「多少毫秒之后该再调一次回调」。
      virtual int checkTimeouts();

      HANDLE events[MAXIMUM_WAIT_OBJECTS];
      EventHandler* handlers[MAXIMUM_WAIT_OBJECTS-1];
      unsigned int eventCount;
    };

  };
};

#endif
