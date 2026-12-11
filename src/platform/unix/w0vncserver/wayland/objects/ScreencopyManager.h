/* Copyright 2025-2026 Adam Halim for Cendio AB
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

#ifndef __WAYLAND_SCREENCOPY_MANAGER_H__
#define __WAYLAND_SCREENCOPY_MANAGER_H__

#include <stddef.h>

#include <functional>

#include <core/Region.h>
#include <rfb/PixelFormat.h>

#include "Shm.h"
#include "Object.h"

struct wl_buffer;
struct zwlr_screencopy_manager_v1;
struct zwlr_screencopy_frame_v1;
struct zwlr_screencopy_frame_v1_listener;
struct BufferInfo;

namespace wayland {
  class Display;
  class Shm;
  class ShmPool;
  class Output;

  class ScreencopyManager : public Object {
  public:
    ScreencopyManager(Display* display, Output* output,
                      std::function<void(uint8_t*, core::Region, uint32_t, uint32_t)> readyCallback,
                      std::function<void()> stoppedCb);
    virtual ~ScreencopyManager();

    // 远端输出尺寸变化时调用
    void resize();

    uint8_t* getBufferData();

  private:
    // 抓下一帧。这个函数是异步的。
    // handleScreencopyReady() 调过之后帧缓冲
    // 数据才可用，这时会调 captureFrameDone()。
    void captureFrame();

    // 缓冲可以安全读取、帧准备好时调用。
    void captureFrameDone();

    void stopped();

  private:
    void initBuffers(size_t size);

    // zwlr_screencopy_frame_v1 的监听器处理函数
    void handleScreencopyBuffer(uint32_t format, uint32_t width, uint32_t height,
                                uint32_t stride);
    void handleScreencopyFlags(uint32_t flags);
    void handleScreencopyReady();
    void handleScreencopyFailed();
    void handleScreencopyDamage(uint32_t x, uint32_t y, uint32_t width,
                                uint32_t height);
    void handleScreencopyLinuxDmabuf(uint32_t format, uint32_t width,
                                    uint32_t height);
    void handleScreencopyBufferDone();

  protected:
    Output* output;
    bool active;

  private:
    zwlr_screencopy_manager_v1* screencopyManager;
    zwlr_screencopy_frame_v1* frame;
    BufferInfo* info;
    Shm shm;
    ShmPool* pool;
    wl_buffer* buffer;
    core::Region accumulatedDamage;
    rfb::PixelFormat pf;
    std::function<void(uint8_t*, core::Region, uint32_t, uint32_t)> bufferEventCb;
    std::function<void()> stoppedCb;
    static const zwlr_screencopy_frame_v1_listener listener;
  };
};

#endif // __WAYLAND_SCREENCOPY_MANAGER_H__
