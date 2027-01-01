/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright (C) 2011 D. R. Commander.  All Rights Reserved.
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

#include <stdexcept>

#include <core/Rect.h>

#include <rfb/JpegCompressor.h>
#include <rfb/PixelFormat.h>
#include <rfb/ClientParams.h>

#include <stdio.h>
extern "C" {
#include <jpeglib.h>
}
#include <setjmp.h>

using namespace rfb;

struct JPEGConfiguration {
    int quality;
    int subsampling;
};

// 注意：下面这些 JPEG 质量等级和子采样等级是 VirtualGL 项目
// 实测验出来的。它们大致对应下面列的压缩比，是在
// SPECviewperf 9 基准套件里「每第 10 帧」的样本上测出来的。
//
// 9 = JPEG 质量 100，无子采样（压缩比约 10:1）
//     [除了舍入误差，这应该算无损]
// 8 = JPEG 质量 92， 无子采样（压缩比约 20:1）
//     [按目前的研究，这算视觉无损]
// 7 = JPEG 质量 86， 无子采样（压缩比约 25:1）
// 6 = JPEG 质量 79， 无子采样（压缩比约 30:1）
// 5 = JPEG 质量 77， 4:2:2 子采样（压缩比约 40:1）
// 4 = JPEG 质量 62， 4:2:2 子采样（压缩比约 50:1）
// 3 = JPEG 质量 42， 4:2:2 子采样（压缩比约 60:1）
// 2 = JPEG 质量 41， 4:2:0 子采样（压缩比约 70:1）
// 1 = JPEG 质量 29， 4:2:0 子采样（压缩比约 80:1）
// 0 = JPEG 质量 15， 4:2:0 子采样（压缩比约 100:1）

static const struct JPEGConfiguration conf[10] = {
  {  15, subsample4X }, // 0
  {  29, subsample4X }, // 1
  {  41, subsample4X }, // 2
  {  42, subsample2X }, // 3
  {  62, subsample2X }, // 4
  {  77, subsample2X }, // 5
  {  79, subsampleNone }, // 6
  {  86, subsampleNone }, // 7
  {  92, subsampleNone }, // 8
  { 100, subsampleNone }  // 9
};

//
// libjpeg 能为这些特殊格式走优化过的代码路径
//

static const PixelFormat pfRGBX(32, 24, false, true, 255, 255, 255, 0, 8, 16);
static const PixelFormat pfBGRX(32, 24, false, true, 255, 255, 255, 16, 8, 0);
static const PixelFormat pfXRGB(32, 24, false, true, 255, 255, 255, 8, 16, 24);
static const PixelFormat pfXBGR(32, 24, false, true, 255, 255, 255, 24, 16, 8);

//
// JPEG 库的错误管理器实现
//

/*
 * ⚠️ 下面两条警告是 **libjpeg 的固有 API 约束**，不能靠改代码消除
 * （2026-12-24 修 /W4 警告时逐条查过，与 JpegDecompressor.cxx 同款）：
 *
 *   C4324「结构被填充」：libjpeg 要求错误管理器里带一个 jmp_buf，
 *     而 jmp_buf 后面紧跟自己的数据时必然有对齐填充。
 *     libjpeg 官方示例（example.c）就是这个样子，不是我们的写法问题。
 *
 *   C4611「_setjmp 与 C++ 对象析构的交互不可移植」：libjpeg 的错误
 *     恢复机制就是 setjmp/longjmp，跳过的栈帧不会析构——
 *     这是 setjmp/longjmp 与 C++ 的**固有不兼容**，libjpeg 无法回避。
 *     我们的规避办法：setjmp 之前不创建任何需要析构的对象，
 *     异常状态下的清理靠显式 delete 保证（见下面 setjmp 处）。
 *
 * 所以这里**局部屏蔽**这两条，并在使用点写明为什么可以这么用。
 */
#ifdef _MSC_VER
#pragma warning(push)
#pragma warning(disable: 4324)   // 「结构被填充」——libjpeg 错误管理器的固有布局
#pragma warning(disable: 4611)   // setjmp 与析构不可移植——libjpeg 的固有限制
#endif

struct JPEG_ERROR_MGR {
  struct jpeg_error_mgr pub;
  jmp_buf jmpBuffer;
  char lastError[JMSG_LENGTH_MAX];
};

