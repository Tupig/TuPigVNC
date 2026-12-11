/* Copyright 2025 Adam Halim for Cendio AB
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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <assert.h>

#include <wayland-client-protocol.h>

#include <core/LogWriter.h>

#include "../../w0vncserver.h"
#include "Display.h"
#include "Object.h"
#include "Output.h"

using namespace wayland;

const wl_output_listener Output::listener = {
  .geometry = [](void* data, wl_output*, int32_t x, int32_t y,
                 int32_t physicalWidth, int32_t physicalHeight,
                 int32_t subpixel, const char* make, const char* model,
                 int32_t transform) {
    ((Output*)data)->handleGeometry(x, y, physicalWidth, physicalHeight,
                                    subpixel, make, model, transform);
  },
  .mode = [](void* data, wl_output*, uint32_t flags, int32_t width,
             int32_t height, int32_t refresh) {
    ((Output*)data)->handleMode(flags, width, height, refresh);
  },
  .done = [](void* data, wl_output*) {
    ((Output*)data)->handleDone();
  },
  .scale = [](void* data, wl_output*, int32_t factor) {
    ((Output*)data)->handleScale(factor);
  },
  .name = [](void* data, wl_output*, const char* name) {
    ((Output*)data)->handleName(name);
  },
  .description = [](void* data, wl_output*, const char* description) {
    ((Output*)data)->handleDescription(description);
  }
};

static core::LogWriter vlog("WOutput");

Output::Output(Display* display)
  : Object(display, "wl_output", &wl_output_interface), output(nullptr),
    mode({0, 0, 0, 0}), geometry({0, 0, 0, 0, 0, "", "", 0})
{
  output = (wl_output*) boundObject;

  wl_output_add_listener(output, &listener, this);
  display->roundtrip();
}

Output::~Output()
{
  wl_output_destroy(output);
}

void Output::handleGeometry(int32_t x, int32_t y,
                            int32_t physical_width,
                            int32_t physical_height,
                            int32_t subpixel, const char* make,
                            const char* model, int32_t transform)
{
  geometry = {
    .x = x,
    .y = y,
    .physical_width = physical_width,
    .physical_height = physical_height,
    .subpixel = subpixel,
    .make = make,
    .model = model,
    .transform = transform
  };
}

void Output::handleMode(uint32_t flags, int32_t width, int32_t height,
                        int32_t refresh)
{
  if (mode.width != width || mode.height != height) {
    vlog.debug("Resized from %dx%d to %dx%d", mode.width, mode.height,
                width, height);
  }

  // FIXME: 处理多屏
  // FIXME: flags「描述一个输出模式的属性」。
  // 可能的值有 0x1 - 当前
  // 0x2 - 首选
  // 估计我们不用管？
  mode = {
    .flags = flags,
    .width = width,
    .height = height,
    .refresh = refresh,
  };
}

void Output::handleDone()
{
  // 所有属性都发完了。
}

void Output::handleScale(int32_t /* factor */)
{
  // FIXME: 处理缩放
}

void Output::handleName(const char* /* name */)
{
  // 输出名，比如 "HDMI-1"、"WL-1" 等。
}

void Output::handleDescription(const char* /* description */)
{
  // 可选的描述，比如 "Dell inc. 24"
}
