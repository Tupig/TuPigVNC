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

#include <assert.h>
#include <stdio.h>

#include <vector>

#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>

#include <string.h>

#include <rdr/InStream.h>
#include <rdr/ZlibInStream.h>

#include <rfb/msgTypes.h>
#include <rfb/ApplePasteboard.h>
#include <rfb/qemuTypes.h>
#include <rfb/clipboardTypes.h>
#include <rfb/Exception.h>
#include <rfb/CMsgHandler.h>
#include <rfb/CMsgReader.h>
#include <rfb/PixelBuffer.h>
#include <rfb/ScreenSet.h>
#include <rfb/encodings.h>

static core::LogWriter vlog("CMsgReader");

static core::IntParameter maxCutText("MaxCutText",
                                     _("传入剪贴板更新的最大允许长度"),
                                     256*1024, 0, INT_MAX);

// 服务器桌面名的长度上限。
//
// 协议里 ServerInit 的 name-length 是裸 uint32（RFC 6143 §4.1），
// 服务器想发多大都行。但这只是一个给用户看的显示名，正常远小于 1KB。
// 不加限制的话，恶意/故障服务器发 0xFFFFFFFF 就能让我们分配 4GB：
//     std::vector<char> name(len + 1);
// len + 1 还会在 len == SIZE_MAX 时回绕成 0，后续 readBytes 越界写。
// 64KB 足够放下任何合理桌面名（UTF-8 两万多个汉字），超了直接断开。
static const uint32_t maxServerName = 64 * 1024;

  // 协议上这里允许任何 32 位长度，但服务端没理由一次发超过零点几秒
  // 的音频，而且我们得能缓冲下收到的一切。
static const uint32_t maxAudioData = 1024*1024;

using namespace rfb;

CMsgReader::CMsgReader(CMsgHandler* handler_, rdr::InStream* is_)
  : handler(handler_), is(is_),
    state(MSGSTATE_IDLE), cursorEncoding(-1)
{
}

CMsgReader::~CMsgReader()
{
}

bool CMsgReader::readServerInit()
{
  int width, height;
  uint32_t len;

  if (!is->hasData(2 + 2 + 16 + 4))
    return false;

  is->setRestorePoint();

  width = is->readU16();
  height = is->readU16();

  PixelFormat pf;
  pf.read(is);

  len = is->readU32();
  if (len > maxServerName) {
    // 先校验再分配：不能等 hasDataOrRestore 之后才检查，那时
    // 已经按 len 分配完缓冲区了。这里在读任何字节之前就拒掉。
    vlog.error(_("服务端桌面名过长（%u 字节，上限 %u）"),
               (unsigned)len, (unsigned)maxServerName);
    throw protocol_error(_("服务端桌面名过长"));
  }
  if (!is->hasDataOrRestore(len))
    return false;
  is->clearRestorePoint();
  std::vector<char> name(len + 1);
  is->readBytes((uint8_t*)name.data(), len);
  name[len] = '\0';

  if (core::isValidUTF8(name.data()))
    handler->serverInit(width, height, pf, name.data());
  else
    handler->serverInit(width, height, pf,
                        core::latin1ToUTF8(name.data()).c_str());

  return true;
}

bool CMsgReader::readQEMUServerMessage()
{
  uint8_t submessage;
  uint16_t operation;
  uint32_t length;

  if (!is->hasData(1 + 2))
    return false;

  is->setRestorePoint();

  submessage = is->readU8();
  operation = is->readU16();

  // 这里没有通用的长度字段，所以只要有不认识的东西，
  // 我们就没法找到下一条消息
  if (submessage != qemuAudio)
    throw protocol_error(core::format(_("未知的 QEMU 子消息 %d"),
                                      (int)submessage));

  switch (operation) {
  case msgFromQemuAudioBegin:
    is->clearRestorePoint();
    handler->audioBegin();
    return true;
  case msgFromQemuAudioEnd:
    is->clearRestorePoint();
    handler->audioEnd();
    return true;
  case msgFromQemuAudioData:
    break;
  default:
    throw protocol_error(core::format(_("未知的 QEMU 音频操作 %d"),
                                      (int)operation));
  }

  if (!is->hasDataOrRestore(4))
    return false;

  length = is->readU32();
  if (length > maxAudioData)
    throw protocol_error(_("音频数据过大"));

  if (!is->hasDataOrRestore(length))
    return false;

  is->clearRestorePoint();

  handler->audioData(is->getptr(length), length);
  is->setptr(length);

  return true;
}

