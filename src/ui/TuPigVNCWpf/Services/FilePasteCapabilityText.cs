using System;

namespace TuPigVNC.Wpf.Services;

/// <summary>
/// 文件粘贴能力（#47 的只读探测结论）。
///
/// 不变量（可判定）：这是**对端声明了什么**的事实，不是「我们能不能传文件」
/// 的承诺——真正能不能传还取决于接收侧实现。未知时必须是
/// <see cref="Unknown"/>，**不得乐观地填 Supported**。
/// </summary>
internal enum FilePasteCapability
{
    /// <summary>还没探测到（对端不是 Apple，或尚未收到它的 promises）。</summary>
    Unknown = 0,
    /// <summary>对端在 promises 里声明了文件类 flavour（有机会传文件）。</summary>
    Supported = 1,
    /// <summary>对端是 Apple，但没声明文件类 flavour（这条路走不通）。</summary>
    NotSupported = 2,
}

/// <summary>
/// 「不支持粘贴文件」该怎么说的文案决策（#47）——**纯函数**，
/// 便于穷举测试（能力三态 × 文案分类）。
///
/// <para>不变量（可判定）：
/// ① 只有 <see cref="FilePasteCapability.NotSupported"/>（明确探测到对端
///    不提供文件类 flavour）才可以说「不支持」；
/// ② <see cref="FilePasteCapability.Unknown"/>（还没探测到，或对端不是
///    Apple）<b>不得说「不支持」</b>——那是没有依据的断言，只说「暂时无法」；
/// ③ <see cref="FilePasteCapability.Supported"/> 走不到这里（能传就不报
///    不支持），但真走到时也必须给中性文案，不能说「不支持」。</para>
///
/// <para>为什么单独成文件：这个决策要能被穷举测试，而 ClipboardBridge
/// 依赖 Dispatcher / WPF / VncSession，整文件编不进测试工程。
/// 纯逻辑单独放，既能测又不复制逻辑。</para>
/// </summary>
internal static class FilePasteCapabilityText
{
    /// <summary>明确探测到对端不提供文件格式时的文案。</summary>
    internal const string Unsupported = "对端未提供文件格式，此会话无法直接粘贴文件，可用工具栏的「传文件」。";

    /// <summary>还没探测到时的文案——只能说「暂时无法」，不能说「不支持」。</summary>
    internal const string Unavailable = "暂时无法直接粘贴文件，可用工具栏的「传文件」。";

    /// <summary>按能力结论选文案。</summary>
    internal static string UnsupportedText(FilePasteCapability capability) =>
        capability switch
        {
            FilePasteCapability.NotSupported => Unsupported,
            _ => Unavailable,
        };
}
