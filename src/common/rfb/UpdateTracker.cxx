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

// -=- rfbUpdateTracker.cpp
//
// 跟踪更新过的区域，还有一个区域拷贝事件
//

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <core/LogWriter.h>

#include <rfb/UpdateTracker.h>

using namespace rfb;

static core::LogWriter vlog("UpdateTracker");


// -=- ClippingUpdateTracker

void ClippingUpdateTracker::add_changed(const core::Region& region)
{
  ut->add_changed(region.intersect(clipRect));
}

void ClippingUpdateTracker::add_copied(const core::Region& dest,
                                       const core::Point& delta)
{
  // 把目标裁剪到显示区域内
  core::Region clipdest = dest.intersect(clipRect);
  if (clipdest.is_empty())  return;

  // 把源裁剪到屏幕内
  core::Region tmp = clipdest;
  tmp.translate(delta.negate());
  tmp.assign_intersect(clipRect);
  if (!tmp.is_empty()) {
  // 把源平移回目标区域的坐标系
    tmp.translate(delta);

  // 把拷贝区域传给子跟踪器
    ut->add_copied(tmp, delta);
  }

  // 把刚才不得不裁掉的那些位加进「已变更」区域
  tmp = clipdest.subtract(tmp);
  if (!tmp.is_empty())
    ut->add_changed(tmp);
}

// SimpleUpdateTracker

SimpleUpdateTracker::SimpleUpdateTracker() {
}

SimpleUpdateTracker::~SimpleUpdateTracker() {
}

void SimpleUpdateTracker::add_changed(const core::Region& region)
{
  changed.assign_union(region);
}

void SimpleUpdateTracker::add_copied(const core::Region& dest,
                                     const core::Point& delta)
{
  // 有活干吗？
  if (dest.is_empty()) return;

  // 算一下这次拷贝能不能当成上一次的延续
  core::Region src = dest;
  src.translate(delta.negate());
  core::Region overlap = src.intersect(copied);

  if (overlap.is_empty()) {
  // 没有重叠

    core::Rect newbr = dest.get_bounding_rect();
    core::Rect oldbr = copied.get_bounding_rect();
    if (oldbr.area() > newbr.area()) {
  // 旧的 copyrect 大概更大，用它
      changed.assign_union(dest);
    } else {
  // 新的 copyrect 大概更大
  // 用新的
  // 但注意别把还需要更新的东西拷过去
      core::Region invalid_src = src.intersect(changed);
      invalid_src.translate(delta);
      changed.assign_union(invalid_src);
      changed.assign_union(copied);
      copied = dest;
      copy_delta = delta;
    }
    return;
  }

  core::Region invalid_src = overlap.intersect(changed);
  invalid_src.translate(delta);
  changed.assign_union(invalid_src);
  
  overlap.translate(delta);

  core::Region nonoverlapped_copied = dest.union_(copied).subtract(overlap);
  changed.assign_union(nonoverlapped_copied);

  copied = overlap;
  copy_delta = copy_delta.translate(delta);

  return;
}

void SimpleUpdateTracker::subtract(const core::Region& region)
{
  copied.assign_subtract(region);
  changed.assign_subtract(region);
}

void SimpleUpdateTracker::getUpdateInfo(UpdateInfo* info,
                                        const core::Region& clip)
{
  copied.assign_subtract(changed);
  info->changed = changed.intersect(clip);
  info->copied = copied.intersect(clip);
  info->copy_delta = copy_delta;
}

void SimpleUpdateTracker::copyTo(UpdateTracker* to) const {
  if (!copied.is_empty())
    to->add_copied(copied, copy_delta);
  if (!changed.is_empty())
    to->add_changed(changed);
}
