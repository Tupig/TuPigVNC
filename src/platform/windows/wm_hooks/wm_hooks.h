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

// -=- wm_hooks.h
//
// 窗口消息钩子动态链接库
//
// 这个接口给 rfb_win32 里的 WMHooks 类用，用来挂住桌面上的窗口，
// 接收它们变化的通知。
// state.

#ifndef __WM_HOOKS_H__
#define __WM_HOOKS_H__

#include <windows.h>

#define DLLEXPORT __declspec(dllexport)

extern "C"
{
  //
  // -=- Display hook message types
  //

  DLLEXPORT UINT WM_Hooks_WindowChanged();
  DLLEXPORT UINT WM_Hooks_WindowBorderChanged();
  DLLEXPORT UINT WM_Hooks_WindowClientAreaChanged();
  DLLEXPORT UINT WM_Hooks_RectangleChanged();
  DLLEXPORT UINT WM_Hooks_CursorChanged();

  //
  // -=- Display update hooks
  //

// - WM_Hooks_Install
// 把当前线程加进「接收显示变化通知」的线程列表。
// thread 为 NULL 表示挂整个显示。thread 非 NULL 表示只挂指定线程。
// 每个线程同时只能注册一个钩子。
// 线程已经挂了钩子、或者挂不上、或者别的错误，调用会失败（返回 FALSE）。

  DLLEXPORT BOOL WM_Hooks_Install(DWORD owner, DWORD thread);

// - WM_Hooks_Remove
// 移除当前线程挂的钩子。
// 返回值表示移除过程中有没有出岔子，出了的话以后可能有问题。

  DLLEXPORT BOOL WM_Hooks_Remove(DWORD owner);

  //
  // -=- User input hooks
  //

// - WM_Hooks_EnableRealInputs
// 传 TRUE 启用「真实」输入，否则禁用。

  DLLEXPORT BOOL WM_Hooks_EnableRealInputs(BOOL pointer, BOOL keyboard);

// - WM_Hooks_EnableSynthInputs
// 传 TRUE 启用合成输入，否则禁用。

  DLLEXPORT BOOL WM_Hooks_EnableSynthInputs(BOOL pointer, BOOL keyboard);

  //
  // -=- Cursor shape hooking
  //

// - WM_Hooks_EnableCursorShape
// 传 TRUE 的话，光标形状变化时钩子会发通知
  // changes.

  DLLEXPORT BOOL WM_Hooks_EnableCursorShape(BOOL enable);

#ifdef _DEBUG
// - WM_Hooks_SetDiagnosticRange
// 选一段消息范围，钩子活跃时报告这些消息
  DLLEXPORT void WM_Hooks_SetDiagnosticRange(UINT min, UINT max);
  DLLEXPORT UINT WM_Hooks_Diagnostic();
#endif

}

#endif // __WM_HOOKS_H__