static void
JpegErrorExit(j_common_ptr cinfo)
{
  JPEG_ERROR_MGR *err = (JPEG_ERROR_MGR *)cinfo->err;

  (*cinfo->err->output_message)(cinfo);
  longjmp(err->jmpBuffer, 1);
}

static void
JpegOutputMessage(j_common_ptr cinfo)
{
  JPEG_ERROR_MGR *err = (JPEG_ERROR_MGR *)cinfo->err;

  (*cinfo->err->format_message)(cinfo, err->lastError);
}

//
// JPEG 库的目标管理器实现。
//

struct JPEG_DEST_MGR {
  struct jpeg_destination_mgr pub;
  JpegCompressor *instance;
  size_t chunkSize;
};

static void
JpegInitDestination(j_compress_ptr cinfo)
{
  JPEG_DEST_MGR *dest = (JPEG_DEST_MGR *)cinfo->dest;
  JpegCompressor *jc = dest->instance;

  jc->clear();
  dest->pub.next_output_byte = jc->getptr(jc->length());
  dest->pub.free_in_buffer = dest->chunkSize = jc->avail();
}

static boolean
JpegEmptyOutputBuffer(j_compress_ptr cinfo)
{
  JPEG_DEST_MGR *dest = (JPEG_DEST_MGR *)cinfo->dest;
  JpegCompressor *jc = dest->instance;

  jc->setptr(jc->avail());
  dest->pub.next_output_byte = jc->getptr(jc->length());
  dest->pub.free_in_buffer = dest->chunkSize = jc->avail();

  return TRUE;
}

static void
JpegTermDestination(j_compress_ptr cinfo)
{
  JPEG_DEST_MGR *dest = (JPEG_DEST_MGR *)cinfo->dest;
  JpegCompressor *jc = dest->instance;

  jc->setptr(dest->chunkSize - dest->pub.free_in_buffer);
}

JpegCompressor::JpegCompressor(int bufferLen) :
  MemOutStream(bufferLen),
  qualityLevel(-1), fineQuality(-1), fineSubsampling(subsampleUndefined)
{
  cinfo = new jpeg_compress_struct;

  err = new struct JPEG_ERROR_MGR;
  cinfo->err = jpeg_std_error(&err->pub);
  snprintf(err->lastError, JMSG_LENGTH_MAX, "No error");
  err->pub.error_exit = JpegErrorExit;
  err->pub.output_message = JpegOutputMessage;

  if(setjmp(err->jmpBuffer)) {
    // libjpeg 出错时会跳到这里
    throw std::runtime_error(err->lastError);
  }

  jpeg_create_compress(cinfo);

  dest = new struct JPEG_DEST_MGR;
  dest->pub.init_destination = JpegInitDestination;
  dest->pub.empty_output_buffer = JpegEmptyOutputBuffer;
  dest->pub.term_destination = JpegTermDestination;
  dest->instance = this;
  cinfo->dest = (struct jpeg_destination_mgr *)dest;
}

JpegCompressor::~JpegCompressor(void)
{
  if(setjmp(err->jmpBuffer)) {
    // libjpeg 出错时会跳到这里
    return;
  }

  jpeg_destroy_compress(cinfo);

  delete err;
  delete dest;

  delete cinfo;
}

void JpegCompressor::setQualityLevel(int level)
{
  qualityLevel = level;
}

void JpegCompressor::setFineQualityLevel(int quality, int subsampling)
{
  fineQuality = quality;
  fineSubsampling = subsampling;
}

int JpegCompressor::getQualityLevel()
{
  return qualityLevel;
}

