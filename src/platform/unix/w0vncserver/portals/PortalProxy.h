/* Copyright 2025 Adam Halim for Cendio AB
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

#ifndef __PORTAL_PROXY_H__
#define __PORTAL_PROXY_H__

#include <stdint.h>

#include <functional>
#include <string>
#include <vector>
#include <list>

#include <gio/gio.h>

class PortalProxy {
public:
  PortalProxy(const char* name, const char* objectPath,
              const char* interfaceName);
  ~PortalProxy();

  // 通过代理调用 DBUS 方法。收到响应信号时会
  // 调用 signalCallback()。必须设置
  // requestHandleToken 来关联响应信号。
  // 不期望响应时信号回调可以设成 nullptr。
  // 调用失败会抛异常
  void call(const char* method, GVariant* parameters,
            const char* requestHandleToken = nullptr,
            std::function<void(GVariant* parameters)>
              signalCallback = nullptr,
            GDBusCallFlags flags = G_DBUS_CALL_FLAGS_NONE);
  // 订阅一个 DBUS 信号。信号一发出就
  // 跑 signalCallback()
  void subscribe(const char* member,
                 std::function<void(GVariant* parameters)>
                   signalCallback);
  // 取消订阅 DBUS 信号
  void unsubscribe(uint32_t signalId);

  // 生成一个唯一的请求令牌
  static std::string newToken();
  // 生成一个带唯一令牌的句柄
  static std::string newHandle();

  // 检查接口是否可用
  static bool interfacesAvailable(std::vector<std::string> interfaces);

  GDBusProxy* getProxy() const { return proxy; }

private:
  // 由令牌生成请求句柄。
  std::string newRequestHandle(std::string token);

private:
  GDBusConnection* connection;
  GDBusProxy* proxy;
  std::list<uint32_t> pendingCalls;
  std::list<uint32_t> subscribedSignals;
};

#endif // __PORTAL_PROXY_H__