bool CMsgReader::readMsg()
{
  if (state == MSGSTATE_IDLE) {
    if (!is->hasData(1))
      return false;

    currentMsgType = is->readU8();
    state = MSGSTATE_MESSAGE;
  }

  if (currentMsgType != msgTypeFramebufferUpdate) {
    bool ret;

    switch (currentMsgType) {
    case msgTypeSetColourMapEntries:
      ret = readSetColourMapEntries();
      break;
    case msgTypeBell:
      ret = readBell();
      break;
    case msgTypeServerCutText:
      ret = readServerCutText();
      break;
    case msgTypeFramebufferUpdate:
      ret = readFramebufferUpdate();
      break;
    case msgTypeServerFence:
      ret = readFence();
      break;
    case msgTypeEndOfContinuousUpdates:
      ret = readEndOfContinuousUpdates();
      break;
    case msgTypeQEMUServerMessage:
      ret = readQEMUServerMessage();
      break;
    case msgTypeAppleMiscStatus:
      ret = readAppleMiscStatus();
      break;
    case msgTypeApplePasteboard:
      ret = readApplePasteboard();
      break;
    default:
      /* 诊断：macOS 27 的 ScreenSharingSubscriber 可能发私有消息类型。
         先打出来看清是什么，再决定怎么处理（不能直接抛异常断连）。 */
      vlog.info("Unknown server message type %d", currentMsgType);
      throw protocol_error(
        core::format(_("Unknown message type %d"), currentMsgType));
    }

    if (ret)
      state = MSGSTATE_IDLE;

    return ret;
  } else {
    if (state == MSGSTATE_MESSAGE) {
      if (!readFramebufferUpdate())
        return false;

  // 空更新？
      if (nUpdateRectsLeft == 0) {
        state = MSGSTATE_IDLE;
        handler->framebufferUpdateEnd();
        return true;
      }

      state = MSGSTATE_RECT_HEADER;
    }

    if (state == MSGSTATE_RECT_HEADER) {
      if (!is->hasData(2 + 2 + 2 + 2 + 4))
        return false;

      int x = is->readU16();
      int y = is->readU16();
      int w = is->readU16();
      int h = is->readU16();

      dataRect.setXYWH(x, y, w, h);

      rectEncoding = is->readS32();

      state = MSGSTATE_RECT_DATA;
    }

    bool ret;

    switch (rectEncoding) {
    case pseudoEncodingLastRect:
      nUpdateRectsLeft = 1;     // this rectangle is the last one
      ret = true;
      break;
    case pseudoEncodingXCursor:
      ret = readSetXCursor(dataRect.width(), dataRect.height(), dataRect.tl);
      break;
    case pseudoEncodingCursor:
      ret = readSetCursor(dataRect.width(), dataRect.height(), dataRect.tl);
      break;
    case pseudoEncodingCursorWithAlpha:
      ret = readSetCursorWithAlpha(dataRect.width(), dataRect.height(), dataRect.tl);
      break;
    case pseudoEncodingVMwareCursor:
      ret = readSetVMwareCursor(dataRect.width(), dataRect.height(), dataRect.tl);
      break;
    case pseudoEncodingVMwareCursorPosition:
      handler->setCursorPos(dataRect.tl);
      ret = true;
      break;
    case pseudoEncodingDesktopName:
      ret = readSetDesktopName(dataRect.tl.x, dataRect.tl.y,
                               dataRect.width(), dataRect.height());
      break;
    case pseudoEncodingDesktopSize:
      handler->setDesktopSize(dataRect.width(), dataRect.height());
      ret = true;
      break;
    case pseudoEncodingExtendedDesktopSize:
      ret = readExtendedDesktopSize(dataRect.tl.x, dataRect.tl.y,
                                    dataRect.width(), dataRect.height());
      break;
    case pseudoEncodingLEDState:
      ret = readLEDState();
      break;
    case pseudoEncodingVMwareLEDState:
      ret = readVMwareLEDState();
      break;
    case pseudoEncodingQEMUKeyEvent:
      handler->supportsQEMUKeyEvent();
      ret = true;
      break;
    case pseudoEncodingQEMUAudio:
      handler->supportsQEMUAudio();
      ret = true;
      break;
    case pseudoEncodingExtendedMouseButtons:
      handler->supportsExtendedMouseButtons();
      ret = true;
      break;
    default:
      ret = readRect(dataRect, rectEncoding);
      break;
    };

    if (ret) {
      state = MSGSTATE_RECT_HEADER;
      nUpdateRectsLeft--;
      if (nUpdateRectsLeft == 0) {
        state = MSGSTATE_IDLE;
        handler->framebufferUpdateEnd();
      }
    }

    return ret;
  }
}

