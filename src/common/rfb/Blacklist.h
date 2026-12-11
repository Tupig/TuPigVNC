/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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
// Blacklist.h - 处理被拉黑的实体。
// 就是维护一张表，把字符串映射到时间信息，包括这个条目被拉黑过
// 多少次，以及下次什么时候该给它「缓刑」（比如允许这台主机连进来，
// 失败了就重新拉黑）。
//

#ifndef __RFB_BLACKLIST_H__
#define __RFB_BLACKLIST_H__

#include <time.h>

#include <map>
#include <string>

namespace rfb {

  //
  // -=- Blacklist handler
  //
// 参数包括一个阈值和一个超时。超过阈值就把该主机拉黑，
// 超时之后重新考虑它。
  //
// 阈值的意思是：isBlackmarked 被调这么多次之后才开始返回 true。
  //
// 超时的意思是：过了这么多秒之后，下一次 isBlackmarked 会返回 false。
// 同时超时时间翻倍，所以后面几次调用还会失败，直到超时再次到期，
// 或者 clearBlackmark 被调用。
  //
// 调 clearBlackMark 时，对应条目会被彻底删掉，于是下一次
// isBlackmarked 调用就返回 false。

// 已知 bug：客户端可以一直发被拒的请求，把超时越推越长。要是这么
// 干上 30 年，超时可能会绕回来变成一个很小的值。

// 这个类**不是**线程安全的！

  class Blacklist {
  public:
    Blacklist();
    ~Blacklist();

    bool isBlackmarked(const char* name);
    void clearBlackmark(const char* name);

  protected:
    struct BlacklistInfo {
      int marks;
      time_t added;
      time_t blockUntil;
      unsigned int blockTimeout;
    };
    typedef std::map<std::string,BlacklistInfo> BlacklistMap;
    BlacklistMap blm;
  };

}

#endif

