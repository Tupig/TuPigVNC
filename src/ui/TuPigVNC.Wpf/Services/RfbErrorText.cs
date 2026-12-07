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
