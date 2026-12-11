/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011-2023 Pierre Ossman <ossman@cendio.se> for Cendio AB
 *
 * 本项目已决定不做多语言（2026-12-11 拍板）：gettext 体系整体移除，
 * 提示与日志直接写中文字符串。保留此头文件只为兼容既有 include，
 * _() 等宏恒等展开，不含任何翻译逻辑。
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

#ifndef __RFB_I18N_H__
#define __RFB_I18N_H__

#define _(String) String
#define C_(Context, String) String
#define N_(String) String
#define NC_(Context, String) String

#endif
