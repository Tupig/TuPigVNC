/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011-2019 Pierre Ossman for Cendio AB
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
// time.h - 时间辅助函数
//

#ifndef __CORE_TIME_H__
#define __CORE_TIME_H__

#include <limits.h>

struct timeval;

namespace core {

  // secsToMillis() 把秒换成毫秒，并且会截断，避免
  //   回绕之后变成负数
  inline int secsToMillis(int secs) {
    return (secs < 0 || secs > (INT_MAX/1000) ? INT_MAX : secs * 1000);
  }

  // 返回两个时间点之间过去了多少毫秒。
  unsigned msBetween(const struct timeval *first,
                     const struct timeval *second);

  // 返回从指定时间点到现在过去了多少毫秒。
  unsigned msSince(const struct timeval *then);

  // 返回距离指定时间点还有多少毫秒。
  unsigned msUntil(const struct timeval *then);

  // 如果 first 发生在 second 之前就返回 true
  bool isBefore(const struct timeval *first,
                const struct timeval *second);

  // 返回一个新的 timeval，比给定的时间点晚
  // 指定毫秒数
  struct timeval addMillis(struct timeval inTime, int millis);
}

#endif
