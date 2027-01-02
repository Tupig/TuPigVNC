// Apple 私有剪贴板通道实现。协议细节与不变量见 ApplePasteboard.h。

#include <rfb/ApplePasteboard.h>

#include <algorithm>
#include <cstring>

#include <zlib.h>

using namespace rfb;

// ============================ 状态机 ============================

void ApplePasteboardChannel::activate(int64_t nowMs)
{
  // 不变量 I5：单向。只有 Disabled 能进 Active。
  if (state_ != AppleChannelState::Disabled)
    return;

  state_ = AppleChannelState::Active;
  activatedMs_ = nowMs;
  sawAnyResponse_ = false;
  degradeReason_ = "";
}

void ApplePasteboardChannel::noteResponse()
{
  if (state_ == AppleChannelState::Active)
    sawAnyResponse_ = true;
}

bool ApplePasteboardChannel::checkTimeout(int64_t nowMs)
{
  // 不变量 I2：超时无响应 → 降级，且不断连。
  if (state_ != AppleChannelState::Active)
    return false;

  if (sawAnyResponse_)
    return false;

  if (nowMs - activatedMs_ < kDegradeTimeoutMs)
    return false;

  state_ = AppleChannelState::Degraded;
  degradeReason_ = "对端未响应 Apple 私有消息";
  return true;
}

void ApplePasteboardChannel::degrade(const char* reason)
{
  if (state_ == AppleChannelState::Degraded)
    return;

  state_ = AppleChannelState::Degraded;
  degradeReason_ = reason != nullptr ? reason : "未知原因";
}

// ============================ 消息构造 ============================

static void putU16BE(uint8_t* p, uint16_t v)
{
  p[0] = (uint8_t)(v >> 8);
  p[1] = (uint8_t)(v & 0xff);
}

static uint16_t getU16BE(const uint8_t* p)
{
  return (uint16_t)(((uint16_t)p[0] << 8) | p[1]);
}

static void putU32BE(uint8_t* p, uint32_t v)
{
  p[0] = (uint8_t)(v >> 24);
  p[1] = (uint8_t)(v >> 16);
  p[2] = (uint8_t)(v >> 8);
  p[3] = (uint8_t)(v & 0xff);
}

static uint32_t getU32BE(const uint8_t* p)
{
  return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
         ((uint32_t)p[2] << 8) | (uint32_t)p[3];
}

std::vector<uint8_t> rfb::applePasteboard::buildViewerInfo()
{
  // 总长 66 字节；[0]=type；[2..3]=大端 (66-4)=62；位图从 offset 34 起。
  std::vector<uint8_t> msg(66, 0);
  msg[0] = appleMsgViewerInfo;
  putU16BE(&msg[2], (uint16_t)(66 - 4));

  // 位图：type t 对应 msg[34 + t/8] 的 (0x80 >> (t%8))。
  // 只置 MiscStatus(0x14) 位——缺这一位 Mac 永不通知剪贴板变化。
  const int t = appleMsgMiscStatus;
  msg[34 + t / 8] |= (uint8_t)(0x80 >> (t % 8));

  return msg;
}

std::vector<uint8_t> rfb::applePasteboard::buildAutoPasteboard()
{
  return { appleMsgAutoPasteboard, 0, 0, 1, 0, 0, 0, 0 };
}

std::vector<uint8_t> rfb::applePasteboard::buildFetchPasteboard(bool promises)
{
  return { appleMsgFetchPasteboard, (uint8_t)(promises ? 1 : 0),
           0, 0, 0, 0, 0, 0 };
}

// ============================ Pasteboard 构造 ============================

// flavour 包的 raw 布局（单层计数，上游 PR#88 夹具「as the Mac writes it」，
// Mac 真机双向实测口径）：
//   u32 风味数 (=1)
//     u32 nameLen + name
//     4 字节保留
//     u32 tagCount (+ 每 tag 两个 counted 串)
//     u32 dataLen + data
static void putCounted(std::vector<uint8_t>& out,
                       const uint8_t* data, uint32_t len)
{
  uint8_t head[4];
  putU32BE(head, len);
  out.insert(out.end(), head, head + 4);
  out.insert(out.end(), data, data + len);
}

