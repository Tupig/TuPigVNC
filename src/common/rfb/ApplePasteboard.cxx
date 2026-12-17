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

// flavour 包的 raw 布局（照抄 PR#88）：
//   u32 组数 (=1)
//     u32 项数 (=1)
//       u32 nameLen + name("public.utf8-plain-text")
//       4 字节保留
//       u32 tagCount (=0)
//       u32 dataLen + data
static std::vector<uint8_t> buildFlavourPayload(const char* flavourName,
                                                const char* data,
                                                uint32_t dataLen)
{
  const uint32_t nameLen = (uint32_t)strlen(flavourName);

  std::vector<uint8_t> out;
  // 尺寸 = 风味数(4) + nameLen(4) + name + 保留(4) + tagCount(4)
  //        + dataLen(4) + data。删掉旧双层实现遗留的多算 4 字节。
  out.resize(4 + 4 + nameLen + 4 + 4 + 4 + dataLen);

  uint8_t* p = out.data();
  // 不变量：flavour 包是单层计数——首字段是风味数，随后直接是
  // nameLen/name/保留/tagCount/dataLen/data。多写一层计数 Mac 会把
  // 第二层当 nameLen（=1）丢弃，整条发送链路作废（上游 PR#88 夹具
  // 「as the Mac writes it」+ 真机双向实测的口径）。
  putU32BE(p, 1); p += 4;                      // 风味数
  putU32BE(p, nameLen); p += 4;                // 名字长度
  memcpy(p, flavourName, nameLen); p += nameLen;
  memset(p, 0, 4); p += 4;                     // 保留
  putU32BE(p, 0); p += 4;                      // tag 数
  putU32BE(p, dataLen); p += 4;                // 数据长度
  if (dataLen > 0)
    memcpy(p, data, dataLen);

  return out;
}

std::vector<uint8_t> rfb::applePasteboard::buildPasteboardText(const char* utf8Text)
{
  const std::vector<uint8_t> raw =
    buildFlavourPayload("public.utf8-plain-text", utf8Text,
                        (uint32_t)strlen(utf8Text));

  // zlib 压缩，**必须 sync flush**：Mac 无视以 final block 结束的流。
  // 所以用 deflateInit + deflate(Z_SYNC_FLUSH)，不用 deflateEnd 前的
  // final block（Z_FINISH）。压缩后追加 4 字节 00 00 ff ff（sync flush
  // 标记），这正是 Z_SYNC_FLUSH 的输出形态。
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

bool rfb::applePasteboard::extractUtf8Text(const std::vector<uint8_t>& flavourData,
                                           std::string* out)
{
  if (out == nullptr)
    return false;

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

      if (name == "public.utf8-plain-text") {
        out->assign((const char*)p + pos, dataLen);
        return true;
      }

      pos += dataLen;
    }
  }

  return false;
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
