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

// -=- RegConfig.h

// 监控注册表的类：设置一变、或者被添加/删除，就把注册表设置读进来。

#ifndef __RFB_WIN32_REG_CONFIG_H__
#define __RFB_WIN32_REG_CONFIG_H__

#include <thread>

#include <rfb_win32/Registry.h>
#include <rfb_win32/EventManager.h>
#include <rfb_win32/Handle.h>

namespace rfb {

  namespace win32 {

    class RegConfig : EventHandler {
    public:
      RegConfig(EventManager* em);
      ~RegConfig();

    // 指定从哪个注册表键读配置项
      bool setKey(const HKEY rootkey, const char* keyname);

    // 支持回调：注册表配置一变就在 RegConfig 宿主线程里跑
      class Callback {
      public:
        virtual ~Callback() {}
        virtual void regConfigChanged() = 0;
      };
      void setCallback(Callback* cb) { callback = cb; }

    // 把指定键里的条目读进 Configuration
      static void loadRegistryConfig(RegKey& key);
    protected:
    // EventHandler 接口和触发事件
      void processEvent(HANDLE event) override;

      EventManager* eventMgr;
      Handle event;
      Callback* callback;
      RegKey key;
    };

    class RegConfigThread {
    public:
      RegConfigThread();
      ~RegConfigThread();

    // 启动线程，从指定的键读
      bool start(const HKEY rootkey, const char* keyname);
    protected:
      void worker();
      EventManager eventMgr;
      RegConfig config;
      std::thread* thread;
      DWORD thread_id;
    };

  };

};

#endif // __RFB_WIN32_REG_CONFIG_H__
