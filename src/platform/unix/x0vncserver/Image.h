/* Copyright (C) 2002-2003 RealVNC Ltd.  All Rights Reserved.
 * Copyright (C) 2004-2005 Constantin Kaplinsky.  All Rights Reserved.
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
// Image.h
//

#ifndef __IMAGE_H__
#define __IMAGE_H__

#include <X11/Xlib.h>
#include <X11/Xutil.h>

//
// Image 类是基于 Xlib 的屏幕图像存储实现。
//

class Image {

public:

  Image(Display *d);
  Image(Display *d, int width, int height);
  virtual ~Image();

  virtual const char *className() const {
    return "Image";
  }
  virtual const char *classDesc() const {
    return "basic Xlib image";
  }

  virtual void get(Window wnd, int x = 0, int y = 0);
  virtual void get(Window wnd, int x, int y, int w, int h,
                   int dst_x = 0, int dst_y = 0);

  // 把像素从一张图像拷到另一张图像。
  virtual void updateRect(XImage *src, int dst_x = 0, int dst_y = 0);
  virtual void updateRect(Image *src, int dst_x = 0, int dst_y = 0);
  virtual void updateRect(XImage *src, int dst_x, int dst_y, int w, int h);
  virtual void updateRect(Image *src, int dst_x, int dst_y, int w, int h);
  virtual void updateRect(XImage *src, int dst_x, int dst_y,
                          int src_x, int src_y, int w, int h);
  virtual void updateRect(Image *src, int dst_x, int dst_y,
                          int src_x, int src_y, int w, int h);

  // 指向对应 XImage 的指针，为了效率设为 public。
  // 注意：这个字段为 NULL 时，除了 Init() 之外
  // 别的什么方法都不能调。
  XImage *xim;

  // 取指向给定坐标处数据的指针。
  inline char *locatePixel(int x, int y) const {
    return (xim->data +
            y * xim->bytes_per_line +
            x * (xim->bits_per_pixel / 8));
  }

protected:

  void Init(int width, int height);

  // Like updateRect(), but does not check arguments.
  void copyPixels(XImage *src,
                  int dst_x, int dst_y,
                  int src_x, int src_y,
                  int w, int h);

  Display *dpy;
};

//
// ShmImage 用 X 服务端的 MIT-SHM 扩展来取图像数据。
//

#include <X11/extensions/XShm.h>

class ShmImage : public Image {

public:

  ShmImage(Display *d);
  ShmImage(Display *d, int width, int height);
  virtual ~ShmImage();

  const char *className() const override {
    return "ShmImage";
  }
  const char *classDesc() const override {
    return "shared memory image";
  }

  void get(Window wnd, int x = 0, int y = 0) override;
  void get(Window wnd, int x, int y, int w, int h,
           int dst_x = 0, int dst_y = 0) override;

protected:

  void Init(int width, int height, const XVisualInfo *vinfo = nullptr);

  XShmSegmentInfo *shminfo;

};

//
// ImageFactory 类用来创建最适合当前 X 服务端和
// 用户环境的 Image 派生对象
// settings.
//

class ImageFactory {

public:

  ImageFactory(bool allowShm);
  virtual ~ImageFactory();

  bool isShmAllowed()     { return mayUseShm; }

  virtual Image *newImage(Display *d, int width, int height);

protected:

  bool mayUseShm;

};

#endif // __IMAGE_H__
