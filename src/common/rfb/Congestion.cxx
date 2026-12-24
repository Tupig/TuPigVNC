/* Copyright 2009-2018 Pierre Ossman for Cendio AB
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

/*
 * 这段代码用和 TCP 一样的方式做拥塞控制，免得传输层延迟涨得太离谱。
 * 之所以需要，是因为「缓冲区膨胀」这毛病到现在还是个实实在在的问题。
 *
 * 基本原理是 TCP 拥塞控制（RFC 5618），另外加上 TCP Vegas 算法。
 * 用 Vegas 的原因是我们跑在可靠传输之上，所以需要一个基于延迟的
 * 算法，而不是基于丢包的。代码里还有大量数值插值，因为我们的
 * 测量粒度实在很粗糙。
 *
 * 我们用了个简化版的慢启动，好从空闲状态快速爬起来。不过没有
 * 持久化的阈值，因为噪声太大，靠不住。
 */

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <assert.h>
#include <string.h>
#include <sys/time.h>

#ifdef __linux__
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <linux/sockios.h>
#endif

#include <core/LogWriter.h>
#include <core/time.h>

#include <rfb/Congestion.h>

// 打印拥塞控制内部状态的调试输出
#undef CONGESTION_DEBUG

// 把套接字拥塞窗口的调试轨迹落盘
#undef CONGESTION_TRACE

using namespace rfb;

// 这个窗口能让我们在带宽不错的网络上跑得挺快。
// 要是设得太高，它会很快被压下来并保持低位。
static const unsigned INITIAL_WINDOW = 16384;

// TCP 的最小窗口是 3*MSS。但我们不知道 MSS，就猜 4 KiB
// （实际大概会大一点）。
static const unsigned MINIMUM_WINDOW = 4096;

// Linux 目前的默认最大窗口（4 MiB）。眼下拿它当上限应该还行……
static const unsigned MAXIMUM_WINDOW = 4194304;

// 就算计数值绕回了也要能比较先后
static inline bool isAfter(unsigned a, unsigned b) {
  return a != b && a - b <= UINT_MAX / 2;
}

static core::LogWriter vlog("Congestion");

Congestion::Congestion() :
    lastPosition(0), extraBuffer(0),
    /* 显式转换 = 原来的隐式转换（同值，2026-12-24 修 /W4 警告）。
       -1 赋给 unsigned 得到 UINT_MAX，是上游表示「未测量」的哨兵值，
       不能改成 0 或别的——那会让「还没测过 RTT」和「测出来是 0」混同。 */
    baseRTT((unsigned)-1), congWindow(INITIAL_WINDOW), inSlowStart(true),
    safeBaseRTT((unsigned)-1), measurements(0), minRTT((unsigned)-1),
    minCongestedRTT((unsigned)-1)
{
  gettimeofday(&lastUpdate, nullptr);
  gettimeofday(&lastSent, nullptr);
  memset(&lastPong, 0, sizeof(lastPong));
  gettimeofday(&lastPongArrival, nullptr);
  gettimeofday(&lastAdjustment, nullptr);
}

Congestion::~Congestion()
{
}

void Congestion::updatePosition(unsigned pos)
{
  struct timeval now;
  unsigned idle, delta, consumed;

  gettimeofday(&now, nullptr);

  delta = pos - lastPosition;
  if ((delta > 0) || (extraBuffer > 0))
    lastSent = now;

  // 闲太久了？
  // 用个非常粗糙的 RTO 算法，图个简单
  // FIXME: 应该实现 RFC 2861
  idle = core::msBetween(&lastSent, &now);
  if (idle > 100 && idle > baseRTT*2) {

#ifdef CONGESTION_DEBUG
    vlog.debug("Connection idle for %d ms, resetting congestion control",
               idle);
#endif

  // 关掉拥塞窗口，重新测线路延迟
    if (congWindow > INITIAL_WINDOW)
      congWindow = INITIAL_WINDOW;
    baseRTT = (unsigned)-1;
    measurements = 0;
    gettimeofday(&lastAdjustment, nullptr);
    minRTT = minCongestedRTT = (unsigned)-1;
    inSlowStart = true;
  }

  // 通常我们会处于「缓冲过度」的状态。得估出由此多出来的延迟，
  // 才能把它和「拥塞窗口设错」造成的延迟分开。
  // （不过没有 RTT 测量之前做不了这事）
  if (baseRTT != (unsigned)-1) {
    extraBuffer += delta;
    consumed = core::msBetween(&lastUpdate, &now) * congWindow / baseRTT;
    if (extraBuffer < consumed)
      extraBuffer = 0;
    else
      extraBuffer -= consumed;
  }

  lastPosition = pos;
  lastUpdate = now;
}

void Congestion::sentPing()
{
  struct RTTInfo rttInfo;

  memset(&rttInfo, 0, sizeof(struct RTTInfo));

  gettimeofday(&rttInfo.tv, nullptr);
  rttInfo.pos = lastPosition;
  rttInfo.extra = getExtraBuffer();
  rttInfo.congested = isCongested();

  pings.push_back(rttInfo);
}