static std::vector<uint8_t> buildFlavourPayload(const char* flavourName,
                                                const uint8_t* data,
                                                uint32_t dataLen)
{
  const uint32_t nameLen = (uint32_t)strlen(flavourName);

  std::vector<uint8_t> out;
  // 不变量：flavour 包是单层计数——首字段是风味数，随后直接是
  // nameLen/name/保留/tagCount/dataLen/data。多写一层计数 Mac 会把
  // 第二层当 nameLen（=1）丢弃，整条发送链路作废（上游 PR#88 夹具
  // 「as the Mac writes it」+ 真机双向实测的口径）。
  uint8_t head[4];
  putU32BE(head, 1);                           // 风味数
  out.insert(out.end(), head, head + 4);
  putCounted(out, (const uint8_t*)flavourName, nameLen);
  out.insert(out.end(), 4, 0);                 // 保留
  putU32BE(head, 0);                           // tag 数
  out.insert(out.end(), head, head + 4);
  putCounted(out, data, dataLen);

  return out;
}

std::vector<uint8_t> rfb::applePasteboard::buildPasteboardText(const char* utf8Text)
{
  /* 不变量（可判定）：发送出去的包大小**不超过接收端能解的上限**。
     接收端 decompressPasteboard 在 ApplePasteboard.cxx:250 用
     kMaxPasteboardBytes（64 MiB）做硬上限，超了直接失败。发送端原来
     没有对应检查——本机发一个超大文本，对端解不开，表现为「粘不过去」
     且没有任何提示。收发必须对称。

     这里留一点余量：flavour 包本身有固定开销（名字、tag、长度字段），
     纯文本上限比 64 MiB 略小，用 kMaxPasteboardBytes 减去固定开销
     作为文本上限更准确。 */
  if (utf8Text == nullptr)
    return {};
  const size_t textLen = strlen(utf8Text);
  if (textLen > kMaxPasteboardBytes - kFlavourOverheadBytes)
    return {};

  const std::vector<uint8_t> raw =
    buildFlavourPayload("public.utf8-plain-text",
                        (const uint8_t*)utf8Text,
                        (uint32_t)textLen);

  return compressPasteboard(raw);
}

std::vector<uint8_t> rfb::applePasteboard::buildPasteboardPng(const uint8_t* png,
                                                              uint32_t len)
{
  if (png == nullptr || len == 0)
    return {};
  const std::vector<uint8_t> raw =
    buildFlavourPayload("public.png", png, len);
  return compressPasteboard(raw);
}

std::vector<uint8_t> rfb::applePasteboard::buildPasteboardRtf(const uint8_t* rtf,
                                                              uint32_t len)
{
  /* 不变量（可判定）：发出去的 RTF 字节必须**原样**是调用方给的那些——
     不转码、不截断、不加壳。RTF 以 "{\rtf1" 开头是格式判据，
     动了 macOS 的富文本解析就失败（#48 双向）。 */
  if (rtf == nullptr || len == 0)
    return {};
  /* 大小上限与纯文本对称：整包上限 kMaxPasteboardBytes。 */
  if (len > kMaxPasteboardBytes - kFlavourOverheadBytes)
    return {};
  /* RTF 头必须是 "{\rtf1"——不合法的不发（Mac 端解析器会直接丢弃）。
     【不变量（2027-01-02，issue #98）】长度 >=6 且前 6 个字节恰好等于
     "{\rtf1" 时才放行；第 6 个字节（下标 5）也必须检查，不能只看前 5 个。
     原写法只检查到 rtf[4]（'f'）却要求 len>=6，导致 {\rtfX / {\rtf\0 等
     第 6 字节非 '1' 的脏数据被放行发出（属性测试穷举第 6 字节时抓到）。 */
  if (len < 6 || rtf[0] != '{' || rtf[1] != '\\' ||
      rtf[2] != 'r' || rtf[3] != 't' || rtf[4] != 'f' || rtf[5] != '1')
    return {};
  const std::vector<uint8_t> raw =
    buildFlavourPayload("public.rtf", rtf, len);
  return compressPasteboard(raw);
}

