/* Copyright 2020 Alex Tanskanen for Cendio AB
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
 * Based on xf86-input-evdev
 *
 * Copyright 1990,91 by Thomas Roell, Dinkelscherben, Germany.
 * Copyright 1993 by David Dawes <dawes@xfree86.org>
 * Copyright 2002 by SuSE Linux AG, Author: Egbert Eich
 * Copyright 1994-2002 by The XFree86 Project, Inc.
 * Copyright 2002 by Paul Elliott
 * (Ported from xf86-input-mouse, above copyrights taken from there)
 * Copyright © 2008 University of South Australia
 *
 * Permission to use, copy, modify, distribute, and sell this software
 * and its documentation for any purpose is hereby granted without
 * fee, provided that the above copyright notice appear in all copies
 * and that both that copyright notice and this permission notice
 * appear in supporting documentation, and that the name of the authors
 * not be used in advertising or publicity pertaining to distribution of the
 * software without specific, written prior permission.  The authors make no
 * representations about the suitability of this software for any
 * purpose.  It is provided "as is" without express or implied
 * warranty.
 *
 * THE AUTHORS DISCLAIM ALL WARRANTIES WITH REGARD TO THIS SOFTWARE,
 * INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS, IN
 * NO EVENT SHALL THE AUTHORS BE LIABLE FOR ANY SPECIAL, INDIRECT OR
 * CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS
 * OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF CONTRACT,
 * NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN
 * CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
 *
 */

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <assert.h>

#include <stdexcept>

#include <core/Configuration.h>
#include <core/i18n.h>

#include "parameters.h"
#include "EmulateMB.h"

/*
 * 我们来给三键模拟搭个简单的有限状态机：
 *
 * 我们跟踪 1 号和 3 号键（左键和右键）。一共 11 个状态：
 *   0 ground            - 初始状态
 *   1 delayed left      - 左键按下，等右键
 *   2 delayed right     - 右键按下，等左键
 *   3 pressed middle    - 左右都按下，已发出模拟中键
 *   4 pressed left      - 左键按下并已发出
 *   5 pressed right     - 右键按下并已发出
 *   6 released left     - 模拟中键之后松开左键
 *   7 released right    - 模拟中键之后松开右键
 *   8 repressed left    - 松开左键之后又按下左键
 *   9 repressed right   - 松开右键之后又按下右键
 *  10 pressed both      - 两个都按下，但不模拟中键
 *
 * 每个状态下，都要处理下面这些事件：
 *   0: 没有键按下
 *   1: 左键按下
 *   2: 右键按下
 *   3: 两个键都按下
 *   4: emulate3Timeout 超时了但按键状态没变
 * 注意按键事件不是增量，而是「当前按下的是哪些键」。有可能（鼠标硬件
 * 就这么干）从「左键按下」直接跳到「右键按下」，中间什么都没发生，
 * 所以所有情况都得处理。
 *
 * 一个处理项由三个值组成：
 *   0: action1
 *   1: action2
 *   2: 新的模拟状态
 *
 * action > 0: 按键按下
 * action = 0: 什么都不做
 * action < 0: 按键松开
 *
 * 每段前面的注释是当前的模拟状态。
 * 右边的注释形式是
 *      <按键状态> (<事件>) -> <新的模拟状态>
 * 应该读作
 *      如果按键处于 <按键状态>，就产生 <事件>，然后转到
 *      <新的模拟状态>。
 */