void Congestion::gotPong()
{
  struct timeval now;
  struct RTTInfo rttInfo;
  unsigned rtt, delay;

  if (pings.empty())
    return;

  gettimeofday(&now, nullptr);

  rttInfo = pings.front();
  pings.pop_front();

  lastPong = rttInfo;
  lastPongArrival = now;

  rtt = core::msBetween(&rttInfo.tv, &now);
  if (rtt < 1)
    rtt = 1;

  // 通过跟踪「见过的最小延迟」来估线路延迟
  if (rtt < baseRTT)
    safeBaseRTT = baseRTT = rtt;

  // 上一次调整之前发出的 ping 没意义，
  // 它们测的不是当前拥塞窗口
  if (core::isBefore(&rttInfo.tv, &lastAdjustment))
    return;

  // 估算缓冲过载多出来的延迟（见上文）
  delay = rttInfo.extra * baseRTT / congWindow;
  if (delay < rtt)
    rtt -= delay;
  else
    rtt = 1;

  // 延迟比线路延迟还小，说明我们把拥塞窗口估低了。具体低多少
  // 没法确定，那就当缓冲延迟是零。
  if (rtt < baseRTT)
    rtt = baseRTT;

  // 记下见过的最小延迟（希望能把抖动滤掉），剩下的交给
  // 拥塞控制自己处理。
  //
  // 注意：我们基于延迟而不是基于丢包，所以就算 pong 不是被当前
  //       窗口限住的（即「拥塞」状态下发的），也得看它。否则
  //       应用不把拥塞窗口撑爆，我们就发现不了拥塞在加剧。
  if (rtt < minRTT)
    minRTT = rtt;
  if (rttInfo.congested) {
    if (rtt < minCongestedRTT)
      minCongestedRTT = rtt;
  }

  measurements++;
  updateCongestion();
}

bool Congestion::isCongested()
{
  if (getInFlight() < congWindow)
    return false;

  return true;
}

int Congestion::getUncongestedETA()
{
  unsigned targetAcked;

  const struct RTTInfo* prevPing;
  unsigned eta, elapsed;
  unsigned etaNext, delay;

  std::list<struct RTTInfo>::const_iterator iter;

  targetAcked = lastPosition - congWindow;

  // 简单情况？
  if (isAfter(lastPong.pos, targetAcked))
    return 0;

  // 还没有测量值？
  if (baseRTT == (unsigned)-1)
    return -1;

  prevPing = &lastPong;
  eta = 0;
  elapsed = core::msSince(&lastPongArrival);

  // 顺着 ping 队列走一遍，看看我们在等哪个 pong 才能进入
  // 不拥塞的状态

  for (iter = pings.begin(); ;++iter) {
    struct RTTInfo curPing;

  // 如果没有在等某个能清掉拥塞状态的 pong，那就只能假想
  // 「最后一次位置更新之后马上发过一个 ping」，以此估算最后一段。
    if (iter == pings.end()) {
      curPing.tv = lastUpdate;
      curPing.pos = lastPosition;
      curPing.extra = extraBuffer;
    } else {
      curPing = *iter;
    }

    etaNext = core::msBetween(&prevPing->tv, &curPing.tv);
  // 补偿缓冲延迟
    delay = curPing.extra * baseRTT / congWindow;
    etaNext += delay;
    delay = prevPing->extra * baseRTT / congWindow;
    if (delay >= etaNext)
      etaNext = 0;
    else
      etaNext -= delay;

    // Found it?
    if (isAfter(curPing.pos, targetAcked)) {
      eta += etaNext * (curPing.pos - targetAcked) / (curPing.pos - prevPing->pos);
      if (elapsed > eta)
        return 0;
      else
        return eta - elapsed;
    }

    assert(iter != pings.end());

    eta += etaNext;
    prevPing = &*iter;
  }
}

size_t Congestion::getBandwidth()
{
  size_t bandwidth;

  // 还没有测量值？就猜 RTT 60 毫秒
  if (safeBaseRTT == (unsigned)-1)
    bandwidth = congWindow * 1000 / 60;
  else
    bandwidth = congWindow * 1000 / safeBaseRTT;

  // 还在探测，那就猜实际带宽是「当前估计」和「下一个估计」的
  // 中间值（慢启动每次翻倍）
  if (inSlowStart)
    bandwidth = bandwidth + bandwidth / 2;

  return bandwidth;
}

void Congestion::debugTrace(const char* filename, int fd)
{
  (void)filename;
  (void)fd;
#ifdef CONGESTION_TRACE
#ifdef __linux__
  FILE *f;
  f = fopen(filename, "ab");
  if (f != nullptr) {
    struct tcp_info info;
    int buffered;
    socklen_t len;
    len = sizeof(info);
    if ((getsockopt(fd, IPPROTO_TCP,
                    TCP_INFO, &info, &len) == 0) &&
        (ioctl(fd, SIOCOUTQ, &buffered) == 0)) {
      struct timeval now;
      gettimeofday(&now, nullptr);
      fprintf(f, "%u.%06u,%u,%u,%u,%u\n",
              (unsigned)now.tv_sec, (unsigned)now.tv_usec,
              congWindow, info.tcpi_snd_cwnd * info.tcpi_snd_mss,
              getInFlight(), buffered);
    }
    fclose(f);
  }
#endif
#endif
}

