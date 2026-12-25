// Apple 私有剪贴板通道——Apple Screen Sharing 的未公开消息编解码。
//
// 背景（实测来源：JustCodePL/ssh-tunnel-manager PR #88，macOS 13 实测；
// 我方 2026-12-15 在 macOS 27.2.1 上复测，见 logs/apple-raw-20261215.log）：
// Apple Screen Sharing 在两个方向上**无视标准 RFB 的 ClientCutText /
// ServerCutText**，并对 **TigerVNC 扩展剪贴板消息直接断连**。它用一套
// 私有消息做剪贴板，见下方 Msg 枚举。
//
// 本模块只做**纯编解码 + 状态机**，不碰网络层、不碰 UI。网络发送由
// CMsgWriter 完成，接收分发由 CConnection/CMsgReader 完成。
//
// ============================ 不变量 ============================
//
// I1. 未识别为 Apple 对端（ServerParams::isApplePeer() == false）时，
//     本模块的四种消息（ViewerInfo/AutoPasteboard/FetchPasteboard/
//     Pasteboard）**一条都不构造、不发送**。判定在 CConnection 的
//     发送点，一条消息都不许漏。
//
// I2. AutoPasteboard 发出后 kDegradeTimeoutMs 内**未收到任何** MiscStatus
//     或 Pasteboard 响应 → 通道置 Degraded，回标准 RFB 剪贴板路径，
//     **绝不因此断开连接**。降级后不再发送任何 Apple 消息。
//
// I3. Apple 对端**绝不允许**收到 TigerVNC 扩展剪贴板消息
//     （ClipboardCaps/Notify/Provide/Request/Peek）——实测断连。
//     该约束在 CConnection::clipboardCaps / announceClipboard /
//     sendClipboardData 三处守卫，不在本模块内。
//
// I4. 远端 pasteboard 内容落到本机后，**不得原样发回远端**（回环防护）。
//     由调用方用内容指纹判定（本模块提供 fingerprint()）。
//
// I5. 通道状态机**单向**：Disabled → Active → Degraded，
//     无回边（Degraded 不会回到 Active）。
//
// ============================ 边界（如实） ============================
//
// - macOS 27.2.1 上**未复现**剪贴板变更通知（Mac 只回状态类
//   `14 00 00 04 00 01 00 0c`，不发 command=2）。疑因 legacy VNC 服务
//   （VNCLegacyConnectionsEnabled=1）与新版 Screen Sharing 差异。
//   **不得把未复现的能力写成可用**——所以降级路径是默认路径之一。
// - 图片/文件 UTI 组包从未实测（PR#88 只验过文本），标为实验性。

#ifndef __RFB_APPLEPASTEBOARD_H__
#define __RFB_APPLEPASTEBOARD_H__

#include <cstdint>
#include <string>
#include <vector>

namespace rfb {

  // Apple Screen Sharing 私有消息号（实测逆向）。
  enum AppleMsg : uint8_t {
    appleMsgFetchPasteboard = 0x0b,  // 客户端→服务端：要剪贴板（promises 只需格式名）
    appleMsgMiscStatus      = 0x14,  // 服务端→客户端：事件通知（command 2 = 剪贴板变了）
    appleMsgAutoPasteboard  = 0x15,  // 客户端→服务端：开启变更通知
    appleMsgViewerInfo      = 0x21,  // 客户端→服务端：能力声明（必须含 MiscStatus 位）
    appleMsgPasteboard      = 0x1f,  // 双向：zlib 压缩的 flavour 包
  };

  // MiscStatus 的 command 值。
  enum AppleMiscCommand : uint16_t {
    appleMiscCommandPasteboardChanged = 2,  // 剪贴板变了 → 应发 FetchPasteboard
  };

  /// 通道状态机（不变量 I5：单向，无回边）。
  enum class AppleChannelState {
    Disabled,   // 未启用（非 Apple 对端，或尚未握手）
    Active,     // 已启用（ViewerInfo + AutoPasteboard 已发，且收到过响应）
    Degraded,   // 已降级（超时无响应，或对端行为不符预期）→ 用标准 RFB
  };