// zlib 压缩，**必须 sync flush**：Mac 无视以 final block 结束的流。
// 所以用 deflate(Z_SYNC_FLUSH) 而非 Z_FINISH——压缩后追加 4 字节
// 00 00 ff ff（sync flush 标记），这正是 Z_SYNC_FLUSH 的输出形态。
std::vector<uint8_t> rfb::applePasteboard::compressPasteboard(
  const std::vector<uint8_t>& raw)
{
  z_stream zs;
  memset(&zs, 0, sizeof(zs));
  if (deflateInit(&zs, Z_DEFAULT_COMPRESSION) != Z_OK)
    return {};

  std::vector<uint8_t> compressed(deflateBound(&zs, (uLong)raw.size()) + 16);
  zs.next_in = const_cast<Bytef*>(raw.data());
  zs.avail_in = (uInt)raw.size();
  zs.next_out = compressed.data();
  zs.avail_out = (uInt)compressed.size();

  if (deflate(&zs, Z_SYNC_FLUSH) != Z_OK) {
    deflateEnd(&zs);
    return {};
  }

  const size_t cmpLen = compressed.size() - zs.avail_out;
  deflateEnd(&zs);

  // 消息总长 = 16（头）+ 压缩段。
  std::vector<uint8_t> msg(16 + cmpLen, 0);
  msg[0] = appleMsgPasteboard;
  putU32BE(&msg[8], (uint32_t)raw.size());      // rawLen @ 绝对偏移 8
  putU32BE(&msg[12], (uint32_t)cmpLen);         // cmpLen @ 绝对偏移 12
  memcpy(&msg[16], compressed.data(), cmpLen);

  return msg;
}

// ============================ 解析 ============================

uint16_t rfb::applePasteboard::parseMiscStatusCommand(const uint8_t* body, int len)
{
  if (body == nullptr || len < 4)
    return 0;

  // body[2..3] = command（PR#88 原版口径，绝对偏移 6..7）。
  return getU16BE(body + 2);
}

rfb::applePasteboard::PasteboardHeader
rfb::applePasteboard::parsePasteboardHeader(const uint8_t* msg, int len)
{
  PasteboardHeader hdr;

  // 需要至少 16 字节头。
  if (msg == nullptr || len < 16)
    return hdr;

  if (msg[0] != appleMsgPasteboard)
    return hdr;

  // 绝对偏移口径：type 在 0，rawLen @ 8，cmpLen @ 12。
  hdr.rawLen = getU32BE(msg + 8);
  hdr.cmpLen = getU32BE(msg + 12);

  // 合理上限，防解压炸弹 / 损坏头（64 MiB，PR#88 同款）。
  if (hdr.rawLen > 64u * 1024 * 1024 || hdr.cmpLen > 64u * 1024 * 1024)
    return hdr;

  hdr.valid = true;
  return hdr;
}

std::vector<uint8_t> rfb::applePasteboard::decompress(const uint8_t* data, int len,
                                                      int64_t expectedLen)
{
  if (data == nullptr || len <= 0)
    return {};

  /* expectedLen 非负时以它为准，同时仍受 64 MiB 硬上限约束。
     两者都不满足就立刻失败——不进入解压循环，避免无界分配。 */
  int64_t limit = (int64_t)kMaxPasteboardBytes;
  if (expectedLen >= 0 && expectedLen < limit)
    limit = expectedLen;

  if (expectedLen > (int64_t)kMaxPasteboardBytes)
    return {};

  z_stream zs;
  memset(&zs, 0, sizeof(zs));
  if (inflateInit(&zs) != Z_OK)
    return {};

  zs.next_in = const_cast<Bytef*>(data);
  zs.avail_in = (uInt)len;

  std::vector<uint8_t> out;
  uint8_t buf[8192];

  for (;;) {
    zs.next_out = buf;
    zs.avail_out = (uInt)sizeof(buf);

    const int rc = inflate(&zs, Z_SYNC_FLUSH);
    if (rc != Z_OK && rc != Z_BUF_ERROR && rc != Z_STREAM_END) {
      inflateEnd(&zs);
      return {};
    }

    const size_t produced = sizeof(buf) - zs.avail_out;
    if (produced > 0) {
      /* 超限检查放在 insert 之前：先算会不会超，再决定要不要吃这块，
         避免「先分配再判断」多占一块。 */
      if ((int64_t)out.size() + (int64_t)produced > limit) {
        inflateEnd(&zs);
        return std::vector<uint8_t>();  /* 压缩膨胀：超出声明长度 */
      }
      out.insert(out.end(), buf, buf + produced);
    }

    // 流结束，或输入耗尽且没有产出（sync flush 收尾的流不会有 Z_STREAM_END）。
    if (rc == Z_STREAM_END)
      break;
    if (zs.avail_in == 0 && produced == 0)
      break;
  }

  inflateEnd(&zs);

  /* 声明了长度就必须严格相符——解少了解多了都说明头不可信。 */
  if (expectedLen >= 0 && (int64_t)out.size() != expectedLen)
    return {};

  return out;
}

