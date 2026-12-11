/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011-2019 Pierre Ossman for Cendio AB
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
// SConnection——服务端侧代表「到客户端的连接」的类。派生类按需要
// 覆写相应方法。
//

#ifndef __RFB_SCONNECTION_H__
#define __RFB_SCONNECTION_H__

#include <string>

#include <core/Timer.h>

#include <rfb/AccessRights.h>
#include <rfb/SMsgHandler.h>
#include <rfb/SecurityServer.h>

namespace rdr {
  class InStream;
  class OutStream;
}

namespace network {
  class Socket;
}

namespace rfb {

  class SMsgReader;
  class SMsgWriter;
  class SSecurity;

  class SConnection : public SMsgHandler {
  public:

    SConnection(network::Socket* s, AccessRights accessRights);
    virtual ~SConnection();

    // 初始化连接用的方法

    // setStreams() 设置这个连接要用的流。默认用套接字的输入输出流。
    // SSecurity 对象可能再调一次 setStreams()，换成另一套流来跑 RFB
    // 协议（也就是加密/解密流）。流的所有权仍在调用方手里
    // （即 SConnection 不会删它们）。
    void setStreams(rdr::InStream* is, rdr::OutStream* os);

    // 流和安全类型都设好之后，应该调一次 initialiseProtocol()。
    // 之后只要 InStream 上有数据可读，就该调 processMsg()。
    void initialiseProtocol();

    // 只要 CConnection 当前的 InStream 上有数据可读，就该调
    // processMsg()。它最多处理一条 RFB 消息就返回。如果数据不够，
    // 它会返回 false，等有更多数据时再调一次。
    bool processMsg();

    // 调 approveConnection() 来表示接受还是拒绝这个连接。accept 为
    // false 时，reason 字符串给出拒绝原因。它既可以直接在
    // queryConnection() 里调，也可以等 queryConnection() 返回之后再调。
    // 只有在 RFBSTATE_QUERYING 状态下才能调。被拒绝时会抛
    // auth_error，所以调用方必须妥善处理。
    void approveConnection(bool accept, const char* reason=nullptr);

    // 桌面初始化完成、可以接待客户端时调 desktopReady()。
    virtual void desktopReady();


    // 关闭连接用的方法

    // close() 关掉到客户端的连接，然后等服务端把 SConnection 对象
    // 清理掉
    virtual void close(const char* reason);

    // requestClipboard() 会向客户端发请求，要它把剪贴板数据传过来。
    // 数据准备好后会回调 handleClipboardData()。
    void requestClipboard();

    // announceClipboard() 把服务端剪贴板的变化告诉客户端。客户端之后
    // 可能通过 handleClipboardRequest() 来要剪贴板数据。
    void announceClipboard(bool available);

    // sendClipboardData() 把剪贴板数据传给客户端。客户端通过
    // handleClipboardRequest() 来要剪贴板时，就该调它。
    void sendClipboardData(const char* data);

    // getAccessRights() 返回 SConnection 对服务端的访问权限。
    AccessRights getAccessRights() { return accessRights; }

    // setAccessRights() 让安全包能限制 SConnection 对服务端的访问权限。
    // 访问权限具体怎么解释，由派生类决定。
    virtual void setAccessRights(AccessRights ar);
    virtual bool accessCheck(AccessRights ar) const;

    // 客户端认证成功时，authenticated() 返回 true。
    bool authenticated() { return (state_ == RFBSTATE_INITIALISATION ||
                                   state_ == RFBSTATE_CLIENT_READY ||
                                   state_ == RFBSTATE_NORMAL); }

    // getUserName() 取正在尝试认证的用户名。这块存储归 SConnection
    // 对象所有，需要的话得自己拷一份。
    virtual const char* getUserName() const;

    network::Socket* getSock() { return sock; }

    const char* getPeerEndpoint() const {return peerEndpoint.c_str();}

    rdr::InStream* getInStream() { return is; }
    rdr::OutStream* getOutStream() { return os; }

    enum stateEnum {
      RFBSTATE_UNINITIALISED,
      RFBSTATE_PROTOCOL_VERSION,
      RFBSTATE_SECURITY_TYPE,
      RFBSTATE_SECURITY,
      RFBSTATE_SECURITY_FAILURE,
      RFBSTATE_QUERYING,
      RFBSTATE_INITIALISATION,
      RFBSTATE_CLIENT_READY,
      RFBSTATE_NORMAL,
      RFBSTATE_CLOSING,
      RFBSTATE_INVALID
    };

    stateEnum state() { return state_; }

    int32_t getPreferredEncoding() { return preferredEncoding; }

  protected:

    // 从 SMsgHandler 覆写的方法

    void clientInit(bool shared) override;

    void setEncodings(int nEncodings, const int32_t* encodings) override;

    void clientCutText(const char* str) override;