  /// 通道状态机 + 超时降级（不变量 I2、I5）。
  ///
  /// 用法：握手完成且确认是 Apple 对端后调 activate()；收到任何 Apple
  /// 消息调 noteResponse()；定时器（或每次收到帧/消息时）调 checkTimeout()。
  class ApplePasteboardChannel {
  public:
    /// 降级超时：发出 AutoPasteboard 后多久没响应就判定不支持。
    /// 2 秒是权衡值：太短会把慢链路误判，太长用户要等。
    static constexpr int kDegradeTimeoutMs = 2000;

    AppleChannelState state() const { return state_; }

    /// 启用通道（只允许从 Disabled 进入，且只对 Apple 对端调用）。
    void activate(int64_t nowMs);

    /// 收到对端任何 Apple 消息时调用（证明对端真的认我们的消息）。
    void noteResponse();

    /// 超时检查：Active 且超过 kDegradeTimeoutMs 无响应 → Degraded。
    /// 返回是否发生了降级（调用方据此写日志 / 更新 UI）。
    bool checkTimeout(int64_t nowMs);

    /// 外部强制降级（如收到结构不明的消息 = 失步）。
    void degrade(const char* reason);

    /// 是否允许发送 Apple 消息（不变量 I1 + I2 合并判定）。
    bool maySendAppleMessage() const { return state_ == AppleChannelState::Active; }

    /// 降级原因（可观测性要求，不变量 I2）。
    const char* degradeReason() const { return degradeReason_; }

  private:
    AppleChannelState state_ = AppleChannelState::Disabled;
    int64_t activatedMs_ = 0;
    bool sawAnyResponse_ = false;
    const char* degradeReason_ = "";
  };

  /// 消息构造（纯函数，无副作用；字节布局照抄 PR#88）。
  namespace applePasteboard {

    /// ViewerInfo：总长 66 字节。位图在 offset 34 起 32 字节，
    /// 只置 MiscStatus(0x14) 位——**没有这一位 Mac 永不通知剪贴板变化**。
    std::vector<uint8_t> buildViewerInfo();

    /// AutoPasteboard：8 字节 {0x15,0,0,1,0,0,0,0}。
    std::vector<uint8_t> buildAutoPasteboard();

    /// FetchPasteboard：8 字节，promises 标志在偏移 1。
    /// promises=true 只要格式名列表；false 要全量内容。
    std::vector<uint8_t> buildFetchPasteboard(bool promises);

    /// 本机内容 → Pasteboard(0x1f) 消息体（未压缩前的 raw 段）。
    /// flavour 名固定 public.utf8-plain-text。
    /// 返回 zlib 压缩后的完整消息字节（含 16 字节头）。
    ///
    /// 注意：zlib 流**必须 sync flush 收尾**——Mac 无视以 final block
    /// 结束的流（PR#88 实测）。所以这里用 deflate(Z_SYNC_FLUSH) 而非 Close。
    std::vector<uint8_t> buildPasteboardText(const char* utf8Text);

    /// PNG 图片 → Pasteboard 消息（flavour public.png，上游 PR#88
    /// 测试夹具实测的 Mac 图片 flavour；实验性：真机尚未验证）。
    std::vector<uint8_t> buildPasteboardPng(const uint8_t* png, uint32_t len);

    /// flavour 包压缩（文本/图片共用）：sync flush 收尾 + 16 字节头。
    std::vector<uint8_t> compressPasteboard(const std::vector<uint8_t>& raw);

    /// 解析 MiscStatus 的 body，返回 command。body 少于 4 字节返回 0
    /// （未知形状，不是错误）。
    ///
    /// 实测布局（macOS 27.2.1）：完整 8 字节消息为
    ///   [0x14][00 00 04][00 01 00 0c]
    ///   type  | len(u16@1..2) | body(4 字节)
    /// body = {00,01,00,0c}，其中**不含 02**——所以这条消息是状态类，
    /// 不是「剪贴板变了」。command 的偏移仍是 body[2..3]（PR#88 原版口径），
    /// 只是当前对端不发那个值。
    uint16_t parseMiscStatusCommand(const uint8_t* body, int len);

    /// 解析 Pasteboard(0x1f) 消息头：rawLen@偏移8、cmpLen@偏移12
    /// （**绝对偏移**口径，type 已读入时从消息起点算）。
    struct PasteboardHeader {
      uint32_t rawLen = 0;
      uint32_t cmpLen = 0;
      bool valid = false;
    };
    PasteboardHeader parsePasteboardHeader(const uint8_t* msg, int len);