static const signed char stateTab[11][5][3] = {
/* 0 ground */
  {
    {  0,  0,  0 },   /* nothing -> ground (no change) */
    {  0,  0,  1 },   /* left -> delayed left */
    {  0,  0,  2 },   /* right -> delayed right */
    {  2,  0,  3 },   /* left & right (middle press) -> pressed middle */
    {  0,  0, -1 }    /* timeout N/A */
  },
/* 1 延迟左键 */
  {
    {  1, -1,  0 },   /* nothing (left event) -> ground */
    {  0,  0,  1 },   /* left -> delayed left (no change) */
    {  1, -1,  2 },   /* right (left event) -> delayed right */
    {  2,  0,  3 },   /* left & right (middle press) -> pressed middle */
    {  1,  0,  4 },   /* timeout (left press) -> pressed left */
  },
/* 2 延迟右键 */
  {
    {  3, -3,  0 },   /* nothing (right event) -> ground */
    {  3, -3,  1 },   /* left (right event) -> delayed left (no change) */
    {  0,  0,  2 },   /* right -> delayed right (no change) */
    {  2,  0,  3 },   /* left & right (middle press) -> pressed middle */
    {  3,  0,  5 },   /* timeout (right press) -> pressed right */
  },
/* 3 按下中键 */
  {
    { -2,  0,  0 },   /* nothing (middle release) -> ground */
    {  0,  0,  7 },   /* left -> released right */
    {  0,  0,  6 },   /* right -> released left */
    {  0,  0,  3 },   /* left & right -> pressed middle (no change) */
    {  0,  0, -1 },   /* timeout N/A */
  },
/* 4 按下左键 */
  {
    { -1,  0,  0 },   /* nothing (left release) -> ground */
    {  0,  0,  4 },   /* left -> pressed left (no change) */
    { -1,  0,  2 },   /* right (left release) -> delayed right */
    {  3,  0, 10 },   /* left & right (right press) -> pressed both */
    {  0,  0, -1 },   /* timeout N/A */
  },
/* 5 按下右键 */
  {
    { -3,  0,  0 },   /* nothing (right release) -> ground */
    { -3,  0,  1 },   /* left (right release) -> delayed left */
    {  0,  0,  5 },   /* right -> pressed right (no change) */
    {  1,  0, 10 },   /* left & right (left press) -> pressed both */
    {  0,  0, -1 },   /* timeout N/A */
  },
/* 6 松开左键 */
  {
    { -2,  0,  0 },   /* nothing (middle release) -> ground */
    { -2,  0,  1 },   /* left (middle release) -> delayed left */
    {  0,  0,  6 },   /* right -> released left (no change) */
    {  1,  0,  8 },   /* left & right (left press) -> repressed left */
    {  0,  0, -1 },   /* timeout N/A */
  },
/* 7 松开右键 */
  {
    { -2,  0,  0 },   /* nothing (middle release) -> ground */
    {  0,  0,  7 },   /* left -> released right (no change) */
    { -2,  0,  2 },   /* right (middle release) -> delayed right */
    {  3,  0,  9 },   /* left & right (right press) -> repressed right */
    {  0,  0, -1 },   /* timeout N/A */
  },
/* 8 重新按下左键 */
  {
    { -2, -1,  0 },   /* nothing (middle release, left release) -> ground */
    { -2,  0,  4 },   /* left (middle release) -> pressed left */
    { -1,  0,  6 },   /* right (left release) -> released left */
    {  0,  0,  8 },   /* left & right -> repressed left (no change) */
    {  0,  0, -1 },   /* timeout N/A */
  },
/* 9 重新按下右键 */
  {
    { -2, -3,  0 },   /* nothing (middle release, right release) -> ground */
    { -3,  0,  7 },   /* left (right release) -> released right */
    { -2,  0,  5 },   /* right (middle release) -> pressed right */
    {  0,  0,  9 },   /* left & right -> repressed right (no change) */
    {  0,  0, -1 },   /* timeout N/A */
  },
/* 10 两个都按下 */
  {
    { -1, -3,  0 },   /* nothing (left release, right release) -> ground */
    { -3,  0,  4 },   /* left (right release) -> pressed left */
    { -1,  0,  5 },   /* right (left release) -> pressed right */
    {  0,  0, 10 },   /* left & right -> pressed both (no change) */
    {  0,  0, -1 },   /* timeout N/A */
  },
};

EmulateMB::EmulateMB()
  : state(0), emulatedButtonMask(0), timer(this)
{
}

