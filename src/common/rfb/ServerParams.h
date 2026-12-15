/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2014-2019 Pierre Ossman for Cendio AB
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
// ServerParams - 描述远端服务端当前状态的结构体
//

#ifndef __RFB_SERVERPARAMS_H__
#define __RFB_SERVERPARAMS_H__

#include <string>

namespace rfb {

  class Cursor;
  class PixelFormat;
  struct ScreenSet;

  class ServerParams {
  public:
    ServerParams();
    ~ServerParams();

    int majorVersion;
    int minorVersion;

    void setVersion(int major, int minor) {
      majorVersion = major; minorVersion = minor;
    }
    bool isVersion(int major, int minor) const {
      return majorVersion == major && minorVersion == minor;
    }
    bool beforeVersion(int major, int minor) const {
      return (majorVersion < major ||
              (majorVersion == major && minorVersion < minor));
    }
    bool afterVersion(int major, int minor) const {
      return !beforeVersion(major,minor+1);
    }

    int width() const { return width_; }
    int height() const { return height_; }
    const ScreenSet& screenLayout() const { return *screenLayout_; }
    void setDimensions(int width, int height);
    void setDimensions(int width, int height, const ScreenSet& layout);

    const PixelFormat& pf() const { return *pf_; }
    void setPF(const PixelFormat& pf);

    const char* name() const { return name_.c_str(); }
    void setName(const char* name);

    const Cursor& cursor() const { return *cursor_; }
    void setCursor(const Cursor& cursor);

    unsigned int ledState() { return ledState_; }
    void setLEDState(unsigned int state);

    uint32_t clipboardFlags() const { return clipFlags; }
    uint32_t clipboardSize(unsigned int format) const;
    void setClipboardCaps(uint32_t flags, const uint32_t* lengths);

    bool supportsQEMUKeyEvent;
    bool supportsQEMUAudio;
    bool supportsSetDesktopSize;
    bool supportsFence;
    bool supportsContinuousUpdates;
    bool supportsExtendedMouseButtons;

    /// 是否 Apple Screen Sharing 私有协议对端。
    ///
    /// 启发式判定：服务端提供的安全类型列表含 31~36。当前仓库未定义
    /// 这些编号，但这不足以证明它们在其他实现中专属 Apple；存在误判风险。
    /// 30 是本仓库的 secTypeDH，因此不能单凭 30 判定 Apple。
    ///
    /// **不能用 RFB 版本号判定**：Apple 给的是 `RFB 003.889`，但
    /// CConnection::readProtocolVersion 的归一化会把 889 覆盖成 3.8
    /// （afterVersion(3,8) 命中），判定永远读不到原始值。
    bool applePeer;

    bool isApplePeer() const { return applePeer; }
    void setApplePeer(bool v) { applePeer = v; }

  private:

    int width_;
    int height_;
    ScreenSet* screenLayout_;

    PixelFormat* pf_;
    std::string name_;
    Cursor* cursor_;
    unsigned int ledState_;
    uint32_t clipFlags;
    uint32_t clipSizes[16];
  };
}
#endif