    /// 解压 zlib 段；失败返回空。
    ///
    /// expectedLen 是消息头里声明的解压后长度（rawLen）。给了就**严格按它
    /// 限制实际输出**：超过声明长度立即判失败并返回空——防止「头里写 10 字节、
    /// 实际解出 1 GB」的压缩膨胀攻击（活 6 审核发现）。
    /// 不给（默认 -1）则只受 64 MiB 硬上限保护。
    std::vector<uint8_t> decompress(const uint8_t* data, int len,
                                    int64_t expectedLen = -1);

    /// 单条 Pasteboard 解压后允许的最大字节数（与头解析的上限一致）。
    constexpr uint32_t kMaxPasteboardBytes = 64u * 1024 * 1024;

    /// flavour 包的固定开销（名字长度字段 + 名字 + 保留字段 + tag 计数
    /// + 数据长度字段 + 压缩头）。用来算纯文本的实际可用上限——
    /// 64 MiB 是**整个包**的上限，纯文本要比它小一点。
    constexpr uint32_t kFlavourOverheadBytes = 64;

    /// 从解压后的 flavour 包里取 utf8-plain-text 的文本内容。
    /// 解析失败返回 false。
    bool extractUtf8Text(const std::vector<uint8_t>& flavourData,
                         std::string* out);

    /// 从解压后的 flavour 包里取 public.png 的图片字节。
    /// promises 包（dataLen=0）返回 false。解析失败返回 false。
    bool extractPngImage(const std::vector<uint8_t>& flavourData,
                         std::vector<uint8_t>* out);

    /// flavour 列表里是否声明了 public.png（promises 包用：只看名字，
    /// 不看 data——promises 的 data 段为空）。
    bool hasPngFlavour(const std::vector<uint8_t>& flavourData);

    /// flavour 列表里是否声明了 public.utf8-plain-text（只看名字不看数据）。
    ///
    /// 为什么不能用 extractUtf8Text 代替：那个函数要求 dataLen != 0，
    /// 而 promises 阶段（远端只报「我有什么格式」）的数据段本来就是空的。
    /// 用它判断「有没有文本」会把「声明了文本但还没给内容」误判成「没有文本」，
    /// 于是不去请求正文，用户看到远端复制了文字却粘不过来（#38）。
    bool hasUtf8TextFlavour(const std::vector<uint8_t>& flavourData);

    /// 构建 public.rtf flavour 包（发送侧，#48 双向）。
    ///
    /// 不变量（可判定）：包里的 data 段必须与传入字节**逐字节相同**——
    /// 不转码不截断。RTF 头 "{\rtf1" 不合法时返回空包（不发）。
    std::vector<uint8_t> buildPasteboardRtf(const uint8_t* rtf, uint32_t len);

    /// 从解压后的 flavour 包里取 public.rtf 的 RTF 字节。
    ///
    /// 不变量（可判定）：取出的字节必须**原样**是 flavour 包里
    /// public.rtf 的 data 段——不转码、不截断、不加壳。
    /// RTF 格式头（`{\rtf1`）是解析器判断格式的依据，动了就解析失败。
    ///
    /// 为什么需要：macOS 剪贴板里带格式的文本同时提供
    /// public.utf8-plain-text 和 public.rtf；只取纯文本会让
    /// Word/浏览器收到降级后的纯文本，格式全丢（#48）。
    /// flavour 列表里是否声明了 public.html（只看名字不看数据）。
    ///
    /// #48：Mac 上「从网页复制」声明的是 public.html 而不是 public.rtf，
    /// 二次拉取正文的判据必须同时认这两个，否则网页复制的富格式拉不下来。
    bool hasHtmlFlavour(const std::vector<uint8_t>& flavourData);