bool CMsgReader::readSetColourMapEntries()
{
  if (!is->hasData(1 + 2 + 2))
    return false;

  is->setRestorePoint();

  is->skip(1);
  int firstColour = is->readU16();
  int nColours = is->readU16();

  if (!is->hasDataOrRestore(nColours * 3 * 2))
    return false;
  is->clearRestorePoint();

  std::vector<uint16_t> rgbs(nColours * 3);
  for (size_t i = 0; i < rgbs.size(); i++)
    rgbs[i] = is->readU16();
  handler->setColourMapEntries(firstColour, nColours, rgbs.data());

  return true;
}

bool CMsgReader::readBell()
{
  handler->bell();
  return true;
}

bool CMsgReader::readServerCutText()
{
  if (!is->hasData(3 + 4))
    return false;

  is->setRestorePoint();

  is->skip(3);
  uint32_t len = is->readU32();

  /* 排查剪贴板不同步时看这条：区分「传统 ServerCutText」和
     「扩展消息」（长度最高位为 1 时是负值），并打出实际长度。 */
  vlog.debug("ServerCutText received: len=%u (%s)",
             len & 0x7fffffff, (len & 0x80000000) ? "extended" : "traditional");

  if (len & 0x80000000) {
    int32_t slen = len;
    slen = -slen;
    if (readExtendedClipboard(slen)) {
      is->clearRestorePoint();
      return true;
    } else {
      is->gotoRestorePoint();
      return false;
    }
  }

  if (!is->hasDataOrRestore(len))
    return false;
  is->clearRestorePoint();

  if (len > (size_t)maxCutText) {
    is->skip(len);
    vlog.error(_("剪贴板内容过大（%d 字节）"), len);
    return true;
  }

  std::vector<char> ca(len);
  is->readBytes((uint8_t*)ca.data(), len);

  /* 编码检测：标准 RFB 规定 ServerCutText 是 Latin-1，但部分服务器
     （Apple Remote Desktop / macOS 屏幕共享）直接发 UTF-8 字节。
     无脑按 Latin-1 解会把「中文」变成「ä¸­æ」这种乱码。
     检测：原始字节是合法 UTF-8 就按 UTF-8 用（大多数现代服务器，
     中文正确）；否则回退 Latin-1（严格遵循协议的老服务器）。
     纯 ASCII 两者等价，无副作用。 */
  std::string utf8;
  if (core::isValidUTF8(ca.data(), ca.size()))
    utf8.assign(ca.data(), ca.size());
  else
    utf8 = core::latin1ToUTF8(ca.data(), ca.size());
  std::string filtered(core::convertLF(utf8.data(), utf8.size()));

  handler->serverCutText(filtered.c_str());

  return true;
}

