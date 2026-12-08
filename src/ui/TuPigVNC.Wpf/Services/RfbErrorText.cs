using System;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 把服务器通过 RFB 协议返回的英文错误原因翻译成中文。
///
/// 这些字符串来自远程服务器（<c>CConnection::processSecurityReasonMsg</c> 里
/// <c>throw auth_error(reason.data())</c>，以及 <c>SConnection</c> 的断连原因），
/// 是 **服务器端**写死的英文原文，不是本地资源。普通用户看不懂，
/// 整个中文界面里突然蹦一句英文也显得很突兀，所以在展示层统一兜底翻译。
///
/// 设计约束：
/// <list type="bullet">
///   <item>认不出来的原文**原样返回**，绝不吞信息——未知错误留给排查用。</item>
///   <item>只做展示层翻译，不改协议、不改 native 核心。</item>
///   <item>匹配用不区分大小写：不同服务器大小写习惯不一。</item>
/// </list>
/// </summary>
internal static class RfbErrorText
{
    /// <summary>
    /// 把服务器返回的错误原文翻成中文。空串给通用兜底，未知原文原样返回。
    /// </summary>
    public static string Localize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "连接失败。";

        // 认证/授权失败：服务器拒绝用户名或密码（最常见）。
        if (Contains(message, "Authentication or authorization failure")
            || Contains(message, "Authentication failed"))
            return "认证失败：服务器拒绝了用户名或密码。\n"
                 + "请确认账号密码正确；如果之前勾了「记住密码」，可能是密码已变更，请重新输入。";

        // 安全失败次数过多：服务器临时拉黑，通常是被反复试错触发。
        if (Contains(message, "Too many security failures")
            || Contains(message, "Too many unauthenticated connections"))
            return "认证失败次数过多，服务器暂时拒绝了连接。\n"
                 + "请稍等几分钟再重试，并确认密码正确，避免重复试错。";

        // 认证超时：服务器在允许时间内没等到凭据。
        if (Contains(message, "Authentication timeout"))
            return "认证超时：服务器在允许时间内没等到登录凭据。请检查网络后重试。";

        /* 安全类型协商失败：两边没有共同支持的类型。
           典型原文：No matching security types / No supported security
           types / Server did not offer any supported security types。 */
        if (Contains(message, "matching security types")
            || Contains(message, "supported security types")
            || Contains(message, "security type not supported"))
            return "无法协商安全类型：服务器提供的加密方式本程序都不支持。\n"
                 + "请确认服务器版本，或让管理员启用 VncAuth / TLSVncAuth 等标准类型。";

        /* 连接被对端关闭。这是最常见的「连上就断」，原文是英文的
           End of stream / Connection reset by peer，用户完全看不懂。 */
        if (Contains(message, "end of stream"))
            return "连接已断开：服务器主动关闭了连接。\n"
                 + "常见原因：会话被管理员踢下线、服务器达到连接上限，或网络中断。";

        if (Contains(message, "connection reset")
            || Contains(message, "connection aborted")
            || Contains(message, "broken pipe"))
            return "连接已断开：网络连接被重置，可能是网络波动或服务器重启。";

        /* 服务器发了本程序不认识的私有消息（Apple Remote Desktop 等）。 */
        if (Contains(message, "unknown message type"))
            return "服务器发送了本程序不支持的消息类型。\n"
                 + "这通常意味着服务器使用了私有协议扩展（例如 Apple Remote Desktop），"
                 + "或两端版本差异过大。";

        /* 协议层错误：消息格式不符合 RFB 规范。
           原文涵盖核心 VncSession 自己 reportError 的几条：
           "unknown protocol error" / "input dispatch failed" /
           "failed to flush output"。它们同时也是 ReconnectPolicy
           判断「不可重试」的依据，所以核心侧必须保持英文。 */
        if (Contains(message, "protocol error")
            || Contains(message, "unknown protocol")
            || Contains(message, "input dispatch failed")
            || Contains(message, "failed to flush output"))
            return "协议错误：服务器返回的数据不符合 RFB 规范，连接已中断。\n"
                 + "请确认服务器端口正确（VNC 默认 5900），且不是其他服务在应答。";

        /* 网络等待失败：核心 select() 返回错误（socket 被关闭、句柄失效）。 */
        if (Contains(message, "select() failed"))
            return "网络连接异常，连接已中断。请检查网络后重试。";

        /* 认证过程被取消（用户在认证框点了取消，或连接被主动中止）。 */
        if (Contains(message, "authentication cancelled"))
            return "已取消认证，连接中止。";

        /* 不覆盖的兜底：认不出来的原文原样返回，绝不吞信息。

           ⚠ 为什么不加一层「英文就换成通用中文」：那会把排查线索全抹掉。
           用户截图报错时，运维最需要的就是服务器原文（版本差异、
           私有扩展名都写在里面）。已经翻译的都是高频、可操作的场景，
           剩下的低频原文保留英文反而是正确的取舍。 */
        return message;
    }

    /// <summary>
    /// 这条错误是不是「服务器拒绝了凭据」。
    ///
    /// 为什么单独抽出来：调用方拿到认证失败后要做的**不只是**显示提示——
    /// 还要清掉本机记住的旧密码、主动弹出重新输入框。判断规则必须和
    /// <see cref="Localize"/> 里的一致，否则会出现「提示说密码错了，
    /// 但没人弹框让用户改」的断点。
    /// </summary>
    public static bool IsAuthenticationFailure(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;

        return Contains(message, "Authentication or authorization failure")
            || Contains(message, "Authentication failed")
            || Contains(message, "Too many security failures")
            || Contains(message, "Too many unauthenticated connections")
            || Contains(message, "Authentication timeout");
    }

    private static bool Contains(string haystack, string needle) =>
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
