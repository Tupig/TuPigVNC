#pragma once

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>

// 仅在单一所有者线程使用；对外跨线程读取须另行同步。
// 这是客户端请求写出到下一帧开始的时间差，不保证两者对应。
class FrameRequestSamples {
public:
  static constexpr std::size_t capacity = 30;
  static constexpr int64_t maxAgeMs = 10000;
  struct Snapshot { unsigned medianMs; unsigned count; };

  void reset() noexcept { samples_ = {}; next_ = 0; pending_ = -1; }
  void request(int64_t nowMs) noexcept { pending_ = nowMs; }
  void frame(int64_t nowMs) noexcept {
    if (pending_ < 0) return;
    const int64_t sent = pending_;
    pending_ = -1;
    const int64_t elapsed = nowMs - sent;
    // 不变量：仅接受 1..5000ms，且样本从请求时刻起超过 10 秒即过期。
    if (elapsed < 1 || elapsed > 5000) return;
    samples_[next_] = {sent, static_cast<unsigned>(elapsed), true};
    next_ = (next_ + 1) % capacity;
  }
  Snapshot snapshot(int64_t nowMs) const noexcept {
    std::array<unsigned, capacity> values{};
    std::size_t count = 0;
    for (const auto& sample : samples_) {
      const int64_t age = nowMs - sample.sentMs;
      if (sample.valid && age >= 0 && age <= maxAgeMs)
        values[count++] = sample.elapsedMs;
    }
    if (count == 0) return {0, 0};
    std::sort(values.begin(), values.begin() + count);
    return {values[(count - 1) / 2], static_cast<unsigned>(count)};
  }
private:
  struct Sample { int64_t sentMs = 0; unsigned elapsedMs = 0; bool valid = false; };
  std::array<Sample, capacity> samples_{};
  std::size_t next_ = 0;
  int64_t pending_ = -1;
};