bool CMsgReader::readExtendedClipboard(int32_t len)
{
  uint32_t flags;
  uint32_t action;

  if (!is->hasData(len))
    return false;

  if (len < 4)
    throw protocol_error(_("无效的扩展剪贴板消息"));
  if (len > maxCutText) {
    vlog.error(_("剪贴板内容过大（%d 字节）"), len);
    is->skip(len);
    return true;
  }

  flags = is->readU32();
  action = flags & clipboardActionMask;

  if (action & clipboardCaps) {
    int i;
    size_t num;
    uint32_t lengths[16];

    num = 0;
    for (i = 0;i < 16;i++) {
      if (flags & (1 << i))
        num++;
    }

    if (len < (int32_t)(4 + 4*num))
      throw protocol_error(_("无效的扩展剪贴板消息"));

    num = 0;
    for (i = 0;i < 16;i++) {
      if (flags & (1 << i))
        lengths[num++] = is->readU32();
    }

    handler->clipboardCaps(flags, lengths);
  } else if (action == clipboardProvide) {
    rdr::ZlibInStream zis;

    int i;
    size_t num;
    size_t lengths[16];
    std::vector<uint8_t> storage[16];
    uint8_t* buffers[16];

    zis.setUnderlying(is, len - 4);

    num = 0;
    for (i = 0;i < 16;i++) {
      if (!(flags & 1 << i))
        continue;

      if (!zis.hasData(4))
        throw protocol_error(_("无效的扩展剪贴板消息"));

      lengths[num] = zis.readU32();

      if (lengths[num] > (size_t)maxCutText) {
        vlog.error(_("剪贴板内容过大（%d 字节）"),
                   (unsigned)lengths[num]);

        // 慢慢（安全地）把数据抽干
        while (lengths[num] > 0) {
          size_t chunk;

          if (!zis.hasData(1))
            throw protocol_error(
              _("无效的扩展剪贴板消息"));

          chunk = zis.avail();
          if (chunk > lengths[num])
            chunk = lengths[num];

          zis.skip(chunk);
          lengths[num] -= chunk;
        }

        flags &= ~(1 << i);

        continue;
      }

      if (!zis.hasData(lengths[num]))
        throw protocol_error(_("无效的扩展剪贴板消息"));

      storage[num].resize(lengths[num]);
      buffers[num] = storage[num].data();
      zis.readBytes(buffers[num], lengths[num]);
      num++;
    }

    zis.flushUnderlying();
    zis.setUnderlying(nullptr, 0);

    handler->clipboardProvide(flags, lengths, buffers);
  } else {
    switch (action) {
    case clipboardRequest:
      handler->clipboardRequest(flags);
      break;
    case clipboardPeek:
      handler->clipboardPeek();
      break;
    case clipboardNotify:
      handler->clipboardNotify(flags);
      break;
    default:
      throw protocol_error(_("无效的扩展剪贴板消息"));
    }
  }

  return true;
}

bool CMsgReader::readFence()
{
  uint32_t flags;
  uint8_t len;
  uint8_t data[64];

  if (!is->hasData(3 + 4 + 1))
    return false;

  is->setRestorePoint();

  is->skip(3);

  flags = is->readU32();

  len = is->readU8();

  if (!is->hasDataOrRestore(len))
    return false;
  is->clearRestorePoint();

  if (len > sizeof(data)) {
    vlog.error(_("忽略负载过大的 Fence"));
    is->skip(len);
    return true;
  }

  is->readBytes(data, len);

  handler->fence(flags, len, data);

  return true;
}

bool CMsgReader::readEndOfContinuousUpdates()
{
  handler->endOfContinuousUpdates();
  return true;
}

