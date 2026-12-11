/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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

// -=- ServerCore.cxx

// 这个头文件定义 Server 接口，ServerMT 和 ServerST 都从它派生。

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <string.h>

#include <core/i18n.h>

#include <rfb/ServerCore.h>

core::IntParameter rfb::Server::idleTimeout
("IdleTimeout",
 _("空闲 VNC 连接被断开前的秒数（零表示无超时）"),
 0, 0, INT_MAX);
core::IntParameter rfb::Server::maxDisconnectionTime
("MaxDisconnectionTime",
 _("无客户端连接超过指定秒数后终止（零表示无超时）"),
 0, 0, INT_MAX);
core::IntParameter rfb::Server::maxConnectionTime
("MaxConnectionTime",
 _("客户端连接超过指定秒数后终止（零表示无超时）"),
 0, 0, INT_MAX);
core::IntParameter rfb::Server::maxIdleTime
("MaxIdleTime",
 _("用户无操作超过指定秒数后终止（零表示无超时）"),
 0, 0, INT_MAX);
core::IntParameter rfb::Server::compareFB
("CompareFB",
 _("对帧缓冲执行像素比较以减少不必要的更新（0：从不，1：始终，2：自动）"),
 2, 0, 2);
core::IntParameter rfb::Server::frameRate
("FrameRate",
 _("每秒发送给每个客户端的最大更新数"),
 60, 0, INT_MAX);
core::BoolParameter rfb::Server::protocol3_3
("Protocol3.3",
 _("始终使用协议版本 3.3，以兼容行为不良的客户端"),
 false);
core::BoolParameter rfb::Server::alwaysShared
("AlwaysShared",
 _("始终将传入连接视为共享，无论客户端指定的设置如何"),
 false);
core::BoolParameter rfb::Server::neverShared
("NeverShared",
 _("绝不将传入连接视为共享，无论客户端指定的设置如何"),
 false);
core::BoolParameter rfb::Server::disconnectClients
("DisconnectClients",
 _("如果传入连接不是共享的，则断开现有客户端"),
 true);
core::BoolParameter rfb::Server::acceptKeyEvents
("AcceptKeyEvents",
 _("接受来自客户端的按键事件"),
 true);
core::BoolParameter rfb::Server::acceptPointerEvents
("AcceptPointerEvents",
 _("接受来自客户端的指针事件"),
 true);
core::BoolParameter rfb::Server::acceptCutText
("AcceptCutText",
 _("接受来自客户端的剪贴板更改"),
 true);
core::BoolParameter rfb::Server::sendCutText
("SendCutText",
 _("将剪贴板更改发送给客户端"),
 true);
core::BoolParameter rfb::Server::acceptSetDesktopSize
("AcceptSetDesktopSize",
 _("接受来自客户端的会话大小更改"),
 true);
core::BoolParameter rfb::Server::queryConnect
("QueryConnect",
 _("提示本地用户接受或拒绝传入连接"),
 false);
