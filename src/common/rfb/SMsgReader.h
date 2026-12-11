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
//
// SMsgReader——服务端读 RFB 消息（也就是客户端发给服务端的消息）
// 用的类。
//

#ifndef __RFB_SMSGREADER_H__
#define __RFB_SMSGREADER_H__

namespace rdr { class InStream; }

namespace rfb {
  class SMsgHandler;

  class SMsgReader {
  public:
    SMsgReader(SMsgHandler* handler, rdr::InStream* is);
    virtual ~SMsgReader();

    bool readClientInit();

    // readMsg() 读一条消息，按需调对应的处理函数。
    bool readMsg();

    rdr::InStream* getInStream() { return is; }

  protected:
    bool readSetPixelFormat();
    bool readSetEncodings();
    bool readSetDesktopSize();

    bool readFramebufferUpdateRequest();
    bool readEnableContinuousUpdates();

    bool readFence();

    bool readKeyEvent();
    bool readPointerEvent();
    bool readClientCutText();
    bool readExtendedClipboard(int32_t len);

    bool readQEMUMessage();
    bool readQEMUKeyEvent();

  private:
    SMsgHandler* handler;
    rdr::InStream* is;

    enum stateEnum {
      MSGSTATE_IDLE,
      MSGSTATE_MESSAGE,
    };

    stateEnum state;

    uint8_t currentMsgType;
  };
}
#endif