// 遍历 flavour 包（单层计数，见 extractUtf8Text 注释），对每个 flavour
// 调 visit(name, data, dataLen)。visit 返回 true 即命中，遍历停止。
// 解析失败/未命中返回 false。
template <typename Visit>
static bool walkFlavours(const std::vector<uint8_t>& flavourData, Visit visit)
{
  const uint8_t* p = flavourData.data();
  const size_t total = flavourData.size();
  size_t pos = 0;

  auto readU32 = [&](uint32_t* v) -> bool {
    if (pos + 4 > total) return false;
    *v = getU32BE(p + pos);
    pos += 4;
    return true;
  };

  // 不变量：Mac 的线上格式是单层计数——首字段是风味数，随后直接是
  // nameLen/name/保留/tagCount/dataLen/data；多 item 时每个 item 以
  // 自己的风味计数开头（上游 PR#88 夹具「as the Mac writes it」口径，
  // 真机双向实测）。此前实现多读一层「组数→项数」，会把 nameLen 当
  // 项数、把名字前 4 字节当 nameLen，永远提不出文本。
  for (;;) {
    uint32_t count = 0;
    if (!readU32(&count) || count > 1024)
      return false;

    for (uint32_t i = 0; i < count; ++i) {
      uint32_t nameLen = 0;
      if (!readU32(&nameLen) || pos + nameLen > total)
        return false;

      const std::string name((const char*)p + pos, nameLen);
      pos += nameLen;

      // 4 字节保留
      if (pos + 4 > total) return false;
      pos += 4;

      uint32_t tagCount = 0;
      if (!readU32(&tagCount) || tagCount > 1024)
        return false;

      // 每个 tag = 2 个长度前缀字段（跳过）
      for (uint32_t t = 0; t < tagCount * 2; ++t) {
        uint32_t l = 0;
        if (!readU32(&l) || pos + l > total)
          return false;
        pos += l;
      }

      uint32_t dataLen = 0;
      if (!readU32(&dataLen) || pos + dataLen > total)
        return false;

      if (visit(name, p + pos, dataLen))
        return true;

      pos += dataLen;
    }
  }
  // 【不变量】walkFlavours 的外层遍历是**无限循环**（for (;;)），
  // 解析不出结果时只能靠上面的 return false 逐层退出。
  // 编译器知道循环不会正常结束，所以**这里不能再有 return 语句**——
  // 加一个就报 C4702「无法访问的代码」，/WX 会把它变成编译错误。
}

bool rfb::applePasteboard::extractUtf8Text(const std::vector<uint8_t>& flavourData,
                                           std::string* out)
{
  if (out == nullptr)
    return false;
  return walkFlavours(flavourData, [&](const std::string& name,
                                       const uint8_t* data, uint32_t len) {
    if (name != "public.utf8-plain-text" || len == 0)
      return false;
    out->assign((const char*)data, len);
    return true;
  });
}

bool rfb::applePasteboard::extractPngImage(const std::vector<uint8_t>& flavourData,
                                           std::vector<uint8_t>* out)
{
  if (out == nullptr)
    return false;
  // PNG 魔数（8 字节签名）：非 PNG 内容不认，防止把任意字节当图片下传。
  static const uint8_t kPngSig[8] = {0x89, 'P', 'N', 'G', 0x0d, 0x0a, 0x1a, 0x0a};
  return walkFlavours(flavourData, [&](const std::string& name,
                                       const uint8_t* data, uint32_t len) {
    if (name != "public.png" || len < sizeof(kPngSig))
      return false;
    if (memcmp(data, kPngSig, sizeof(kPngSig)) != 0)
      return false;
    out->assign(data, data + len);
    return true;
  });
}

bool rfb::applePasteboard::hasUtf8TextFlavour(const std::vector<uint8_t>& flavourData)
{
  return walkFlavours(flavourData, [](const std::string& name,
                                      const uint8_t* /*data*/, uint32_t /*len*/) {
    return name == "public.utf8-plain-text";
  });
}