unsigned Congestion::getExtraBuffer()
{
  unsigned elapsed;
  unsigned consumed;

  if (baseRTT == (unsigned)-1)
    return 0;

  elapsed = core::msSince(&lastUpdate);
  consumed = elapsed * congWindow / baseRTT;

  if (consumed >= extraBuffer)
    return 0;
  else
    return extraBuffer - consumed;
}

unsigned Congestion::getInFlight()
{
  struct RTTInfo nextPong;
  unsigned etaNext, delay, elapsed, acked;

  // 简单情况？
  if (lastPosition == lastPong.pos)
    return 0;

  // 还没有测量值？
  if (baseRTT == (unsigned)-1) {
    if (!pings.empty())
      return lastPosition - pings.front().pos;
    return 0;
  }

  // 如果没在等任何 pong，那就假想「最后一次位置更新之后马上
  // 发过一个 ping」，以此估算
  // update.
  if (pings.empty()) {
    nextPong.tv = lastUpdate;
    nextPong.pos = lastPosition;
    nextPong.extra = extraBuffer;
  } else {
    nextPong = pings.front();
  }

  // 先估出到底有多少字节完整过去了。看下一个该到的 ping，
  // 算出它应该落后多少，然后对位置做插值。

  etaNext = core::msBetween(&lastPong.tv, &nextPong.tv);
  // 补偿缓冲延迟
  delay = nextPong.extra * baseRTT / congWindow;
  etaNext += delay;
  delay = lastPong.extra * baseRTT / congWindow;
  if (delay >= etaNext)
    etaNext = 0;
  else
    etaNext -= delay;

  elapsed = core::msSince(&lastPongArrival);

  // pong 随时该到了。乐观一点，就当它的值现在就能用。
  if (etaNext <= elapsed)
    acked = nextPong.pos;
  else {
    acked = lastPong.pos;
    acked += (nextPong.pos - lastPong.pos) * elapsed / etaNext;
  }

  return lastPosition - acked;
}

void Congestion::updateCongestion()
{
  unsigned diff;

  // 至少要三个测量值才不会被噪声带偏
  if (measurements < 3)
    return;

  assert(minRTT >= baseRTT);
  assert(minCongestedRTT >= baseRTT);

  // 目标是让拥塞窗口稍微偏大一点，因为「刚刚好」的窗口和
  // 「偏小」的窗口区分不出来。换算过来就是允许几毫秒的额外延迟。

  diff = minRTT - baseRTT;

  if (diff > 100 && diff > baseRTT/2) {
  // 我们检测不到丢包，那就认定「延迟暴涨」就是丢包。
  // 调窗口，然后直接进入拥塞避免。
#ifdef CONGESTION_DEBUG
    vlog.debug("Latency spike! Backing off...");
#endif
    congWindow = congWindow * baseRTT / minRTT;
    inSlowStart = false;
  } else if (inSlowStart) {
  // 慢启动。在看到拥塞之前都激进地涨。

    if (diff > 25) {
  // 延迟涨上去了，就认为撞上限了，该退出慢启动、
  // 切到拥塞避免
      congWindow = congWindow * baseRTT / minRTT;
      inSlowStart = false;
    } else {
  // 除非真的把整个拥塞窗口用满了，否则涨是不安全的，
  // 所以这儿看的是 minCongestedRTT 而不是 minRTT

      diff = minCongestedRTT - baseRTT;
      if (diff < 25)
        congWindow *= 2;
    }
  } else {
    // Congestion avoidance (VEGAS)

    if (diff > 50) {
  // 稍微有点快
      congWindow -= 4096;
    } else {
  // 只检查「拥塞」状态下的 pong，看窗口是不是太小了。

      diff = minCongestedRTT - baseRTT;

      if (diff < 5) {
  // 太慢太多
        congWindow += 8192;
      } else if (diff < 25) {
        // Too slow
        congWindow += 4096;
      }
    }
  }

  if (congWindow < MINIMUM_WINDOW)
    congWindow = MINIMUM_WINDOW;
  if (congWindow > MAXIMUM_WINDOW)
    congWindow = MAXIMUM_WINDOW;

#ifdef CONGESTION_DEBUG
  vlog.debug("RTT: %d/%d ms (%d ms), Window: %d KiB, Bandwidth: %g Mbps%s",
             minRTT, minCongestedRTT, baseRTT, congWindow / 1024,
             congWindow * 8.0 / baseRTT / 1000.0,
             inSlowStart ? " (slow start)" : "");
#endif

  measurements = 0;
  gettimeofday(&lastAdjustment, nullptr);
  minRTT = minCongestedRTT = (unsigned)-1;
}

