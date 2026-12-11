/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2009-2019 Pierre Ossman for Cendio AB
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
// SMsgWriter——服务端写 RFB 消息用的类。
//

#ifndef __RFB_SMSGWRITER_H__
#define __RFB_SMSGWRITER_H__

#include <stdint.h>

namespace core { struct Rect; }

namespace rdr { class OutStream; }

namespace rfb {

  class ClientParams;
  class PixelFormat;
  struct ScreenSet;

  class SMsgWriter {
  public:
    SMsgWriter(ClientParams* client, rdr::OutStream* os);
    virtual ~SMsgWriter();

    // writeServerInit() 只能在协议初始化里合适的时机调。
    void writeServerInit(uint16_t width, uint16_t height,
                         const PixelFormat& pf, const char* name);

    // 写普通协议消息的方法

    // writeSetColourMapEntries() 写一条 setColourMapEntries 消息，
    // 用给定的颜色项。
    void writeSetColourMapEntries(int firstColour, int nColours,
                                  const uint16_t red[],
                                  const uint16_t green[],
                                  const uint16_t blue[]);

    // writeBell() 就是让客户端响一声。
    void writeBell();

    void writeServerCutText(const char* str);

    void writeClipboardCaps(uint32_t caps, const uint32_t* lengths);
    void writeClipboardRequest(uint32_t flags);
    void writeClipboardPeek(uint32_t flags);
    void writeClipboardNotify(uint32_t flags);
    void writeClipboardProvide(uint32_t flags, const size_t* lengths,
                               const uint8_t* const* data);

    // writeFence() 给客户端发一条新的 fence 请求或响应。
    void writeFence(uint32_t flags, unsigned len, const uint8_t data[]);

    // writeEndOfContinuousUpdates() 表示我们已经退出持续更新模式了。
    void writeEndOfContinuousUpdates();

    // writeDesktopSize() 不会立刻写出去，而是把相关的伪矩形
    // 写进下一次更新里。
    void writeDesktopSize(uint16_t reason, uint16_t result=0);

    void writeSetDesktopName();

    // 跟 setDesktopSize 一样，光标消息也没法立刻写出去。
    void writeCursor();

    // 把服务端更新后的光标位置告诉客户端。
    void writeCursorPos();

    // LED 状态消息也一样
    void writeLEDState();

    // 还有 QEMU 键盘事件握手
    void writeQEMUKeyEvent();

    // 让客户端知道我们支持扩展鼠标按键
    void writeExtendedMouseButtonsSupport();

    // needFakeUpdate() 返回 true 表示需要立刻来一次更新，
    // 好把伪矩形冲给客户端。
    bool needFakeUpdate();

    // needNoDataUpdate() 返回 true 表示需要发一次不含帧缓冲变更的
    // 更新（用 writeNoDataUpdate()）。常见的是那种改帧缓冲尺寸或
    // 屏幕布局的更新。
    bool needNoDataUpdate();

    // writeNoDataUpdate() 写一次只含伪矩形的帧缓冲更新。
    void writeNoDataUpdate();

    // writeFramebufferUpdateStart() 开一次更新，之后你可以用
    // writeCopyRect() 和各种编码器往里填。最后调
    // writeFramebufferUpdateEnd() 收尾。
    void writeFramebufferUpdateStart(int nRects);
    void writeFramebufferUpdateEnd();

    // CopyRect 矩形没有专门的编码器。
    void writeCopyRect(const core::Rect& r, int srcX, int srcY);

    // 编码器该调这两个来标记每个矩形的开始和结束。
    void startRect(const core::Rect& r, int enc);
    void endRect();

  protected:
    void startMsg(int type);
    void endMsg();

    void writePseudoRects();
    void writeNoDataRects();

    void writeSetDesktopSizeRect(int width, int height);
    void writeExtendedDesktopSizeRect(uint16_t reason, uint16_t result,
                                      int fb_width, int fb_height,
                                      const ScreenSet& layout);
    void writeSetDesktopNameRect(const char *name);
    void writeSetCursorRect(int width, int height,
                            int hotspotX, int hotspotY,
                            const uint8_t* data, const uint8_t* mask);
    void writeSetXCursorRect(int width, int height,
                             int hotspotX, int hotspotY,
                             const uint8_t* data, const uint8_t* mask);
    void writeSetCursorWithAlphaRect(int width, int height,
                                     int hotspotX, int hotspotY,
                                     const uint8_t* data);
    void writeSetVMwareCursorRect(int width, int height,
                                  int hotspotX, int hotspotY,
                                  const uint8_t* data);
    void writeSetVMwareCursorPositionRect(int hotspotX, int hotspotY);
    void writeLEDStateRect(uint8_t state);
    void writeQEMUKeyEventRect();
    void writeExtendedMouseButtonsRect();

    ClientParams* client;
    rdr::OutStream* os;

    int nRectsInUpdate;
    int nRectsInHeader;

    bool needSetDesktopName;
    bool needCursor;
    bool needCursorPos;
    bool needLEDState;
    bool needQEMUKeyEvent;
    bool needExtMouseButtonsEvent;

    typedef struct {
      uint16_t reason, result;
    } ExtendedDesktopSizeMsg;

    std::list<ExtendedDesktopSizeMsg> extendedDesktopSizeMsgs;
  };
}
#endif
