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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <stdio.h>
#include <assert.h>

#include <core/Rect.h>
#include <core/string.h>

#include <rdr/OutStream.h>
#include <rdr/MemOutStream.h>
#include <rdr/ZlibOutStream.h>

#include <rfb/msgTypes.h>
#include <rfb/fenceTypes.h>
#include <rfb/qemuTypes.h>
#include <rfb/clipboardTypes.h>
#include <rfb/PixelFormat.h>
#include <rfb/ScreenSet.h>
#include <rfb/ServerParams.h>
#include <rfb/CMsgWriter.h>

using namespace rfb;

CMsgWriter::CMsgWriter(ServerParams* server_, rdr::OutStream* os_)
  : server(server_), os(os_)
{
}

CMsgWriter::~CMsgWriter()
{
}

void CMsgWriter::writeClientInit(bool shared)
{
  os->writeU8((uint8_t)shared);
  endMsg();
}

void CMsgWriter::writeSetPixelFormat(const PixelFormat& pf)
{
  startMsg(msgTypeSetPixelFormat);                                 
  os->pad(3);
  pf.write(os);
  endMsg();
}

void CMsgWriter::writeSetEncodings(const std::list<uint32_t> encodings)
{
  startMsg(msgTypeSetEncodings);
  os->pad(1);
  // 编码列表长度写进协议头的是 uint16。列表长度超过 65535 会被截断，
  // 那样服务端只认得前 65535 个编码，行为静默出错——所以这里显式检查。
  if (encodings.size() > 0xFFFF)
    throw std::invalid_argument("Too many encodings for SetEncodings message");
  os->writeU16(static_cast<uint16_t>(encodings.size()));
  for (uint32_t encoding : encodings)
    os->writeU32((uint32_t)encoding);
  endMsg();
}

void CMsgWriter::writeSetDesktopSize(int width, int height,
                                     const ScreenSet& layout)
{
  if (!server->supportsSetDesktopSize)
    throw std::logic_error("Server does not support SetDesktopSize");

  startMsg(msgTypeSetDesktopSize);
  os->pad(1);

  os->writeU16((uint16_t)width);
  os->writeU16((uint16_t)height);

  os->writeU8((uint8_t)layout.num_screens());
  os->pad(1);

  ScreenSet::const_iterator iter;
  for (iter = layout.begin();iter != layout.end();++iter) {
    os->writeU32((uint32_t)iter->id);
    os->writeU16((uint16_t)iter->dimensions.tl.x);
    os->writeU16((uint16_t)iter->dimensions.tl.y);
    os->writeU16((uint16_t)iter->dimensions.width());
    os->writeU16((uint16_t)iter->dimensions.height());
    os->writeU32((uint32_t)iter->flags);
  }

  endMsg();
}

void CMsgWriter::writeFramebufferUpdateRequest(const core::Rect& r,
                                               bool incremental)
{
  startMsg(msgTypeFramebufferUpdateRequest);
  os->writeU8((uint8_t)incremental);
  os->writeU16((uint16_t)r.tl.x);
  os->writeU16((uint16_t)r.tl.y);
  os->writeU16((uint16_t)r.width());
  os->writeU16((uint16_t)r.height());
  endMsg();
}

void CMsgWriter::writeEnableContinuousUpdates(bool enable,
                                              int x, int y, int w, int h)
{
  if (!server->supportsContinuousUpdates)
    throw std::logic_error("Server does not support continuous updates");

  startMsg(msgTypeEnableContinuousUpdates);

  os->writeU8((uint8_t)!!enable);

  os->writeU16((uint16_t)x);
  os->writeU16((uint16_t)y);
  os->writeU16((uint16_t)w);
  os->writeU16((uint16_t)h);

  endMsg();
}

void CMsgWriter::writeFence(uint32_t flags, unsigned len, const uint8_t data[])
{
  if (!server->supportsFence)
    throw std::logic_error("Server does not support fences");
  if (len > 64)
    throw std::out_of_range("Too large fence payload");
  if ((flags & ~fenceFlagsSupported) != 0)
    throw std::invalid_argument("Unknown fence flags");

  startMsg(msgTypeClientFence);
  os->pad(3);

  os->writeU32((uint32_t)flags);

  os->writeU8((uint8_t)len);
  os->writeBytes(data, len);

  endMsg();
}

void CMsgWriter::writeAppleMessage(const std::vector<uint8_t>& msg)
{
  /* Apple 私有消息自带完整头，不能套 startMsg()/endMsg() 的 RFB 包装
     （那会多写一个 type 字节，把对端的解析带偏）。 */
  if (msg.empty())
    return;
  os->writeBytes(msg.data(), (unsigned)msg.size());
  os->flush();
}