bool CMsgReader::readAppleMiscStatus()
{
  /* 实测 macOS 27.2.1 的完整 8 字节形态：
       [0x14][00 00 04][00 01 00 0c]
        type | len(u16@1..2) | body(4)
     读法：type 已被 readMsg 吃掉，这里读 3 字节 header（偏移1..3），
     len = header[1..2]，再读 len 字节 body；command 在 body[2..3]。 */
  /* 事务式读取：setRestorePoint 记住位置，hasDataOrRestore 在数据不足时
     自动回退到该位置并返回 false。缺这一步的话，分片到达时先读走的
     3 字节 header 会永久丢失，下次进入时把 body 当 header 读——整条流
     从此错位（活 6 审核发现）。 */
  is->setRestorePoint();

  if (!is->hasDataOrRestore(3))
    return false;

  uint8_t header[3];
  is->readBytes(header, 3);
  const int bodyLen = ((int)header[1] << 8) | header[2];

  if (bodyLen < 0) {
    /* 长度非法：先清掉 restore point 再退出，否则下一次调用会因
       「Nested use of input stream restore point」抛 logic_error。 */
    is->clearRestorePoint();
    throw protocol_error(_("Invalid Apple MiscStatus length"));
  }

  /* 注意：这里传的是「从当前位置起还需要的字节数」= bodyLen，
     **不是** 3+bodyLen。hasData() 在有 restorePoint 时会自己把
     已读的 3 字节加回去（内部 overrun(length + restoreDiff)），
     传 3+bodyLen 会算成需要 6+bodyLen → 数据永远"不够"，
     直接抛 end_of_stream（活 6 自测发现的实现 bug）。 */
  if (!is->hasDataOrRestore(bodyLen))
    return false;

  is->clearRestorePoint();

  std::vector<uint8_t> body(bodyLen);
  if (bodyLen > 0)
    is->readBytes(body.data(), bodyLen);

  const uint16_t command =
    applePasteboard::parseMiscStatusCommand(body.data(), bodyLen);

  vlog.debug("Apple MiscStatus: len=%d command=%u", bodyLen, (unsigned)command);
  handler->appleMiscStatus(command);
  return true;
}

bool CMsgReader::readApplePasteboard()
{
  /* Pasteboard(0x1f)：[type][pad3][rawLen@8][cmpLen@12][zlib...]
     type 已被吃掉，先读 15 字节补到 16 字节头的末尾，再读压缩段。 */
  /* 事务式读取（同 readAppleMiscStatus）：分片到达时必须回退，
     否则读走的 15 字节永久丢失，下次把压缩段当头部读 → 流错位。 */
  is->setRestorePoint();

  if (!is->hasDataOrRestore(15))
    return false;

  uint8_t header[15];
  is->readBytes(header, 15);

  /* 拼成完整 16 字节头交给解析器（绝对偏移口径：rawLen@8、cmpLen@12）。
     header[0..14] 对应绝对偏移 1..15。 */
  uint8_t full[16];
  full[0] = (uint8_t)msgTypeApplePasteboard;
  memcpy(full + 1, header, 15);

  const auto hdr = applePasteboard::parsePasteboardHeader(full, 16);
  if (!hdr.valid) {
    vlog.error("Apple Pasteboard 头非法（raw=%u cmp=%u），中止读取",
               hdr.rawLen, hdr.cmpLen);
    throw protocol_error(_("Invalid Apple Pasteboard header"));
  }

  /* 压缩段也必须够：不够就回退到消息起点，等下次数据到齐再读。 */
  /* 同 readAppleMiscStatus：传「从当前位置还需要的字节数」= cmpLen，
     不是 15+cmpLen（hasData 会自己把已读的 15 字节加回去）。 */
  if (!is->hasDataOrRestore((int)hdr.cmpLen))
    return false;

  is->clearRestorePoint();

  std::vector<uint8_t> compressed(hdr.cmpLen);
  if (hdr.cmpLen > 0)
    is->readBytes(compressed.data(), (int)hdr.cmpLen);

  /* 解压后交给 handler——只传未压缩的 flavour 包，压缩细节留在 reader 层。 */
  /* 严格按头里声明的 rawLen 限制解压输出：超过声明长度判失败，
     防止「头写 10 字节、实际解出 1 GB」的压缩膨胀（活 6 审核发现）。 */
  auto raw = applePasteboard::decompress(compressed.data(), (int)hdr.cmpLen,
                                         (int64_t)hdr.rawLen);
  /* 不变量（#68，可判定）：**rawLen==0 的空剪贴板是合法消息，不是解压失败**。
     Mac 对「剪贴板为空」回的就是一个压缩了 0 字节的最小 zlib 流——
     空内容经 sync flush 收尾正好 7 字节（78 9c 00 00 00 ff ff），
     实测日志 cmp=7 raw=0 与之吻合。decompress 对「合法的空」和
     「真失败」都返回空 vector，无法区分，所以在这里用头里的 rawLen
     区分：rawLen==0 → 空剪贴板，走正常通知路径；rawLen>0 但解压出空
     → 真失败，只记日志不断连（不变量 I2）。 */
  if (raw.empty() && hdr.rawLen > 0) {
    vlog.error("Apple Pasteboard 解压失败（cmp=%u raw=%u）",
               hdr.cmpLen, hdr.rawLen);
    return true;   /* 不抛：解压失败不该断连（不变量 I2） */
  }
  if (hdr.rawLen == 0)
    vlog.debug("Apple Pasteboard: 空剪贴板（rawLen=0，合法）");

  vlog.debug("Apple Pasteboard: raw=%u cmp=%u 解压后=%u",
             hdr.rawLen, hdr.cmpLen, (unsigned)raw.size());
  // 不变量：完整头第 2 号字节最低位为 1 时，格式列表绝不作为正文上报。
  if (full[2] & 1)
    handler->applePasteboardFormats(raw.data(), (int)raw.size());
  else
    handler->applePasteboard(raw.data(), (int)raw.size());
  return true;
}

