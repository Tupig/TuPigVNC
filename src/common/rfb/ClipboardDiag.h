/* Copyright 2025 TuPigVNC contributors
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

#ifndef RFB_CLIPBOARD_DIAG_H
#define RFB_CLIPBOARD_DIAG_H

#include <stdint.h>
#include <stdio.h>

#include <string>
#include <vector>

namespace rfb {

  /*
   * 剪贴板能力诊断（交付表「macOS 剪贴板不通」）。
   *
   * 背景：宿主日志显示 macOS 屏幕共享**一个剪贴板消息都不发**，
   * 而现有日志只记「收到了什么」不记「什么没收到」——排查时无法区分
   * 「服务器没发」和「我们没打日志」，根因只能靠猜。
   *
   * 这里把诊断**格式化成日志行**，重点在**否定性证据**：
   *   · 服务器通告了扩展能力 -> 记 flags 原值
   *   · 没通告 -> 明确写「未收到 ClipboardCaps」
   *   · 什么都没收到 -> 额外打一条「本会话一个剪贴板消息都没收到」
   *     并提示检查服务器是否开启了剪贴板同步
   *
   * **为什么是 header-only 的纯函数**：
   *   · 它没有任何副作用（只拼字符串），放头文件里内联最直接；
   *   · `CConnection` 编在 `rfbclient` 库里，而 `rfbclient` 依赖
   *     nettle/gmp（RSA 认证）——测试若链它得拖进一大串加密库。
   *     纯格式化逻辑不该背这个包袱。
   *   · 生产入口 `CConnection::diagLogClipboardCapabilities()` 调的
   *     就是这个函数，所以测它 = 测生产逻辑，不是抄本。
   */

  /* 诊断快照（纯数据）。 */
  struct ClipboardDiag
  {
    /* 服务器有没有通告扩展剪贴板能力（ClipboardCaps 伪编码）。 */
    bool capsReceived;
    /* 通告的 clipboardFlags 原值（capsReceived 为 false 时无意义）。 */
    uint32_t capsFlags;
    /* 各类剪贴板消息收到的条数。 */
    unsigned serverCutTextCount;
    unsigned notifyCount;
    unsigned provideCount;
  };

  /*
   * 把诊断快照格式化成若干行日志文本。
   *
   * `when` 说明是哪个时机打的（「首次画面更新后」/「连接断开时」），
   * 会原样出现在每一行——同一会话会打多次，不标时机就分不清是哪一次。
   */
  inline std::vector<std::string>
  formatClipboardCapabilities(const ClipboardDiag& d, const char* when)
  {
    std::vector<std::string> lines;
    char buf[512];

    if (d.capsReceived) {
      snprintf(buf, sizeof(buf),
               "剪贴板诊断[%s]: 服务器通告了扩展剪贴板能力 flags=0x%08x",
               when, d.capsFlags);
      lines.push_back(buf);
    } else {
      snprintf(buf, sizeof(buf),
               "剪贴板诊断[%s]: **截至本次检查未收到** ClipboardCaps"
               "（服务器可能不支持扩展剪贴板；若它稍后才通告，本条结论需重看）",
               when);
      lines.push_back(buf);
    }

    snprintf(buf, sizeof(buf),
             "剪贴板诊断[%s]: ServerCutText=%u, clipboardNotify=%u, "
             "clipboardProvide=%u",
             when, d.serverCutTextCount, d.notifyCount, d.provideCount);
    lines.push_back(buf);

    if (!d.capsReceived && d.serverCutTextCount == 0 && d.notifyCount == 0 &&
        d.provideCount == 0) {
      /* 截至本时刻一个剪贴板消息都没收到——这是「远端→本机不通」最直接的
         证据。**只陈述观察，不下定论**：服务器可能在稍后才发，也可能压根
         没开剪贴板同步；「不会有数据」是推断不是事实，不能这样写。 */
      snprintf(buf, sizeof(buf),
               "剪贴板诊断[%s]: 截至本次检查**一个剪贴板消息都没收到**——"
               "远端→本机方向尚未收到数据。请检查服务器是否开启了剪贴板同步。",
               when);
      lines.push_back(buf);
    }

    return lines;
  }

} // namespace rfb

#endif // RFB_CLIPBOARD_DIAG_H
