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

#ifndef __WAYLAND_PIXELBUFFER_H__
#define __WAYLAND_PIXELBUFFER_H__

#include <functional>

#include <pixman.h>

#include <rfb/PixelBuffer.h>

namespace rfb { class VNCServer; class PixelFormat; }

namespace wayland {
  class Output;
  class Display;
  class ScreencopyManager;
  class ImageCaptureSource;
  class Seat;
  class ImageCopyCaptureManager;
};

class WaylandPixelBuffer : public rfb::ManagedPixelBuffer {
public:
  WaylandPixelBuffer(wayland::Display* display, wayland::Output* output,
                     wayland::Seat* seat, rfb::VNCServer* server,
                     std::function<void()> desktopReadyCallback);
  ~WaylandPixelBuffer();

protected:
  // 有像素数据可读时调用
  void bufferEvent(uint8_t* buffer, core::Region damage, uint32_t format,
                   uint32_t transform);

private:
  // 光标图像更新时调用
  void cursorImageEvent(int width, int height, const core::Point& hotspot,
                        uint32_t shmFormat, uint32_t transform, const uint8_t* src);
  // 光标位置更新时调用
  void cursorPosEvent(const core::Point& pos);

  // 把影子帧缓冲同步到实际帧缓冲
  void syncBuffers(uint8_t* buffer, core::Region damage);
  void syncBuffersTransformed(uint8_t* buffer, core::Region damage, uint32_t shmFormat, uint32_t transform);

  // 把 wl_shm_format 转成 RGB。需要时
  // 会还原预乘的 alpha。返回的缓冲由调用方负责释放
  uint8_t* convertCursorBuffer(const uint8_t* src, uint32_t format,
                               uint32_t width, uint32_t height);

  // 把 wl_shm_format 转成 rfb::PixelFormat
  rfb::PixelFormat shmToRfbFormat(uint32_t shmFormat);

  // 把 wl_shm_format 转成 pixman 格式
  pixman_format_code_t shmToPixmanFormat(uint32_t shmFormat);

  // 接收一个变换过的缓冲，返回一个
  // 把变换撤销掉的新缓冲
  uint8_t* undoTransformation(const uint8_t* srcBuffer, int srcWidth, int srcHeight,
                              int srcStride, uint32_t shmFormat,
                              uint32_t transform);

  // 返回给定 wayland 变换的逆 pixman 变换。
  // 逆变换可以用来撤销变换
  pixman_transform_t wlToPixmanInverseTransform(uint32_t transform,
                                                int srcWidth, int srcHeight);

private:
  bool firstFrame;
  std::function<void()> desktopReadyCallback;
  rfb::VNCServer* server;
  wayland::Output* output;

  // wlr-screencopy（截屏协议）
  wayland::ScreencopyManager* screencopyManager;

  // ext-image-copy-capture-v1（扩展图像拷贝捕获协议）
  wayland::ImageCaptureSource* imageCaptureSource;
  wayland::ImageCopyCaptureManager* imageCopyCaptureManager;

  bool resized;
};

#endif // __WAYLAND_PIXELBUFFER_H__