bool rfb::applePasteboard::hasPngFlavour(const std::vector<uint8_t>& flavourData)
{
  return walkFlavours(flavourData, [](const std::string& name,
                                      const uint8_t* /*data*/, uint32_t /*len*/) {
    return name == "public.png";
  });
}

/* 把裸 HTML 转成 Windows CF_HTML 格式（#48）。
 *
 * CF_HTML 结构（微软 Clipboard Format 文档）：
 *   Version:<ver>\r\n
 *   StartHTML:<十进制字节偏移>\r\n
 *   EndHTML:<十进制字节偏移>\r\n
 *   StartFragment:<十进制字节偏移>\r\n
 *   EndFragment:<十进制字节偏移>\r\n
 *   <html>...原文...
 * 偏移都是**字节**偏移（不是字符数），且 StartHTML 指向 <html> 标签起点。
 *
 * 不变量（可判定）：产出的字节里，头部五个偏移量必须**逐个**等于
 * 实际字节位置——头部长度变了而偏移没跟着变，Word/浏览器会解析失败
 * （症状是粘出来只有纯文本或空白）。
 */
std::vector<uint8_t> rfb::applePasteboard::toCfHtml(const std::vector<uint8_t>& html)
{
  std::vector<uint8_t> out;
  if (html.empty())
    return out;

  /* CF_HTML 规范（微软 Clipboard Format 文档）：
  *   Version:<ver>\r\n
  *   StartHTML:<字节偏移>\r\n      上下文（完整 HTML 文档）的起点
  *   EndHTML:<字节偏移>\r\n        上下文的终点
  *   StartFragment:<字节偏移>\r\n  片段的起点
  *   EndFragment:<字节偏移>\r\n    片段的终点
  *   <html>...<!--StartFragment-->片段<!--EndFragment-->...</html>
  * 偏移都是**从缓冲区开头算起的字节偏移**，且片段必须用
  * <!--StartFragment--> / <!--EndFragment--> 注释**逐字**标出（官方要求
  * 「must be used verbatim, with no whitespace chars within each comment」）。
  * 偏移值允许任意个前导零 —— 这里固定 10 位，保证头部长度恒定。
  *
  * 不变量（可判定）：头部五个偏移量必须**逐个**等于实际字节位置；
  * 且 StartFragment 处的字节必须是 "<!--StartFragment-->" 之后的位置。
  */
  constexpr size_t kOffsetDigits = 10;
  const char* kStartMark = "<!--StartFragment-->";
  const char* kEndMark = "<!--EndFragment-->";

  /* 找原文里 <html 标签的起点（上下文的起点）。
     找不到就用 0（上下文从正文开头算起）。 */
  size_t htmlPos = 0;
  for (size_t i = 0; i + 5 <= html.size(); i++) {
    if (html[i] == '<' && (html[i+1] == 'h' || html[i+1] == 'H') &&
        (html[i+2] == 't' || html[i+2] == 'T') &&
        (html[i+3] == 'm' || html[i+3] == 'M') &&
        (html[i+4] == 'l' || html[i+4] == 'L')) {
      htmlPos = i;
      break;
    }
  }

  /* 正文 = 上下文 + 片段注释 + 片段 + 片段注释。
  *
  * 官方示例（Clipboard Format 文档 Scenario 1）：
  *   <html><!--StartFragment--><body>...</body><!--EndFragment--></html>
  * → **上下文**是一个最小完整 HTML 文档（<html>...</html>），
  *   **片段**是 <!--StartFragment--> 与 <!--EndFragment--> 之间的内容。
  *
  * macOS 给的 public.html 是完整 HTML 文档，没有片段标记。
  * 这里把**整段原文当片段**，外面套一个最小上下文：
  *   <html><!--StartFragment-->原文<!--EndFragment--></html>
  * → StartHTML 指向 <html>，StartFragment 指向标记之后。 */
  const char* kContextOpen = "<html>";
  const char* kContextClose = "</html>";
  std::vector<uint8_t> body;
  body.insert(body.end(), kContextOpen, kContextOpen + strlen(kContextOpen));
  body.insert(body.end(), kStartMark, kStartMark + strlen(kStartMark));
  body.insert(body.end(), html.begin(), html.end());
  body.insert(body.end(), kEndMark, kEndMark + strlen(kEndMark));
  body.insert(body.end(), kContextClose, kContextClose + strlen(kContextClose));

  /* 第一遍：占位头部长度（偏移位数固定 → 长度固定）。 */
  const std::string kPlaceHolderHead =
      std::string("Version:0.9\r\n")
      + "StartHTML:" + std::string(kOffsetDigits, '0') + "\r\n"
      + "EndHTML:" + std::string(kOffsetDigits, '0') + "\r\n"
      + "StartFragment:" + std::string(kOffsetDigits, '0') + "\r\n"
      + "EndFragment:" + std::string(kOffsetDigits, '0') + "\r\n";
  const size_t headLen = kPlaceHolderHead.size();

  /* 各偏移的绝对字节位置。
     StartHTML  → 上下文起点（<html>）；
     StartFragment → 片段起点（<!--StartFragment--> 之后）；
     EndFragment   → 片段终点（<!--EndFragment--> 之前）。 */
  const size_t startHtml = headLen;
  const size_t endHtml = headLen + body.size();
  const size_t startFrag = headLen + strlen(kContextOpen) + strlen(kStartMark);
  const size_t endFrag = startFrag + html.size();

  /* 偏移必须**补齐到固定位数**（前导零）—— 否则位数一变，头部长度就变，
     StartHTML 等偏移全部错位（这是第一版实现踩到的坑：
     占位符 10 位、真实值 2 位 → 两遍头部长度不同 → 检查失败 → 产出空）。 */
  auto pad = [&](size_t v) {
    std::string t = std::to_string(v);
    if (t.size() >= kOffsetDigits) return t;
    return std::string(kOffsetDigits - t.size(), '0') + t;
  };

  std::string head;
  head += "Version:0.9\r\n";
  head += "StartHTML:" + pad(startHtml) + "\r\n";
  head += "EndHTML:" + pad(endHtml) + "\r\n";
  head += "StartFragment:" + pad(startFrag) + "\r\n";
  head += "EndFragment:" + pad(endFrag) + "\r\n";

  /* ⚠️ 头部长度必须与第一遍算出的 headLen 一致 —— 偏移位数变了头就变长，
     StartHTML 等偏移会全部错位。位数固定（kOffsetDigits）保证了这点。 */
  if (head.size() != headLen)
    return std::vector<uint8_t>();   // 算不一致就不给，宁可不粘

  out.reserve(head.size() + body.size());
  out.insert(out.end(), head.begin(), head.end());
  out.insert(out.end(), body.begin(), body.end());
  return out;
}

