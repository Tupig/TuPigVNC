/* Copyright (C) 2006 Constantin Kaplinsky.  All Rights Reserved.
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

//
// PollingScheduler 类。用来决定什么时候开始新一轮轮询，
// 以及开始之前可以睡多久。
// 构造时会告诉它期望的轮询间隔，但为了满足 CPU 占用限制，
// 它可以在两轮之间加时间。
//

#ifndef __POLLINGSCHEDULER_H__
#define __POLLINGSCHEDULER_H__

#include "TimeMillis.h"

class PollingScheduler {

public:

  PollingScheduler(int interval, int maxload = 50);

  // 设置轮询参数。
  void setParameters(int interval, int maxload = 50);

  // 把对象重置到初始状态（还没轮询过）。
  void reset();

  // 检查对象是否活跃（不在初始状态）。
  bool isRunning();

  // 告诉调度器：新一轮轮询刚开始。
  void newPass();

  // 把每次睡觉的时间告诉调度器。
  void sleepStarted();
  void sleepFinished();

  // 这个函数估算离下一轮轮询还有多久。
  int millisRemaining() const;

  // 这个函数告诉你现在能不能开始轮询。
  bool goodTimeToPoll() const;

protected:

  // Parameters.
  int m_interval;
  int m_maxload;

  // 这个布尔标志为 true 时表示我们不轮询屏幕。
  bool m_initialState;

  // 开始当前这轮轮询时存下的时间戳。
  TimeMillis m_passStarted;

  // 当前这轮轮询期望持续多久。
  int m_ratedDuration;

  // 这几个用来统计当前这轮的睡觉时间。
  TimeMillis m_sleepStarted;
  bool m_sleeping;
  int m_sleptThisPass;

  // 环形缓冲：跟踪过去的时序误差。
  int m_errors[8];
  int m_errorSum;
  int m_errorAbsSum;

  // 环形缓冲：跟踪每轮的总时长（干活 + 睡觉）。
  int m_durations[8];
  int m_durationSum;

  // 环形缓冲：跟踪过去的睡觉时间。
  int m_slept[8];
  int m_sleptSum;

  // 所有环形缓冲的下标。
  int m_idx;

  // 轮次计数器。
  int m_count;
};

#endif // __POLLINGSCHEDULER_H__

