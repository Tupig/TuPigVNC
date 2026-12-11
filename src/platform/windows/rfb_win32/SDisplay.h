/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011-2019 Pierre Ossman for Cendio AB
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

// -=- SDisplay.h
//
// SDisplay 类封装了系统显示。

#ifndef __RFB_SDISPLAY_H__
#define __RFB_SDISPLAY_H__

#include <core/Configuration.h>

#include <rfb/SDesktop.h>
#include <rfb/UpdateTracker.h>

#include <rfb_win32/Handle.h>
#include <rfb_win32/EventManager.h>
#include <rfb_win32/SInput.h>
#include <rfb_win32/Clipboard.h>
#include <rfb_win32/CleanDesktop.h>
#include <rfb_win32/WMCursor.h>
#include <rfb_win32/WMNotifier.h>
#include <rfb_win32/DeviceFrameBuffer.h>
#include <rfb_win32/DeviceContext.h>

namespace rfb {

  namespace win32 {

    //
    // -=- SDisplay
    //

    class SDisplayCore {
    public:
      virtual ~SDisplayCore() {};
      virtual void setScreenRect(const core::Rect& screenRect_) = 0;
      virtual void flushUpdates() = 0;
      virtual const char* methodName() const = 0;
    };

    class QueryConnectionHandler {
    public:
      virtual ~QueryConnectionHandler() {}
      virtual void queryConnection(rfb::SConnection* conn) = 0;
    };

    class SDisplay : public SDesktop,
      WMMonitor::Notifier,
      Clipboard::Notifier,
      public EventHandler
    {
    public:
      SDisplay();
      virtual ~SDisplay();

      // -=- SDesktop 接口

      void init(VNCServer* vs) override;
      void start() override;
      void stop() override;
      void terminate() override;
      void queryConnection(rfb::SConnection* conn) override;
      void handleClipboardRequest() override;
      void handleClipboardAnnounce(bool available) override;
      void handleClipboardData(const char* data) override;
      void pointerEvent(const core::Point& pos,
                        uint16_t buttonmask) override;
      void keyEvent(uint32_t keysym, uint32_t keycode, bool down) override;

      // -=- 剪贴板事件
      
      void notifyClipboardChanged(bool available) override;

      // -=- 显示事件
      
      void notifyDisplayEvent(WMMonitor::Notifier::DisplayEventType evt) override;

      // -=- EventHandler 接口

      HANDLE getUpdateEvent() {return updateEvent;}
      HANDLE getTerminateEvent() {return terminateEvent;}
      void processEvent(HANDLE event) override;

      // -=- 通知 SDisplay 是否已启动

      void setStatusLocation(bool* status) {statusLocation = status;}

      // -=- 设置传入连接的处理器

      void setQueryConnectionHandler(QueryConnectionHandler* qch) {
        queryConnectionHandler = qch;
      }

      static core::IntParameter updateMethod;
      static core::BoolParameter disableLocalInputs;
      static core::EnumParameter disconnectAction;
      static core::BoolParameter removeWallpaper;
      static core::BoolParameter disableEffects;

      // -=- 供 VNC Config 判断钩子是否可用
      static bool areHooksAvailable();


    protected:
      bool isRestartRequired();
      void startCore();
      void stopCore();
      void restartCore();
      void recreatePixelBuffer(bool force=false);
      bool flushChangeTracker();  // 刷新时返回 true，为空时返回 false
      bool checkLedState();

      VNCServer* server;

      // -=- 显示像素缓冲区
      DeviceFrameBuffer* pb;
      DeviceContext* device;

      // -=- Windows 整个虚拟屏幕的坐标
      core::Rect screenRect;

      // -=- 所有更改都以未裁剪的显示坐标收集并合并
      //     刷新到 VNCServer 时，将其转换为服务器坐标
      //     并适当裁剪。
      SimpleUpdateTracker updates;
      ClippingUpdateTracker clipper;

      // -=- SDisplay 的内部实现
      SDisplayCore* core;
      int updateMethod_;

      // 输入
      SPointer* ptr;
      SKeyboard* kbd;
      Clipboard* clipboard;
      WMBlockInput* inputs;

      // 桌面状态
      WMMonitor* monitor;

      // 桌面优化
      CleanDesktop* cleanDesktop;
      bool isWallpaperRemoved;
      bool areEffectsDisabled;

      // 光标
      WMCursor* cursor;
      WMCursor::Info old_cursor;
      core::Region old_cursor_region;
      core::Point cursor_renderpos;

      // -=- 发出信号以触发刷新更新的事件
      Handle updateEvent;
      // -=- 发出信号以终止服务器的事件
      Handle terminateEvent;

      // -=- 活跃或非活跃状态标记的写入位置
      bool* statusLocation;

      // -=- 负责查询传入连接的处理器
      QueryConnectionHandler* queryConnectionHandler;

      unsigned ledState;
    };

  }
}

#endif // __RFB_SDISPLAY_H__
