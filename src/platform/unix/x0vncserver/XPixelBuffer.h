/* Copyright (C) 2007-2008 Constantin Kaplinsky.  All Rights Reserved.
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
// XPixelBuffer.h
//

#ifndef __XPIXELBUFFER_H__
#define __XPIXELBUFFER_H__

#include <rfb/PixelBuffer.h>

#include "Image.h"
#include "PollingManager.h"

namespace rfb { class VNCServer; }

//
// XPixelBuffer 是基于 Image 的 FullFramePixelBuffer 实现。
//

class XPixelBuffer : public rfb::FullFramePixelBuffer
{
public:
  XPixelBuffer(Display* dpy, ImageFactory& factory, const core::Rect& rect);
  virtual ~XPixelBuffer();

  // 提供对底层 Image 对象的访问。
  const Image *getImage() const { return m_image; }

  // 检测变化的像素，通知服务端。
  inline void poll(rfb::VNCServer *server) { m_poller->poll(server); }

  // 重写 PixelBuffer::grabRegion()。
  void grabRegion(const core::Region& region) override;

protected:
  PollingManager *m_poller;

  Display *m_dpy;
  Image* m_image;
  int m_offsetLeft;
  int m_offsetTop;

  // 把像素从屏幕拷到像素缓冲，
  // for the specified rectangular area of the buffer.
  inline void grabRect(const core::Rect& r) {
    m_image->get(DefaultRootWindow(m_dpy),
		 m_offsetLeft + r.tl.x, m_offsetTop + r.tl.y,
		 r.width(), r.height(), r.tl.x, r.tl.y);
  }
};

#endif // __XPIXELBUFFER_H__