    void clipboardCaps(uint32_t flags,
                       const uint32_t* lengths) override;
    void clipboardRequest(uint32_t flags) override;
    void clipboardPeek() override;
    void clipboardNotify(uint32_t flags) override;
    void clipboardProvide(uint32_t flags, const size_t* lengths,
                          const uint8_t* const* data) override;

    // 派生类要覆写的方法

    // cp.supportsLocalCursor 一变就调 supportsLocalCursor()。目前是收到
    // setEncodings 消息时变，将来也可能有专门的消息触发。
    virtual void supportsLocalCursor();

    // 第一次发现客户端支持 fence 时调 supportsFence()。这时应该发一条
    // fence 消息，告诉客户端服务端支持。
    virtual void supportsFence();

    // 第一次发现客户端想要「持续更新」扩展时调
    // supportsContinuousUpdates()。这时如果支持，应该回一条
    // EndOfContinuousUpdates 消息给客户端。
    virtual void supportsContinuousUpdates();

    // 第一次发现客户端支持 LED 状态扩展时调 supportsLEDState()。这时
    // 应该回一条 LEDState 消息，把服务端当前状态告诉它。
    virtual void supportsLEDState();

    // 认证成功时调 authSuccess()。
    virtual void authSuccess();

    // queryConnection() 在认证成功之后、通知客户端之前调用。可以覆写它
    // 来问本机用户要不要接受这个进来的连接。连接必须通过调
    // approveConnection() 来接受或拒绝，直接在函数里调或者之后再调都行。
    virtual void queryConnection();

    // 客户端初始化全部完成时调 clientReady()。如果桌面需要更多时间
    // 准备（也就是提供帧缓冲和名字），可以覆写它。桌面就绪后，派生类
    // 必须继续调 SConnection::desktopReady()。
    virtual void clientReady(bool shared);

    // 收到 SetPixelFormat 消息时调 setPixelFormat()。派生类必须继续调
    // SConnection::setPixelFormat()。
    void setPixelFormat(const PixelFormat& pf) override;

    // 收到 FramebufferUpdateRequest 消息时调 framebufferUpdateRequest()。
    // 派生类必须继续调 SConnection::framebufferUpdateRequest()。
    void framebufferUpdateRequest(const core::Rect& r, bool incremental) override;

    // 收到 fence 请求或响应时调 fence()。默认实现是直接回请求（声明
    // 不支持任何同步），并把响应丢掉。想要更完整的实现就覆写它。
    void fence(uint32_t flags, unsigned len, const uint8_t data[]) override;

    // 客户端想开、关持续更新，或者想改活动区域时调
    // enableContinuousUpdates()。
    void enableContinuousUpdates(bool enable,
                                 int x, int y, int w, int h) override;

    // 客户端要求服务端把剪贴板数据发过去时调 handleClipboardRequest()。
    // 只有服务端先通过 announceClipboard() 报告过剪贴板变化，才会调它。
    // via announceClipboard().
    virtual void handleClipboardRequest();

    // handleClipboardAnnounce() 表示客户端那边的剪贴板变了。要拿实际
    // 数据就调 requestClipboard()。
    virtual void handleClipboardAnnounce(bool available);

    // 客户端因为之前调过 requestClipboard() 而把剪贴板数据发过来时，
    // 调 handleClipboardData()。注意：如果客户端收到请求时剪贴板数据
    // 已经没了，这个函数可能永远不会被调。
    virtual void handleClipboardData(const char* data);

  protected:
    // failConnection() 往日志里打一条消息，给客户端发一条连接失败消息
    // （发得出去的话），然后抛异常
    void failConnection(const char* message);
    void failConnection(const std::string& message);

    SMsgReader* reader() { return reader_; }
    SMsgWriter* writer() { return writer_; }

    // FIXME: EncodeManager 会直接低层访问 SMsgWriter
    friend class EncodeManager;

    void setState(stateEnum s) { state_ = s; }

  private:
    void cleanup();
    void writeFakeColourMap(void);

    bool readyForSetColourMapEntries;

    bool processVersionMsg();
    bool processSecurityTypeMsg();
    void processSecurityType(int secType);
    bool processSecurityMsg();
    bool processSecurityFailure();
    bool processInitMsg();

    void handleSocketTimeout(core::Timer* t);
    void handleAuthFailureTimeout(core::Timer* t);

    int defaultMajorVersion, defaultMinorVersion;

    network::Socket* sock;
    core::MethodTimer<SConnection> socketTimer;
    std::string peerEndpoint;

    rdr::InStream* is;
    rdr::OutStream* os;

    SMsgReader* reader_;
    SMsgWriter* writer_;

    SecurityServer security;
    SSecurity* ssecurity;

    core::MethodTimer<SConnection> authFailureTimer;
    std::string authFailureMsg;

    stateEnum state_;
    int32_t preferredEncoding;
    AccessRights accessRights;
    std::string userName;

    std::string clientClipboard;
    bool hasRemoteClipboard;
    bool hasLocalClipboard;
    bool unsolicitedClipboardAttempt;
  };
}
#endif