bool CMsgReader::readFramebufferUpdate()
{
  if (!is->hasData(1 + 2))
    return false;

  is->skip(1);
  nUpdateRectsLeft = is->readU16();
  handler->framebufferUpdateStart();

  return true;
}

bool CMsgReader::readRect(const core::Rect& r, int encoding)
{
  if ((r.br.x > handler->server.width()) ||
      (r.br.y > handler->server.height())) {
    vlog.error(
      _("收到无效的矩形：%dx%d 位于 %d,%d，超出 %dx%d"),
      r.width(), r.height(), r.tl.x, r.tl.y,
      handler->server.width(), handler->server.height());
    throw protocol_error(_("收到无效的矩形"));
  }

  if (r.is_empty())
    vlog.error(_("收到空矩形"));

  return handler->dataRect(r, encoding);
}

bool CMsgReader::readSetXCursor(int width, int height,
                                const core::Point& hotspot)
{
  if (width > maxCursorSize || height > maxCursorSize)
    throw protocol_error(_("收到的光标过大"));

  std::vector<uint8_t> rgba(static_cast<size_t>(width)*height*4);

  if (width * height > 0) {
    uint8_t pr, pg, pb;
    uint8_t sr, sg, sb;
    int data_len = ((width+7)/8) * height;
    int mask_len = ((width+7)/8) * height;
    std::vector<uint8_t> data(data_len);
    std::vector<uint8_t> mask(mask_len);

    int x, y;
    uint8_t* out;

    if (!is->hasData(3 + 3 + data_len + mask_len))
      return false;

    pr = is->readU8();
    pg = is->readU8();
    pb = is->readU8();

    sr = is->readU8();
    sg = is->readU8();
    sb = is->readU8();

    is->readBytes(data.data(), data.size());
    is->readBytes(mask.data(), mask.size());

    int maskBytesPerRow = (width+7)/8;
    out = rgba.data();
    for (y = 0;y < height;y++) {
      for (x = 0;x < width;x++) {
        int byte = y * maskBytesPerRow + x / 8;
        int bit = 7 - x % 8;

        if (data[byte] & (1 << bit)) {
          out[0] = pr;
          out[1] = pg;
          out[2] = pb;
        } else {
          out[0] = sr;
          out[1] = sg;
          out[2] = sb;
        }

        if (mask[byte] & (1 << bit))
          out[3] = 255;
        else
          out[3] = 0;

        out += 4;
      }
    }
  }

  handler->setCursor(width, height, hotspot, rgba.data());

  return true;
}