void CMsgWriter::writeKeyEvent(uint32_t keysym, uint32_t keycode, bool down)
{
  if (!server->supportsQEMUKeyEvent || !keycode) {
    /* 没有有效的 keysym，这个事件就没意义 */
    if (!keysym)
      return;

    startMsg(msgTypeKeyEvent);
    os->writeU8((uint8_t)down);
    os->pad(2);
    os->writeU32((uint32_t)keysym);
    endMsg();
  } else {
    startMsg(msgTypeQEMUClientMessage);
    os->writeU8((uint8_t)qemuExtendedKeyEvent);
    os->writeU16((uint16_t)down);
    os->writeU32((uint32_t)keysym);
    os->writeU32((uint32_t)keycode);
    endMsg();
  }
}


void CMsgWriter::writePointerEvent(const core::Point& pos,
                                   uint16_t buttonMask)
{
  core::Point p(pos);
  bool extendedMouseButtons;

  if (p.x < 0) p.x = 0;
  if (p.y < 0) p.y = 0;
  if (p.x >= server->width()) p.x = server->width() - 1;
  if (p.y >= server->height()) p.y = server->height() - 1;

  /* buttonMask 的最高位永远不会发给服务端 */
  assert(!(buttonMask & 0x8000));

  /* 只在需要时才发扩展的 pointerEvent 消息 */
  extendedMouseButtons = buttonMask & 0x7f80;

  startMsg(msgTypePointerEvent);
  if (server->supportsExtendedMouseButtons && extendedMouseButtons) {
    int higherBits;
    int lowerBits;

    higherBits = (buttonMask  >> 7) & 0xff;
    assert(!(higherBits & 0xfc)); /* Bits 2-7 are reserved */

    lowerBits = buttonMask & 0x7f;
    lowerBits |= 0x80; /* Set marker bit to 1 */

    os->writeU8((uint8_t)lowerBits);
    os->writeU16((uint16_t)p.x);
    os->writeU16((uint16_t)p.y);
    os->writeU8((uint8_t)higherBits);
  } else {
    /* 标记位必须置 0，否则服务端可能把标记位
     * 和普通 PointerEvent 里的最高位搞混
     * message.
    */
    buttonMask &= 0x7f;
    // buttonMask 是 uint16_t，& 0x7f 之后必然落在 0..127，转 uint8_t
    // 不会丢位。
    os->writeU8(static_cast<uint8_t>(buttonMask));
    os->writeU16((uint16_t)p.x);
    os->writeU16((uint16_t)p.y);
  }
  endMsg();
}


void CMsgWriter::writeClientCutText(const char* str)
{
  if (strchr(str, '\r') != nullptr)
    throw std::invalid_argument("Invalid carriage return in clipboard data");

  /* 编码对称性：接收侧（CMsgReader::readServerCutText）已经做了
     「原始字节是合法 UTF-8 就按 UTF-8 用」的检测，因为部分服务器
     （Apple Remote Desktop / macOS 屏幕共享）直接发 UTF-8。发送侧
     也必须同样处理，否则中文发回远端会被 utf8ToLatin1 全压成 '?'
     ——接收能显示中文、发出去却变成问号，往返不闭环。

     纯 ASCII 时 isValidUTF8 为 true、直接发原字节，和过去的 Latin-1
     输出完全一致，对严格遵循协议的老服务器无副作用。 */
  std::string payload;
  if (core::isValidUTF8(str))
    payload.assign(str);
  else
    payload = core::utf8ToLatin1(str);

  /* 不变量（可判定）：对任意输入——
     ① payload 超过 0xFFFFFFFF 字节时，必须在写入流的**任何**字节之前
        抛出异常，流保持原样（调用前后长度一致）；
     ② 未超限时，写入流的长度字段必须精确等于 payload 的字节数。
     检查必须在 startMsg 之前：长度字段是 uint32，ClientCutText 老协议
     一次发完，截断会让服务端只拿到一半内容（静默数据损坏）；而先写
     type/pad 再抛异常会在流里残留 4 字节，下一条消息整体错位。
     超限让调用方走 Extended Clipboard 的分块路径。 */
  if (payload.size() > 0xFFFFFFFFu)
    throw std::invalid_argument("Clipboard payload too large for ClientCutText");

  startMsg(msgTypeClientCutText);
  os->pad(3);
  os->writeU32(static_cast<uint32_t>(payload.size()));
  os->writeBytes((const uint8_t*)payload.data(), payload.size());
  endMsg();
}

