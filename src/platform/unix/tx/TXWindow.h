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
// TXWindow.h
//
// TXWindow 是所有 tx 窗口（控件）的基类。另外它还包含一堆静态方法
// 和成员，整个 tx 都在用。
//
// 调任何其他 tx 方法之前，必须先带着要用的 X 显示调
// TXWindow::init()。

#ifndef __TXWINDOW_H__
#define __TXWINDOW_H__

#include <X11/X.h>
#include <X11/Xlib.h>
#include <X11/Xutil.h>
#include <map>


// 用户通过窗口管理器把顶层窗口「删掉」（关掉）时，会调
// TXDeleteWindowCallback 的 deleteWindow() 方法。
class TXWindow;
class TXDeleteWindowCallback {
public:
  virtual void deleteWindow(TXWindow* w) = 0;
};

// TXEventHandler 是个接口，想在窗口上处理 X 事件的类实现它。
// 大多数窗口派生类自己就是自己的事件处理器。
class TXEventHandler {
public:
  virtual void handleEvent(TXWindow* w, XEvent* ev) = 0;
};

// TXGlobalEventHandler 跟 TXEventHandler 类似，但调得更早，
// 而且……如果事件被吞了就说明不该再往下处理了。
class TXGlobalEventHandler {
public:
  virtual bool handleGlobalEvent(XEvent* ev) = 0;
};

class TXWindow {
public:

// 构造函数——建一个给定尺寸的窗口，用默认背景（目前是灰色）。
// 有父窗口的话默认就映射出来。没指定父窗口的话，父窗口就是根
// 窗口，而且它一直不映射。
  TXWindow(Display* dpy_, int width=1, int height=1,
           TXWindow* parent_=nullptr,
           int borderWidth=0);
  virtual ~TXWindow();

// toplevel() 声明这是个顶层窗口。会在窗口上设各种跟窗口管理器
// 相关的属性。用户把窗口「删掉」（关掉）时，会通知给的那个
// TXDeleteWindowCallback。
  void toplevel(const char* name, TXDeleteWindowCallback* dwc=nullptr,
                int argc=0, char** argv=nullptr,
                const char* windowClass=nullptr,
                bool iconic=false);

// setMaxSize() 告诉窗口管理器顶层窗口最大能多大。
// 对非顶层窗口没效果。
  void setMaxSize(int w, int h);

// setUSPosition() 告诉窗口管理器「用户」要求顶层窗口放在哪个位置。
// 大多数窗口管理器会忽略程序请求的位置，所以得告诉它这是「用户」
// 要求的。对非顶层窗口没效果。
  void setUSPosition(int x, int y);

  void setGeometry(const char* geom, int x, int y, int w, int h);

  void setName(const char* name);

// setTransientFor() 告诉窗口管理器这个窗口「归」给的那个窗口。
// 窗口管理器可以按它自己的意思用这个信息。
  void setTransientFor(Window w) { XSetTransientForHint(dpy, win(), w); }

// setEventHandler() 设置处理这个窗口 X 事件的 TXEventHandler。
// 返回之前的事件处理器，这样处理器可以串起来。
  TXEventHandler* setEventHandler(TXEventHandler* h);

// 访问器方法
  Window win() { return win_; }
  int width() { return width_; }
  int height() { return height_; }

// 这个窗口拥有给定选择时，selectionOwner() 返回 true。
  bool selectionOwner(Atom selection) { return selectionOwner_[selection]; }

// 常见 Xlib 调用的包装
  void addEventMask(long mask);
  void removeEventMask(long mask);
  void map()                   { XMapWindow(dpy, win()); }
  void unmap();
  void setBg(unsigned long bg) { XSetWindowBackground(dpy, win(), bg); }
  void move(int x, int y)      { XMoveWindow(dpy, win(), x, y); }
  void resize(int w, int h);
  void raise()                 { XRaiseWindow(dpy, win()); }
  void setBorderWidth(int bw);
  void invalidate(int x=0, int y=0, int w=0, int h=0) { XClearArea(dpy, win(), x, y, w, h, True); }

// ownSelection 请求让窗口拥有给定的选择
  void ownSelection(Atom selection, Time time);


// drawBevel 画一个矩形或圆形的斜面，填满给的矩形，
// 中间、上/左、下/右分别用给的三种颜色。
  void drawBevel(GC gc, int x, int y, int w, int h, int b,
                 unsigned long middle, unsigned long tl, unsigned long br,
                 bool round=false);

// 派生类要覆写的方法