bool CMsgReader::readSetCursor(int width, int height,
                               const core::Point& hotspot)
{
  if (width > maxCursorSize || height > maxCursorSize)
    throw protocol_error(_("收到的光标过大"));

  int data_len = width * height * (handler->server.pf().bpp/8);
  int mask_len = ((width+7)/8) * height;
  std::vector<uint8_t> data(data_len);
  std::vector<uint8_t> mask(mask_len);

  int x, y;
  std::vector<uint8_t> rgba(static_cast<size_t>(width)*height*4);
  uint8_t* in;
  uint8_t* out;

  if (!is->hasData(data_len + mask_len))
    return false;

  is->readBytes(data.data(), data.size());
  is->readBytes(mask.data(), mask.size());

  int maskBytesPerRow = (width+7)/8;
  in = data.data();
  out = rgba.data();
  for (y = 0;y < height;y++) {
    for (x = 0;x < width;x++) {
      int byte = y * maskBytesPerRow + x / 8;
      int bit = 7 - x % 8;

      handler->server.pf().rgbFromBuffer(out, in, 1);

      if (mask[byte] & (1 << bit))
        out[3] = 255;
      else
        out[3] = 0;

      in += handler->server.pf().bpp/8;
      out += 4;
    }
  }

  handler->setCursor(width, height, hotspot, rgba.data());

  return true;
}

bool CMsgReader::readSetCursorWithAlpha(int width, int height,
                                        const core::Point& hotspot)
{
  if (width > maxCursorSize || height > maxCursorSize)
    throw protocol_error(_("收到的光标过大"));

  const PixelFormat rgbaPF(32, 32, false, true, 255, 255, 255, 16, 8, 0);
  ManagedPixelBuffer pb(rgbaPF, width, height);

  bool ret;

  uint8_t* buf;
  int stride;

    // 不能用恢复点，因为解码器多半也想用，所以得自己记着
    // 读到的编码

  if (cursorEncoding == -1) {
    if (!is->hasData(4))
      return false;

    cursorEncoding = is->readS32();
  }

  ret = handler->readAndDecodeRect(pb.getRect(), cursorEncoding,
                                   rgbaPF, &pb);
  if (!ret)
    return false;

  cursorEncoding = -1;

    // 网络上的数据是预乘 alpha 的，但我们存的是非预乘的
  buf = pb.getBufferRW(pb.getRect(), &stride);
  assert(stride == width);

  for (int i = 0;i < pb.area();i++) {
    uint8_t alpha;

    alpha = buf[3];
    if (alpha == 0)
      alpha = 1; // Avoid division by zero

    buf[0] = (unsigned)buf[0] * 255/alpha;
    buf[1] = (unsigned)buf[1] * 255/alpha;
    buf[2] = (unsigned)buf[2] * 255/alpha;

    buf += 4;
  }

  pb.commitBufferRW(pb.getRect());

  handler->setCursor(width, height, hotspot,
                     pb.getBuffer(pb.getRect(), &stride));

  return true;
}