void EmulateMB::filterPointerEvent(const core::Point& pos,
                                   uint16_t buttonMask)
{
  int btstate;
  int action1, action2;
  int lastState;

  // 模拟设置关掉的话，事件直接透传
  if (!emulateMiddleButton) {
     sendPointerEvent(pos, buttonMask);
     return;
  }

  lastButtonMask = buttonMask;
  lastPos = pos;

  btstate = 0;

  if (buttonMask & 0x1)
    btstate |= 0x1;

  if (buttonMask & 0x4)
    btstate |= 0x2;

  if ((state > 10) || (state < 0))
    throw std::runtime_error(_("Invalid state for 3 button emulation"));

  action1 = stateTab[state][btstate][0];

  if (action1 != 0) {
    // 有些按下是延迟的，这意味着得检查是不是这种情况，
    // 并发送「事件最初发生在哪儿」对应的位置
    if ((stateTab[state][4][2] >= 0) && action1 > 0)
      // 我们有个超时状态和一个按键按下（延迟按下），
      // 离开超时状态时永远用原位置，
      // 不管超时到底有没有触发
      sendAction(origPos, buttonMask, action1);
    else
      // 普通的非延迟事件
      sendAction(pos, buttonMask, action1);
  }

  action2 = stateTab[state][btstate][1];

  // 我们这个状态机里，action2 总是在松键时出现，
  // 但要是这点变了，action2 得跟着处理
  if (action2 != 0) {
    if ((stateTab[state][4][2] >= 0) && action2 > 0)
      sendAction(origPos, buttonMask, action2);
    else
      // 普通的非延迟事件
      sendAction(pos, buttonMask, action2);
  }

  // 就算没有任何动作，也还得发一个指针移动事件。
  // 但定时器跑着的时候，我们**所有**事件都压着，连移动都不发。
  // 指针的真实位置等定时器到点、或者被放弃时才发。
  if ((action1 == 0) && (action2 == 0) && !timer.isStarted()) {
    buttonMask = createButtonMask(buttonMask);
    sendPointerEvent(pos, buttonMask);
  }

  lastState = state;
  state = stateTab[state][btstate][2];

  if (lastState != state) {
    timer.stop();

    if (stateTab[state][4][2] >= 0) {
      // 得把原始位置存下来，
      // 这样拖拽才是从正确的位置开始的
      origPos = pos;
      timer.start(50);
    }
  }
}

void EmulateMB::handleTimeout(core::Timer* t)
{
  int action1, action2;
  uint16_t buttonMask;

  if (&timer != t)
    return;

  if ((state > 10) || (state < 0))
    throw std::runtime_error(_("Invalid state for 3 button emulation"));

  // 没有超时动作时，超时不该触发
  assert(stateTab[state][4][2] >= 0);

  action1 = stateTab[state][4][0];
  if (action1 != 0)
    sendAction(origPos, lastButtonMask, action1);

  action2 = stateTab[state][4][1];
  if (action2 != 0)
    sendAction(origPos, lastButtonMask, action2);

  buttonMask = lastButtonMask;

  // 等超时的时候不发指针移动事件。但位置不能不同步，
  // 所以指针动了的话，得在这儿把最新位置发出去。
  if (origPos != lastPos) {
    buttonMask = createButtonMask(buttonMask);
    sendPointerEvent(lastPos, buttonMask);
  }

  state = stateTab[state][4][2];
}

void EmulateMB::sendAction(const core::Point& pos,
                           uint16_t buttonMask, int action)
{
  assert(action != 0);

  if (action < 0)
    emulatedButtonMask &= ~(1 << ((-action) - 1));
  else
    emulatedButtonMask |= (1 << (action - 1));

  buttonMask = createButtonMask(buttonMask);
  sendPointerEvent(pos, buttonMask);
}

int EmulateMB::createButtonMask(uint16_t buttonMask)
{
  // 把掩码里左键和右键清掉
  buttonMask &= ~0x5;

  // 按动作设置左键和右键
  return buttonMask |= emulatedButtonMask;
}