  // 窗口尺寸可能变了时调 resizeNotify()
  virtual void resizeNotify() {}

  // 窗口从窗口管理器那儿拿到键盘焦点时调 takeFocus()
  virtual void takeFocus(Time /*time*/) {}

  // 选择所有者回复了「关于某个选择的信息请求」时，
  // 调 selectionNotify()
  virtual void selectionNotify(XSelectionEvent* /*ev*/, Atom /*type*/,
// 调 selectionNotify()
                               int /*format*/, int /*nitems*/,
                               void* /*data*/) {}

  // 这个窗口是选择所有者、另一个 X 客户端来要选择时，
  // 调 selectionRequest()。它应该把给定窗口上的给定属性设成
  // 给定选择的值，成功返回 true，否则 false。
  virtual bool selectionRequest(Window /*requestor*/,
// 调 selectionRequest()。它应该把给定窗口上的给定属性设成
// 给定选择的值，成功返回 true，否则 false。
                                Atom /*selection*/,
                                Atom /*target*/,
                                Atom /*property*/) { return false;}

// 静态方法

// 调任何其他 tx 方法之前必须先调 init()。
  static void init(Display* dpy, const char* defaultWindowClass);

  // getColours() 把 cols 数组里的像素值设成可用的最佳值，
  // 就算调色板满了也一样。
  static void getColours(Display* dpy, XColor* cols, int nCols);

// 跟 X 显示的连接上有事件要处理时，就该调 handleXEvents()。
// 它处理完所有可用事件，没有更多事件时返回。
  static void handleXEvents(Display* dpy);

// setGlobalEventHandler() 设置 TXGlobalEventHandler 来拦截所有
// X 事件。返回之前的事件处理器，这样处理器可以串起来。
  static TXGlobalEventHandler* setGlobalEventHandler(TXGlobalEventHandler* h);

// windowWithName() 在显示上找指定名字的窗口。
  static Window windowWithName(Display* dpy, Window top, const char* name);

// strEmptyToNull() 返回给的字符串，但空串会变成 null，
// 这在给 Xlib 调用传 rfb 参数时很有用。
  static char* strEmptyToNull(char* s) { return s && s[0] ? s : nullptr; }

// 下面是一些默认值。
  static unsigned long black, white;
  static unsigned long defaultFg, defaultBg, lightBg, darkBg;
  static unsigned long disabledFg, disabledBg, enabledBg;
  static unsigned long scrollbarBg;
  static GC defaultGC;
  static Colormap cmap;
  static XFontSet defaultFS;
  static Time cutBufferTime;
  static Pixmap dot, tick;
  static const int dotSize, tickSize;
  static char* defaultWindowClass;

  Display* const dpy;

  int xPad, yPad, bevel;

private:

// 这个窗口的事件到达时，从 handleXEvents() 里调 handleXEvent()。
// 它先做通用的事件处理，然后再交给事件处理器。
  void handleXEvent(XEvent* ev);

  TXWindow* parent;
  Window win_;
  int width_, height_;
  TXEventHandler* eventHandler;
  TXDeleteWindowCallback* dwc;
  long eventMask;
  XSizeHints sizeHints;
  std::map<Atom,Time> selectionOwnTime;
  std::map<Atom,bool> selectionOwner_;
  bool toplevel_;

  static TXGlobalEventHandler* globalEventHandler;
};

extern Atom wmProtocols, wmDeleteWindow, wmTakeFocus;
extern Atom xaTIMESTAMP, xaTARGETS, xaSELECTION_TIME, xaSELECTION_STRING;
extern Atom xaCLIPBOARD, xaUTF8_STRING, xaINCR;

#endif
