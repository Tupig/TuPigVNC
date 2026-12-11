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
// TXCheckbox.h
//
// TXCheckbox 有一个方框，旁边配一段文字，方框可以「勾上」。
// 复选框窗口必须足够大能放下文字——放不下时会自动
// 调整到合适尺寸。
//
// 复选框有两种样式：普通样式是方框里打勾，
// 单选样式是圆圈里点个点。点击复选框的默认行为
// 是在开和关之间切换，但回调对象可以改变这个行为。
// 具体来说，要实现单选按钮的效果，回调必须保证
// 一组单选按钮里同时只有一个被选中。
//

#ifndef __TXCHECKBOX_H__
#define __TXCHECKBOX_H__

#include <algorithm>

#include "TXWindow.h"

// 复选框状态变化时会调用 TXCheckboxCallback 的
// checkboxSelect() 方法。
class TXCheckbox;
class TXCheckboxCallback {
public:
  virtual void checkboxSelect(TXCheckbox* checkbox)=0;
};


class TXCheckbox : public TXWindow, public TXEventHandler {
public:
  TXCheckbox(Display* dpy_, const char* text_, TXCheckboxCallback* cb_,
             bool radio_=false, TXWindow* parent_=nullptr,
             int w=1, int h=1)
    : TXWindow(dpy_, w, h, parent_), cb(cb_), text(nullptr),
      boxSize(radio_ ? 12 : 13), boxPad(4),
      checked_(false), disabled_(false), radio(radio_)
  {
    setEventHandler(this);
    setText(text_);
    gc = XCreateGC(dpy, win(), 0, nullptr);
    addEventMask(ExposureMask| ButtonPressMask | ButtonReleaseMask);
  }

  virtual ~TXCheckbox() {
    XFreeGC(dpy, gc);
    if (text) free(text);
  }

  // setText() 修改复选框上的文字。
  void setText(const char* text_) {
    if (text) free(text);
    text = strdup((char*)text_);
    XRectangle textExtents;
    Xutf8TextExtents(defaultFS, text, strlen(text), &textExtents, nullptr);
    int textWidth = textExtents.width;
    int textHeight = textExtents.height;
    int newWidth = std::max(width(), textWidth + xPad*2 + boxPad*2 + boxSize);
    int newHeight = std::max(height(), textHeight + yPad*2);
    if (width() < newWidth || height() < newHeight) {
      resize(newWidth, newHeight);
    }
  }

  // checked() 设置或查询复选框的状态
  void checked(bool b) { checked_ = b; paint(); }
  bool checked() { return checked_; }

  // disabled() 设置或查询复选框的禁用状态。被禁用的
  // 复选框没法通过界面修改。
  void disabled(bool b) { disabled_ = b; paint(); }
  bool disabled() { return disabled_; }

private:
  void paint() {
    if (disabled_)
      drawBevel(gc, xPad + boxPad, (height() - boxSize) / 2, boxSize, boxSize,
                bevel, disabledBg, darkBg, lightBg, radio);
    else
      drawBevel(gc, xPad + boxPad, (height() - boxSize) / 2, boxSize, boxSize,
                bevel, enabledBg, darkBg, lightBg, radio);
    XSetBackground(dpy, gc, disabled_ ? disabledBg : enabledBg);
    XSetForeground(dpy, gc, disabled_ ? disabledFg : defaultFg);
    if (checked_) {
      Pixmap icon = radio ? dot : tick;
      int iconSize = radio ? dotSize : tickSize;
      XCopyPlane(dpy, icon, win(), gc, 0, 0, iconSize, iconSize,
                 xPad + boxPad + (boxSize - iconSize) / 2,
                 (height() - iconSize) / 2, 1);
    }
    XRectangle textExtents;
    Xutf8TextExtents(defaultFS, text, strlen(text), &textExtents, nullptr);
    Xutf8DrawString(dpy, win(), defaultFS, gc, xPad + boxSize + boxPad*2,
                    height() - (height() - textExtents.height) / 2,
                    text, strlen(text));
  }

  void handleEvent(TXWindow* /*w*/, XEvent* ev) override {
    switch (ev->type) {
    case Expose:
      paint();
      break;
    case ButtonPress:
      break;
    case ButtonRelease:
      if (ev->xbutton.x >= 0 && ev->xbutton.x < width() &&
          ev->xbutton.y >= 0 && ev->xbutton.y < height()) {
        if (!disabled_) {
          checked_ = !checked_;
          if (cb) cb->checkboxSelect(this);
          paint();
        }
      }
      break;
    }
  }

  TXCheckboxCallback* cb;
  GC gc;
  char* text;
  int boxSize;
  int boxPad;
  bool checked_;
  bool disabled_;
  bool radio;
};

#endif