void JpegCompressor::compress(const uint8_t *buf, volatile int stride,
                              const core::Rect& r,
                              const PixelFormat& pf)
{
  int quality, subsampling;
  int w = r.width();
  int h = r.height();
  int pixelsize;
  uint8_t * volatile srcBuf = nullptr;
  volatile bool srcBufIsTemp = false;
  JSAMPROW * volatile rowPointer = nullptr;

  if (qualityLevel >= 0 && qualityLevel <= 9) {
    quality = conf[qualityLevel].quality;
    subsampling = conf[qualityLevel].subsampling;
  } else {
    quality = -1;
    subsampling = subsampleUndefined;
  }

  // 精细设置压过等级设置
  if (fineQuality != -1)
    quality = fineQuality;
  if (fineSubsampling != subsampleUndefined)
    subsampling = fineSubsampling;

  if(setjmp(err->jmpBuffer)) {
    // libjpeg 出错时会跳到这里
    //
    // ⚠️ C4611（setjmp 与 C++ 析构不可移植）在这里是**安全的**：
    // setjmp 之前的所有资源都用 volatile 裸指针 + new[] 管理，
    // 没有需要栈展开析构的对象；longjmp 跳到这里时，上面那两句
    // delete[] 显式释放了临时缓冲。
    // 这正是屏蔽 C4611 的依据（见文件上方 JPEG_ERROR_MGR 处的说明）。
    jpeg_abort_compress(cinfo);
    if (srcBufIsTemp && srcBuf) delete[] srcBuf;
    if (rowPointer) delete[] rowPointer;
    throw std::runtime_error(err->lastError);
  }

  cinfo->image_width = w;
  cinfo->image_height = h;
  cinfo->in_color_space = JCS_RGB;
  pixelsize = 3;

#ifdef JCS_EXTENSIONS
  // 尽量让 libjpeg 直接输出成我们的原始格式
  // libjpeg 只支持几种「标准」格式
  if (pfRGBX == pf)
    cinfo->in_color_space = JCS_EXT_RGBX;
  else if (pfBGRX == pf)
    cinfo->in_color_space = JCS_EXT_BGRX;
  else if (pfXRGB == pf)
    cinfo->in_color_space = JCS_EXT_XRGB;
  else if (pfXBGR == pf)
    cinfo->in_color_space = JCS_EXT_XBGR;

  if (cinfo->in_color_space != JCS_RGB) {
    srcBuf = (uint8_t *)buf;
    pixelsize = 4;
  }
#endif

  if (stride == 0)
    stride = w;

  if (cinfo->in_color_space == JCS_RGB) {
    srcBuf = new uint8_t[w * h * pixelsize];
    srcBufIsTemp = true;
    pf.rgbFromBuffer(srcBuf, (const uint8_t *)buf, w, stride, h);
    stride = w;
  }

  cinfo->input_components = pixelsize;

  jpeg_set_defaults(cinfo);

  if (quality >= 1 && quality <= 100) {
    jpeg_set_quality(cinfo, quality, TRUE);
    if (quality >= 96)
      cinfo->dct_method = JDCT_ISLOW;
    else
      cinfo->dct_method = JDCT_FASTEST;
  }

  switch (subsampling) {
  case subsample16X:
  case subsample8X:
    // FIXME（故意穿透到下一个 case）
  case subsample4X:
    cinfo->comp_info[0].h_samp_factor = 2;
    cinfo->comp_info[0].v_samp_factor = 2;
    break;
  case subsample2X:
    cinfo->comp_info[0].h_samp_factor = 2;
    cinfo->comp_info[0].v_samp_factor = 1;
    break;
  case subsampleGray:
    jpeg_set_colorspace(cinfo, JCS_GRAYSCALE);
    // 继续走下面的分支（故意不 break）
  default:
    cinfo->comp_info[0].h_samp_factor = 1;
    cinfo->comp_info[0].v_samp_factor = 1;
  }

  rowPointer = new JSAMPROW[h];
  for (int dy = 0; dy < h; dy++)
    rowPointer[dy] = (JSAMPROW)(&srcBuf[dy * stride * pixelsize]);

  jpeg_start_compress(cinfo, TRUE);
  while (cinfo->next_scanline < cinfo->image_height)
    jpeg_write_scanlines(cinfo, &rowPointer[cinfo->next_scanline],
      cinfo->image_height - cinfo->next_scanline);

  jpeg_finish_compress(cinfo);

  if (srcBufIsTemp) delete[] srcBuf;
  delete[] rowPointer;
}

void JpegCompressor::writeBytes(const uint8_t* /*data*/, int /*length*/)
{
  throw std::logic_error("writeBytes() is not valid with a JpegCompressor instance.  Use compress() instead.");
}

#ifdef _MSC_VER
#pragma warning(pop)   // 恢复文件上方的 warning(push)
#endif
