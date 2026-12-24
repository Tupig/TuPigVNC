/* Copyright 2011 Pierre Ossman for Cendio AB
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
#ifndef __RFB_FENCETYPES_H__
#define __RFB_FENCETYPES_H__

#include <stdint.h>

namespace rfb {
  const uint32_t fenceFlagBlockBefore = 1<<0;
  const uint32_t fenceFlagBlockAfter  = 1<<1;
  const uint32_t fenceFlagSyncNext    = 1<<2;

  /*
   * ⚠️ 这里用 1u 而不是 1（2026-12-24 修 /W4 警告）：
   * `1 << 31` 在 int 上是**溢出**（int 装不下 0x80000000，是 UB）；
   * 写成 1u<<31 由无符号运算得出，值仍是 0x80000000，**完全相同**。
   * 这不只是消警告——原来的写法在 MSVC 上恰好不出错，
   * 但换个编译器/优化级别就可能出问题。
   */
  const uint32_t fenceFlagRequest     = 1u<<31;

  const uint32_t fenceFlagsSupported  = (fenceFlagBlockBefore |
                                         fenceFlagBlockAfter |
                                         fenceFlagSyncNext |
                                         fenceFlagRequest);
}

#endif