bool CMsgReader::readSetVMwareCursor(int width, int height,
                                     const core::Point& hotspot)
{
  if (width > maxCursorSize || height > maxCursorSize)
    throw protocol_error(_("收到的光标过大"));

  uint8_t type;

  if (!is->hasData(1 + 1))
    return false;

  is->setRestorePoint();

  type = is->readU8();
  is->skip(1);

  if (type == 0) {
    int len = width * height * (handler->server.pf().bpp/8);
    std::vector<uint8_t> andMask(len);
    std::vector<uint8_t> xorMask(len);

    std::vector<uint8_t> data(static_cast<size_t>(width)*height*4);

    uint8_t* andIn;
    uint8_t* xorIn;
    uint8_t* out;
    int Bpp;

    if (!is->hasDataOrRestore(len + len))
      return false;
    is->clearRestorePoint();

    is->readBytes(andMask.data(), andMask.size());
    is->readBytes(xorMask.data(), xorMask.size());

    andIn = andMask.data();
    xorIn = xorMask.data();
    out = data.data();
    Bpp = handler->server.pf().bpp/8;
    for (int y = 0;y < height;y++) {
      for (int x = 0;x < width;x++) {
        Pixel andPixel, xorPixel;

        andPixel = handler->server.pf().pixelFromBuffer(andIn);
        xorPixel = handler->server.pf().pixelFromBuffer(xorIn);
        andIn += Bpp;
        xorIn += Bpp;

        if (andPixel == 0) {
          uint8_t r, g, b;

      // 不透明像素

          handler->server.pf().rgbFromPixel(xorPixel, &r, &g, &b);
          *out++ = r;
          *out++ = g;
          *out++ = b;
          *out++ = 0xff;
        } else if (xorPixel == 0) {
      // 全透明像素
          *out++ = 0;
          *out++ = 0;
          *out++ = 0;
          *out++ = 0;
        } else if (andPixel == xorPixel) {
      // 反色像素

      // 这个我们真不支持，直接涂黑
      // FIXME: 像 WinVNC 那样画个轮廓？
          *out++ = 0;
          *out++ = 0;
          *out++ = 0;
          *out++ = 0xff;
        } else {
      // 半透明/反色像素

      // 这个我们**真的**处理不了，直接涂黑
          *out++ = 0;
          *out++ = 0;
          *out++ = 0;
          *out++ = 0xff;
        }
      }
    }

    handler->setCursor(width, height, hotspot, data.data());
  } else if (type == 1) {
    std::vector<uint8_t> data(static_cast<size_t>(width)*height*4);

    if (!is->hasDataOrRestore(static_cast<size_t>(width)*height*4))
      return false;
    is->clearRestorePoint();

    // FIXME: alpha 是预乘的吗？
    is->readBytes(data.data(), data.size());

    handler->setCursor(width, height, hotspot, data.data());
  } else {
    throw protocol_error(_("未知的光标类型"));
  }

  return true;
}

bool CMsgReader::readSetDesktopName(int x, int y, int w, int h)
{
  uint32_t len;

  if (!is->hasData(4))
    return false;

  is->setRestorePoint();

  len = is->readU32();

  if (!is->hasDataOrRestore(len))
    return false;
  is->clearRestorePoint();

  std::vector<char> name(len + 1);
  is->readBytes((uint8_t*)name.data(), len);
  name[len] = '\0';

  if (x || y || w || h) {
    vlog.error(_("收到无效的桌面名称"));
    return true;
  }

  if (!core::isValidUTF8(name.data())) {
    vlog.error(_("收到无效的桌面名称"));
    return true;
  }

  handler->setName(name.data());

  return true;
}

bool CMsgReader::readExtendedDesktopSize(int x, int y, int w, int h)
{
  unsigned int screens, i;
  uint32_t id, flags;
  int sx, sy, sw, sh;
  ScreenSet layout;

  if (!is->hasData(1 + 3))
    return false;

  is->setRestorePoint();

  screens = is->readU8();
  is->skip(3);

  if (!is->hasDataOrRestore(16 * screens))
    return false;
  is->clearRestorePoint();

  for (i = 0;i < screens;i++) {
    id = is->readU32();
    sx = is->readU16();
    sy = is->readU16();
    sw = is->readU16();
    sh = is->readU16();
    flags = is->readU32();

    layout.add_screen(Screen(id, sx, sy, sw, sh, flags));
  }

  handler->setExtendedDesktopSize(x, y, w, h, layout);

  return true;
}

bool CMsgReader::readLEDState()
{
  uint8_t ledState;

  if (!is->hasData(1))
    return false;

  ledState = is->readU8();

  handler->setLEDState(ledState);

  return true;
}

bool CMsgReader::readVMwareLEDState()
{
  uint32_t ledState;

  if (!is->hasData(4))
    return false;

  ledState = is->readU32();

  // 运气不错，这个扩展用的位定义是一样的，不用转换

  handler->setLEDState(ledState);

  return true;
}