bool rfb::applePasteboard::hasHtmlFlavour(const std::vector<uint8_t>& flavourData)
{
  /* #48：Mac 上「从网页复制」声明的是 public.html，**不是** public.rtf。
     二次拉取正文的判据若只认 RTF，网页复制的富格式就永远拉不下来
     （真机实测 2026-12-25：promises 里有 public.html，客户端只收到纯文本）。 */
  return walkFlavours(flavourData, [](const std::string& name,
                                      const uint8_t* /*data*/, uint32_t /*len*/) {
    return name == "public.html";
  });
}

bool rfb::applePasteboard::extractHtml(const std::vector<uint8_t>& flavourData,
                                       std::vector<uint8_t>* out)
{
  if (out == nullptr)
    return false;
  /* 不变量：取出的字节必须**原样**是 flavour 包里 public.html 的 data 段
     ——不转码不截断（#48）。
     ⚠️ macOS 的 public.html 是**裸 HTML**（标准 UTI），**没有** CF_HTML 的
        版本头；调用方负责转成 Windows 的 CF_HTML 格式再写本机剪贴板。 */
  return walkFlavours(flavourData, [&](const std::string& name,
                                       const uint8_t* data, uint32_t len) {
    if (name != "public.html" || len == 0)
      return false;
    out->assign(data, data + len);
    return true;
  });
}

bool rfb::applePasteboard::extractRtf(const std::vector<uint8_t>& flavourData,
                                       std::vector<uint8_t>* out)
{
  if (out == nullptr)
    return false;
  /* 不变量：原样取出 public.rtf 的 data 段，不转码不截断。
     RTF 是以 "{\rtf1" 开头的文本格式，解析器靠这个头识别格式，
     任何字节级改动都会让 Word/浏览器解析失败（#48）。 */
  return walkFlavours(flavourData, [&](const std::string& name,
                                       const uint8_t* data, uint32_t len) {
    if (name != "public.rtf" || len == 0)
      return false;
    out->assign(data, data + len);
    return true;
  });
}

