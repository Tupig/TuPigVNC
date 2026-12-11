/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2018-2024 Pierre Ossman for Cendio AB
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

#ifndef __CORE_TIMER_H__
#define __CORE_TIMER_H__

#include <list>
#include <sys/time.h>

namespace core {

  /* Timer

     跨平台的超时处理。调用方给每个 Timer 实例传一个 Callback 实现，
     超时到点后就用「超时的那个 Timer 实例」的指针回调它。

     Timer 的静态方法由应用主循环调用：既用来派发已经到点的 Timer
     回调，也用来算出在 select() 里该等多久才到下一个超时。

     需要被继承的类最好用 MethodTimer，它能直接调类上的某个方法，
     避免子类化时和基类的回调撞名。
  */

  struct Timer {

    struct Callback {
      // handleTimeout
      //   传进来的是超时的那个 Timer 指针。处理函数返回 true 就把
      //   这个 Timer 重置并继续跑，隔一个间隔后再超时一次。
      //   返回 false 就取消这个 Timer。
      virtual void handleTimeout(Timer* t) = 0;

      virtual ~Callback() {}
    };

    // checkTimeouts()
    //   派发所有到点的 Timer，并返回距离下一个 Timer 超时还有多少
    //   毫秒。没有排队的 Timer 时返回 -1。
    static int checkTimeouts();

    // getNextTimeout()
    //   只返回距离下一个超时还有多少毫秒，不派发任何到点的 Timer。
    //   没有排队的 Timer 时返回 -1。
    static int getNextTimeout();

    // 用指定的回调处理器创建 Timer
    Timer(Callback* cb_) {cb = cb_;}
    ~Timer() {stop();}

    // start()
    //   启动定时器，指定毫秒数后超时。如果定时器已经在跑，会先隐式
    //   取消再重新开始。
    void start(int timeoutMs_);

    // repeat()
    //   以上次超时的时间点为基准重新计时，让周期定时器不会因为处理
    //   延迟而累积漂移。可以指定新间隔，不指定就沿用上一次的间隔。
    void repeat(int timeoutMs_=-1);

    // stop()
    //   取消定时器。
    void stop();

    // isStarted()
    //   判断定时器是不是已经启动。
    bool isStarted();

    // getTimeoutMs()
    //   返回上一次用过的超时值（如果有）。通常配合 isStarted() 来拿
    //   当前生效的超时值。
    int getTimeoutMs();

    // getRemainingMs()
    //   返回距离 Timer 超时还有多少毫秒。只对正在跑的定时器有效。
    int getRemainingMs();

    // isBefore()
    //   判断这个 Timer 会不会在指定时间之前超时。
    bool isBefore(timeval other);

  protected:
    timeval dueTime, lastDueTime;
    int timeoutMs;
    Callback* cb;

    static void insertTimer(Timer* t);
    // 当前在跑的 Timer 列表，按距离超时的剩余时间排序。
    static std::list<Timer*> pending;
  };

  template<class T> class MethodTimer
    : public Timer, public Timer::Callback {
  public:
    MethodTimer(T* obj_, void (T::*cb_)(Timer*))
      : Timer(this), obj(obj_), cb(cb_) {}

    void handleTimeout(Timer* t) override { return (obj->*cb)(t); }

  private:
    T* obj;
    void (T::*cb)(Timer*);
  };

};

#endif
