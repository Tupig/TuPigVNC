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
//
// TXDialog.h
//
// TXDialog 是弹出式对话框窗口。调用它的 show() 方法
// 就能让对话框显示出来。对话框分模态和非模态两种。
// 模态对话框的 show() 要等到对话框被关掉才返回；
// 非模态对话框的 show() 立刻
// 返回。
//

#ifndef __TXDIALOG_H__
#define __TXDIALOG_H__

#include <core/Exception.h>

#include "TXWindow.h"
#include <errno.h>

class TXDialog : public TXWindow, public TXDeleteWindowCallback {
public:
  TXDialog(Display* dpy_, int width, int height, const char* name,
           bool modal_=false)
    : TXWindow(dpy_, width, height), done(false), ok(false), modal(modal_)
  {
    toplevel(name, this);
    resize(width, height);
  }

  virtual ~TXDialog() {}

  // show() 让对话框显示出来。对模态对话框，它会一直
  // 处理 X 事件直到 done 标志被置上，然后返回 ok 标志的值。
  // 对非模态对话框，它总是立刻
  // 返回 true。
  bool show() {
    ok = false;
    done = false;
    initDialog();
    raise();
    map();
    if (modal) {
      while (true) {
        TXWindow::handleXEvents(dpy);
        if (done) {
          return ok;
        }
        fd_set rfds;
        FD_ZERO(&rfds);
        FD_SET(ConnectionNumber(dpy), &rfds);
        int n = select(FD_SETSIZE, &rfds, nullptr, nullptr, nullptr);
        if (n < 0) throw core::socket_error("select", errno);
      }
    }
    return true;
  }

  // initDialog() 可以在派生类里重写。通常用来
  // 保证各个复选框的状态是对的，等等。
  virtual void initDialog() {}

  // 这里重写 resize() 是为了把对话框重新居中
  void resize(int w, int h) {
    TXWindow::resize(w,h);
    int dpyWidth = WidthOfScreen(DefaultScreenOfDisplay(dpy));
    int dpyHeight = HeightOfScreen(DefaultScreenOfDisplay(dpy));
    setUSPosition((dpyWidth - width() - 10) / 2, (dpyHeight - height() - 30) / 2);
  }    

protected:
  void deleteWindow(TXWindow* /*w*/) override {
    ok = false;
    done = true;
    unmap();
  }

  bool done;
  bool ok;
  bool modal;
};

#endif