bool rfb::applePasteboard::extractImage(const std::vector<uint8_t>& flavourData,
                                        std::vector<uint8_t>* out,
                                        const char** flavourName)
{
  /* 不变量：取出的字节必须是 flavour 包里**原样**的 data 段——
     不转码不截断。调用方（托管侧）负责转成 PNG。
     为什么原生不转：原生层没有图片编解码器，转码要引第三方依赖；
     WPF 自带的 BitmapDecoder 能读 TIFF/JPEG/GIF/BMP/PNG，
     转码放托管侧做更合适（#48 多格式图片）。 */
  if (out == nullptr)
    return false;
  /* macOS 剪贴板常见的图片 flavour，按优先级排：
     TIFF（macOS 截图默认格式，体积大但无损）→ PNG → JPEG → GIF。
     顺序按「保真度优先」，同���有多个时取最接近原始的。 */
  static const char* kImageFlavours[] = {
    "public.tiff", "public.png", "public.jpeg", "com.compuserve.gif",
  };
  for (const char* flavour : kImageFlavours)
  {
    if (walkFlavours(flavourData, [&](const std::string& name,
                                      const uint8_t* data, uint32_t len) {
          if (name != flavour || len == 0)
            return false;
          out->assign(data, data + len);
          if (flavourName != nullptr)
            *flavourName = flavour;
          return true;
        }))
      return true;
  }
  return false;
}

bool rfb::applePasteboard::hasImageFlavour(const std::vector<uint8_t>& flavourData)
{
  return walkFlavours(flavourData, [](const std::string& name,
                                      const uint8_t* /*data*/, uint32_t /*len*/) {
    return name == "public.tiff" || name == "public.png" ||
           name == "public.jpeg" || name == "com.compuserve.gif";
  });
}

bool rfb::applePasteboard::IsFileFlavourName(const std::string& name)
{
  /* 文件类 flavour（macOS 公开惯例）：
     · com.apple.flatfile      —— 带内容的 UTI（文件名+内容+MIME 打包）
     · public.file-url        —— 文件 URL 列表（只有路径）
     · NSFilenamesPboardType  —— 传统文件名列表（只有路径）
     后两个只有路径，跨机复制时远端路径在本地不存在，不能直接用——
     真正的内容通道只有 com.apple.flatfile。 */
  return name == "com.apple.flatfile" ||
         name == "public.file-url" ||
         name == "NSFilenamesPboardType";
}

bool rfb::applePasteboard::listFlavourNames(
  const std::vector<uint8_t>& flavourData,
  std::vector<std::string>* flavourNames,
  bool* hasFileFlavour)
{
  if (flavourNames != nullptr)
    flavourNames->clear();
  if (hasFileFlavour != nullptr)
    *hasFileFlavour = false;

  /* 只读遍历：把每个 flavour 的名字记下来。walkFlavours 的 visit 返回
     false 时继续遍历下一个，所以这里永远返回 false —— 不能提前停，
     否则就只看到第一个 flavour。 */
  walkFlavours(flavourData, [&](const std::string& name,
                                const uint8_t* /*data*/, uint32_t /*len*/) {
    if (flavourNames != nullptr)
      flavourNames->push_back(name);
    if (hasFileFlavour != nullptr && IsFileFlavourName(name))
      *hasFileFlavour = true;
    return false;   // 继续遍历
  });
  return true;
}

bool rfb::applePasteboard::hasRtfFlavour(const std::vector<uint8_t>& flavourData)
{
  return walkFlavours(flavourData, [](const std::string& name,
                                      const uint8_t* /*data*/, uint32_t /*len*/) {
    return name == "public.rtf";
  });
}

uint64_t rfb::applePasteboard::fingerprint(const std::vector<uint8_t>& data)
{
  // FNV-1a 64 位：稳定、无依赖、够用于「同一份内容」判定。
  // 不变量 I4 只需比较相等性，不做安全散列。
  uint64_t h = 1469598103934665603ull;
  for (uint8_t b : data) {
    h ^= (uint64_t)b;
    h *= 1099511628211ull;
  }
  return h;
}
