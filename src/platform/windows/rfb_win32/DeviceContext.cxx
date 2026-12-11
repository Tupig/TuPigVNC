/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2014 Pierre Ossman for Cendio AB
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

#include <core/Exception.h>
#include <core/LogWriter.h>
#include <core/i18n.h>

#include <rfb_win32/DeviceContext.h>
#include <rfb_win32/CompatibleBitmap.h>
#include <rfb_win32/BitmapInfo.h>

using namespace core;
using namespace rfb;
using namespace win32;


static LogWriter vlog("DeviceContext");

PixelFormat DeviceContext::getPF() const {
  return getPF(dc);
}

PixelFormat DeviceContext::getPF(HDC dc) {
  bool trueColour, bigEndian;
  int bpp, depth;
  int redMax, greenMax, blueMax;
  int redShift, greenShift, blueShift;

  CompatibleBitmap bitmap(dc, 1, 1);

  // -=- Get the bitmap format information
  BitmapInfo bi;
  memset(&bi, 0, sizeof(bi));
  bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
  bi.bmiHeader.biBitCount = 0;
  if (!::GetDIBits(dc, bitmap, 0, 1, nullptr, (BITMAPINFO*)&bi, DIB_RGB_COLORS)) {
    throw core::win32_error(_("Unable to determine device pixel format"), GetLastError());
  }
  if (!::GetDIBits(dc, bitmap, 0, 1, nullptr, (BITMAPINFO*)&bi, DIB_RGB_COLORS)) {
    throw core::win32_error(_("Unable to determine device pixel format"), GetLastError());
  }

  // 设置初始的格式信息
  trueColour = bi.bmiHeader.biBitCount > 8;
  bigEndian = 0;
  bpp = bi.bmiHeader.biBitCount;

  if (trueColour) {
    DWORD rMask=0, gMask=0, bMask=0;

  // DIB 区用的是哪种真彩色格式？
    switch (bi.bmiHeader.biCompression) {
    case BI_RGB:
  // 默认 RGB 布局
      switch (bi.bmiHeader.biBitCount) {
      case 16:
  // RGB 555 - 高彩色
        vlog.info(_("16-bit high colour"));
        rMask = 0x7c00;
        bMask = 0x001f;
        gMask = 0x03e0;
        break;
      case 24:
      case 32:
  // RGB 888 - 真彩色
        vlog.info(_("24/32-bit high colour"));
        rMask = 0xff0000;
        gMask = 0x00ff00;
        bMask = 0x0000ff;
        break;
      default:
        vlog.error("Bits per pixel %u not supported", bi.bmiHeader.biBitCount);
        throw std::invalid_argument("Unknown bits per pixel specified");
      };
      break;
    case BI_BITFIELDS:
  // 自定义 RGB 布局
      rMask = bi.mask.red;
      gMask = bi.mask.green;
      bMask = bi.mask.blue;
      vlog.info(_("%d-bit with masks: (%lx, %lx, %lx)"),
                 bi.bmiHeader.biBitCount, rMask, gMask, bMask);
      break;
    };

  // 转换刚取到的数据
    initMaxAndShift(rMask, &redMax, &redShift);
    initMaxAndShift(gMask, &greenMax, &greenShift);
    initMaxAndShift(bMask, &blueMax, &blueShift);

  // 从颜色偏移算出位深
    depth = 0;
    Pixel bits = rMask | gMask | bMask;
    while (bits) {
      depth++;
      bits = bits >> 1;
    }

  // 检查位深和每像素位数是否有效
    if (depth > bpp) {
      vlog.error(_("Depth exceeds bits per pixel"));
      bpp = depth;
    }

  // 把每像素位数修正成我们能接受的
    if (bpp <= 16)
      bpp = 16;
    else if (bpp <= 32)
      bpp = 32;
  } else {
  // 调色板格式——位深反映的是颜色数量，
  // 但每像素位数**永远是** 8
    depth = bpp;
    if (bpp < 8)
      bpp = 8;
    vlog.info(_("%d-colour palettised"), 1<<depth);
  // 其实用不上，设一下让编译器高兴
    redMax = redShift = 0;
    greenMax = greenShift = 0;
    blueMax = blueShift = 0;
  }


  return PixelFormat(bpp, depth, bigEndian, trueColour,
		                 redMax, greenMax, blueMax,
		                 redShift, greenShift, blueShift);
}

Rect DeviceContext::getClipBox() const {
  return getClipBox(dc);
}

Rect DeviceContext::getClipBox(HDC dc) {
  // 取显示尺寸
  RECT cr;
  if (!GetClipBox(dc, &cr))
    throw core::win32_error("GetClipBox", GetLastError());
  return {cr.left, cr.top, cr.right, cr.bottom};
}


DeviceDC::DeviceDC(const char* deviceName) {
  dc = ::CreateDC("DISPLAY", deviceName, nullptr, nullptr);
  if (!dc)
    throw core::win32_error(_("Failed to create DeviceDC"), GetLastError());
}

DeviceDC::~DeviceDC() {
  if (dc)
    DeleteDC(dc);
}


WindowDC::WindowDC(HWND wnd) : hwnd(wnd) {
  dc = GetDC(wnd);
  if (!dc)
    throw core::win32_error("GetDC", GetLastError());
}

WindowDC::~WindowDC() {
  if (dc)
    ReleaseDC(hwnd, dc);
}


CompatibleDC::CompatibleDC(HDC existing) {
  dc = CreateCompatibleDC(existing);
  if (!dc)
    throw core::win32_error("CreateCompatibleDC", GetLastError());
}

CompatibleDC::~CompatibleDC() {
  if (dc)
    DeleteDC(dc);
}


BitmapDC::BitmapDC(HDC hdc, HBITMAP hbitmap) : CompatibleDC(hdc){
  oldBitmap = (HBITMAP)SelectObject(dc, hbitmap);
  if (!oldBitmap)
    throw core::win32_error("SelectObject", GetLastError());
}

BitmapDC::~BitmapDC() {
  SelectObject(dc, oldBitmap);
}
