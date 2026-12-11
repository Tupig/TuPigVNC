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

#ifndef __RFB_CONGESTION_H__
#define __RFB_CONGESTION_H__

#include <list>

namespace rfb {
  class Congestion {
  public:
    Congestion();
    ~Congestion();

  // updatePosition() 记下当前流的位置，可以而且应该勤调。
    void updatePosition(unsigned pos);

  // 在发出的流里打标记时，必须调 sentPing()。收到这个标记的
  // 响应时，必须调 gotPong()。
    void sentPing();
    void gotPong();

  // isCongested() 判断传输层当前是否拥塞，或者还能不能多送点数据。
    bool isCongested();

  // getUncongestedETA() 返回还有多少毫秒传输层就不拥塞了。不拥塞时
  // 返回 0，不知道什么时候能不拥塞时返回 -1。
    int getUncongestedETA();

  // getBandwidth() 返回当前带宽估计值，单位是字节
    // per second.
    size_t getBandwidth();

  // debugTrace() 把当前拥塞窗口，以及底层 TCP 层的拥塞窗口，
  // 写到指定的地方
    // file
    void debugTrace(const char* filename, int fd);

  protected:
    unsigned getExtraBuffer();
    unsigned getInFlight();

    void updateCongestion();

  private:
    unsigned lastPosition;
    unsigned extraBuffer;
    struct timeval lastUpdate;
    struct timeval lastSent;

    unsigned baseRTT;
    unsigned congWindow;
    bool inSlowStart;

    unsigned safeBaseRTT;

    struct RTTInfo {
      struct timeval tv;
      unsigned pos;
      unsigned extra;
      bool congested;
    };

    std::list<struct RTTInfo> pings;

    struct RTTInfo lastPong;
    struct timeval lastPongArrival;

    int measurements;
    struct timeval lastAdjustment;
    unsigned minRTT, minCongestedRTT;
  };
}

#endif