    /// 从解压后的 flavour 包里取 public.html 的 data 段（#48）。
    ///
    /// <para>不变量：取出的字节必须**原样**是 flavour 包里 public.html 的
    /// data 段——不转码、不截断、不加壳。
    /// ⚠️ macOS 的 public.html 是**裸 HTML**（标准 UTI），没有 CF_HTML 的
    ///    版本头；调用方负责转成 Windows 的 CF_HTML 格式。</para>
    /// 把裸 HTML 转成 Windows CF_HTML 格式（#48）。
    ///
    /// <para>macOS 的 public.html 是**裸 HTML**（标准 UTI），而 Windows
    /// 剪贴板的 "HTML Format"（CF_HTML）要求带版本头和**字节**偏移。
    /// 直接把裸 HTML 写进 CF_HTML，Word/浏览器会解析失败。</para>
    ///
    /// <para>不变量（可判定）：产出的字节里，头部五个偏移量必须**逐个**等于
    /// 实际字节位置。头部长度变了而偏移没跟着变，解析就会失败。
    /// 偏移用固定 10 位十进制，保证头部长度恒定。</para>
    std::vector<uint8_t> toCfHtml(const std::vector<uint8_t>& html);

    bool extractHtml(const std::vector<uint8_t>& flavourData,
                    std::vector<uint8_t>* out);

    bool extractRtf(const std::vector<uint8_t>& flavourData,
                    std::vector<uint8_t>* out);

    /// flavour 列表里是否声明了 public.rtf（只看名字不看数据）。
    bool hasRtfFlavour(const std::vector<uint8_t>& flavourData);

    /// 从解压后的 flavour 包里取图片字节（多格式，#48）。
    ///
    /// <para>支持的 flavour（按优先级）：public.tiff → public.png →
    /// public.jpeg → com.compuserve.gif。macOS 截图默认是 TIFF，
    /// 网页复制常是 PNG/JPEG——只认 PNG 会让「Mac 上截的图粘不出来」。</para>
    ///
    /// <para>不变量：取出的字节必须**原样**是 flavour 包里的 data 段，
    /// 不转码不截断。转码由托管侧做（原生层没有图片编解码器）。</para>
    ///
    /// <para>flavourName 出参返回实际命中的 flavour 名（可为 null）。</para>
    bool extractImage(const std::vector<uint8_t>& flavourData,
                      std::vector<uint8_t>* out,
                      const char** flavourName);

    /// flavour 列表里是否声明了任何一种受支持的图片 flavour。
    bool hasImageFlavour(const std::vector<uint8_t>& flavourData);

    /// 只读探测：列出 flavour 包里声明的**全部** flavour 名字，
    /// 并标出其中哪些是文件类（#47-A 的对端支持度实测）。
    ///
    /// <para><b>不变量</b>：本函数**只读**，不产生任何发往对端的消息，
    /// 不请求正文——往 Apple 对端发 TigerVNC 扩展剪贴板消息会直接断连
    /// （实测，logs/apple-raw-20261215.log），所以探针必须只读。</para>
    ///
    /// <para><b>为什么需要</b>：文件传输只有 Apple 私有 flavour 这条路
    /// 可走（Mac 从不发 ClipboardCaps，不用扩展剪贴板协议），而
    /// 文件类 flavour 的 UTI 组包**没有公开规范可抄**。先确认 Mac 的
    /// promises 里**到底会不会列文件 flavour**，才知道这条路存不存在。
    /// 探测结果写进日志，供排查与决策。</para>
    ///
    /// <para>flavourNames 出参：按出现顺序的 flavour 名（可空）。
    /// hasFileFlavour 出参：是否含文件类 flavour。</para>
    bool listFlavourNames(const std::vector<uint8_t>& flavourData,
                          std::vector<std::string>* flavourNames,
                          bool* hasFileFlavour);

    /// 是否是「文件类」flavour 名（macOS 上承载文件内容的 UTI）。
    ///
    /// <para>候选名（macOS 公开惯例）：
    ///   · \`com.apple.flatfile\` —— 带内容的 UTI（文件名+内容+MIME 打包）
    ///   · \`public.file-url\`   —— 文件 URL 列表（**只有路径，没有内容**）
    ///   · \`NSFilenamesPboardType\` —— 传统文件名列表（只有路径）
    /// </para>
    ///
    /// <para>注意：后两个只有路径，跨机复制时远端路径在本地不存在，
    /// 不能直接用——真正的内容通道只有 \`com.apple.flatfile\`。</para>
    static bool IsFileFlavourName(const std::string& name);

    /// 内容指纹（不变量 I4 回环防护用）：返回一个稳定的 64 位散列。
    /// 只用于比较「是不是同一份内容」，不做安全用途。
    uint64_t fingerprint(const std::vector<uint8_t>& data);

  } // namespace applePasteboard
} // namespace rfb

#endif // __RFB_APPLEPASTEBOARD_H__