void CMsgWriter::writeClipboardCaps(uint32_t caps,
                                    const uint32_t* lengths)
{
  size_t i, count;

  if (!(server->clipboardFlags() & clipboardCaps))
    throw std::logic_error("Server does not support clipboard \"caps\" action");

  count = 0;
  for (i = 0;i < 16;i++) {
    if (caps & (1 << i))
      count++;
  }

  startMsg(msgTypeClientCutText);
  os->pad(3);
  // Extended Clipboard 约定：负的长度表示「这是一条控制消息，不是正文」。
  // 这里必须用有符号算，不能写 -(4 + 4 * count)——count 是 size_t，
  // 无符号取负在 C++ 里结果仍是无符号（C4146），写进协议会是天文数字。
  os->writeS32(-static_cast<int32_t>(4 + 4 * count));

  os->writeU32((uint32_t)caps | clipboardCaps);

  count = 0;
  for (i = 0;i < 16;i++) {
    if (caps & (1 << i))
      os->writeU32((uint32_t)lengths[count++]);
  }

  endMsg();
}

void CMsgWriter::writeClipboardRequest(uint32_t flags)
{
  if (!(server->clipboardFlags() & clipboardRequest))
    throw std::logic_error("Server does not support clipboard \"request\" action");

  startMsg(msgTypeClientCutText);
  os->pad(3);
  os->writeS32(-4);
  os->writeU32((uint32_t)flags | clipboardRequest);
  endMsg();
}

void CMsgWriter::writeClipboardPeek(uint32_t flags)
{
  if (!(server->clipboardFlags() & clipboardPeek))
    throw std::logic_error("Server does not support clipboard \"peek\" action");

  startMsg(msgTypeClientCutText);
  os->pad(3);
  os->writeS32(-4);
  os->writeU32((uint32_t)flags | clipboardPeek);
  endMsg();
}

void CMsgWriter::writeClipboardNotify(uint32_t flags)
{
  if (!(server->clipboardFlags() & clipboardNotify))
    throw std::logic_error("Server does not support clipboard \"notify\" action");

  startMsg(msgTypeClientCutText);
  os->pad(3);
  os->writeS32(-4);
  os->writeU32((uint32_t)flags | clipboardNotify);
  endMsg();
}

void CMsgWriter::writeClipboardProvide(uint32_t flags,
                                      const size_t* lengths,
                                      const uint8_t* const* data)
{
  rdr::MemOutStream mos;
  rdr::ZlibOutStream zos;

  int i, count;

  if (!(server->clipboardFlags() & clipboardProvide))
    throw std::logic_error("Server does not support clipboard \"provide\" action");

  zos.setUnderlying(&mos);

  count = 0;
  for (i = 0;i < 16;i++) {
    if (!(flags & (1 << i)))
      continue;
    // lengths 是 size_t，协议里写的是 uint32。截断会导致服务端按错误长度
    // 解压，数据损坏——所以先查上限。
    if (lengths[count] > 0xFFFFFFFFu)
      throw std::invalid_argument("Clipboard chunk too large for Provide message");
    zos.writeU32(static_cast<uint32_t>(lengths[count]));
    zos.writeBytes(data[count], lengths[count]);
    count++;
  }

  zos.flush();

  startMsg(msgTypeClientCutText);
  os->pad(3);
  // 同上：负长度约定必须用有符号算（mos.length() 是 size_t）。
  os->writeS32(-static_cast<int32_t>(4 + mos.length()));
  os->writeU32((uint32_t)flags | clipboardProvide);
  os->writeBytes(mos.data(), mos.length());
  endMsg();
}

void CMsgWriter::writeQEMUAudioEnable(bool enable)
{
  startMsg(msgTypeQEMUClientMessage);
  os->writeU8((uint8_t)qemuAudio);
  os->writeU16((uint16_t)enable ? msgToQemuEnableAudio : msgToQemuDisableAudio);
  endMsg();
}

void CMsgWriter::writeQEMUAudioSetFormat(uint8_t sampleFormat,
                                         uint8_t channels,
                                         uint32_t frequency)
{
  startMsg(msgTypeQEMUClientMessage);
  os->writeU8((uint8_t)qemuAudio);
  os->writeU16((uint16_t)msgToQemuSetAudioFormat);
  os->writeU8((uint8_t)sampleFormat);
  os->writeU8((uint8_t)channels);
  os->writeU32((uint32_t)frequency);
  endMsg();
}

void CMsgWriter::startMsg(int type)
{
  os->writeU8((uint8_t)type);
}

void CMsgWriter::endMsg()
{
  os->flush();
}
