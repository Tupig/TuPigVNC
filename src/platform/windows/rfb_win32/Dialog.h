/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright (C) 2010 D. R. Commander.  All Rights Reserved.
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

#ifndef __RFB_WIN32_DIALOG_H__
#define __RFB_WIN32_DIALOG_H__

#include <string>

#include <windows.h>
#include <prsht.h>
#include <list>

namespace rfb {

  namespace win32 {

    // Dialog - 一个简单的 Win32 对话框。派生类覆写 initDialog()、
    // command() 和 ok() 来做具体的事。建个 Dialog 对象、调 show()
    // 就能弹出个简单对话框。

    class Dialog {
    public:

      Dialog(HINSTANCE inst);
      virtual ~Dialog();

      // showDialog() 显示对话框。它会在对话框被关掉时返回，按下
      // 「确定」返回 true，否则返回 false。resource 参数指定对话框
      // 资源（通常是 MAKEINTRESOURCE 宏展开），owner 是可选的窗口
      // 句柄——对话框显示期间，对应窗口会被禁用。

      bool showDialog(const char* resource, HWND owner=nullptr);

      // 收到 WM_INITDIALOG 消息时调 initDialog()。

      virtual void initDialog() {}

      // 收到除 IDOK 或 IDCANCEL 之外的 WM_COMMAND 消息项时调
      // onCommand()。命令处理了就返回 true。

      virtual bool onCommand(int /*item*/, int /*cmd*/) { return false; }

      // 收到 WM_MENU 消息时调 onHelp()。这表示该显示上下文相关的
      // 帮助了，比如某个对话框控件的帮助。命令处理了就返回 true。

      virtual bool onHelp(int /*item*/) { return false; }

      // 按下「确定」按钮时调 onOk()。hwnd 参数是对话框的窗口句柄。

      virtual bool onOk() { return true; }

      // 读控件的状态
      bool isItemChecked(int id);
      int getItemInt(int id);
      const char *getItemString(int id);
      
      // 设控件的状态
      void setItemChecked(int id, bool state);
      void setItemInt(int id, int value);
      void setItemString(int id, const char* s);

      // enableItem 用来把控件置灰（让它点不了），或者重新启用。
      void enableItem(int id, bool state);

    protected:
      static INT_PTR CALLBACK staticDialogProc(HWND hwnd, UINT msg,
			      WPARAM wParam, LPARAM lParam);
      virtual BOOL dialogProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam);
      HINSTANCE inst;
      HWND handle;
      bool alreadyShowing;
    };

    // PropertySheetPage
    // 用来在 PropertySheet 里定义属性页的类。
    // 每个页面都关联一个对话框资源，由传给构造函数的 "id" 参数指定。

    class PropSheetPage;

    class PropSheet {
    public:
      PropSheet(HINSTANCE inst, const char* title, std::list<PropSheetPage*> pages, HICON icon=nullptr);
      virtual ~PropSheet();

      // 显示属性表
      bool showPropSheet(HWND owner, bool showApply = false, bool showCtxtHelp = false, bool capture=false);
      
      // 对每个已经调过 initDialog 的页面再调一次。
      // 注意：还没显示过的页面不会被调。
      // 注意：只能在属性表可见时调。
      void reInitPages();

      // 对每个已经调过 initDialog 的页面调 onOk，只要有任何一个返回
      // false 就返回 false，否则返回 true。**所有** onOk() 都会被调，
      // 即使其中某个失败了。
      // 注意：还没显示过的页面不会被调。
      // 注意：只能在属性表可见时调。
      bool commitPages();

      friend class PropSheetPage;

    protected:
      HWND owner;
      HICON icon;
      std::list<PropSheetPage*> pages;
      HINSTANCE inst;
      std::string title;
      HWND handle;
      bool alreadyShowing;
    };

    class PropSheetPage : public Dialog {
    public:
      PropSheetPage(HINSTANCE inst, const char* id);
      virtual ~PropSheetPage();

      void setChanged(bool changed);

      friend class PropSheet;

    protected:
      void setPropSheet(PropSheet* ps) {propSheet = ps;};
      static INT_PTR CALLBACK staticPageProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam);
      BOOL dialogProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) override;
      PROPSHEETPAGE page;
      PropSheet* propSheet;
    };

  };

};

#endif // __RFB_WIN32_DIALOG_H__
