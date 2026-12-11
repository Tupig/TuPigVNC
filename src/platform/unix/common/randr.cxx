/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2009-2017 Pierre Ossman for Cendio AB
 * Copyright 2018 Peter Astrand <astrand@cendio.se> for Cendio AB
 * Copyright 2014 Brian P. Hinz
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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <stdlib.h>

#include <unixcommon.h>

#include <core/LogWriter.h>
#include <core/i18n.h>

#include <rfb/screenTypes.h>
#include <rfb/ScreenSet.h>

#include <RandrGlue.h>

static core::LogWriter vlog("RandR");

static int ResizeScreen(bool dryrun, int fb_width, int fb_height,
                        std::set<unsigned int>* disabledOutputs)
{
  vlog.debug("Resizing screen framebuffer to %dx%d", fb_width, fb_height);

  /*
  // 把比目标尺寸大的输出都禁用掉
   */
  for (int i = 0;i < vncRandRGetOutputCount();i++) {
    int x, y, width, height;
    if (vncRandRGetOutputDimensions(i, &x, &y, &width, &height) == 0) {
      if (x + width > fb_width || y + height > fb_height) {
        char *name = vncRandRGetOutputName(i);
        vlog.debug("Temporarily disabling output '%s'", name);
        free(name);
        if (!dryrun) {
  // 目前先忽略错误
  // FIXME: 保存输出的旋转角度，配置输出时再恢复
          vncRandRDisableOutput(i);
          disabledOutputs->insert(vncRandRGetOutputId(i));
        }
      }
    }
  }

  if (!vncRandRIsValidScreenSize(fb_width, fb_height))
    return 0;

  if (dryrun)
    return 1;

  return vncRandRResizeScreen(fb_width, fb_height);
}


// 返回首选输出的索引，失败返回 -1
int getPreferredScreenOutput(OutputIdMap *outputIdMap,
                             const std::set<unsigned int>& disabledOutputs)
{
  int firstDisabled = -1;
  int firstEnabled = -1;
  int firstConnected = -1;
  int firstUsable = -1;

  for (int i = 0;i < vncRandRGetOutputCount();i++) {
    unsigned int output = vncRandRGetOutputId(i);

    /* In use? */
    if (outputIdMap->count(output) == 1) {
      continue;
    }

  // 能用吗？
    if (!vncRandRIsOutputUsable(i)) {
      continue;
    }

  // 临时禁用了？
    if (disabledOutputs.count(output)) {
      if (firstDisabled == -1) firstDisabled = i;
    }

    /* Enabled? */
    if (vncRandRIsOutputEnabled(i)) {
      if (firstEnabled == -1) firstEnabled = i;
    }

    /* Connected? */
    if (vncRandRIsOutputConnected(i)) {
      if (firstConnected == -1) firstConnected = i;
    }

    if (firstUsable == -1) firstUsable = i;
  }

  if (firstEnabled != -1) {
    return firstEnabled;
  } else if (firstDisabled != -1) {
    return firstDisabled;
  } else if (firstConnected != -1) {
    return firstConnected;
  } else {
    return firstUsable; /* Possibly -1 */
  }
}


rfb::ScreenSet computeScreenLayout(OutputIdMap *outputIdMap)
{
  rfb::ScreenSet layout;
  OutputIdMap newIdMap;

  for (int i = 0;i < vncRandRGetOutputCount();i++) {
    unsigned int outputId;
    int x, y, width, height;

    /* Disabled? */
    if (!vncRandRIsOutputEnabled(i))
      continue;

    outputId = vncRandRGetOutputId(i);

    // 认识的输出？
    if (outputIdMap->count(outputId) == 1)
      newIdMap[outputId] = (*outputIdMap)[outputId];
    else {
      uint32_t id;
      OutputIdMap::const_iterator iter;

      while (true) {
        id = rand();
        for (iter = outputIdMap->begin();iter != outputIdMap->end();++iter) {
          if (iter->second == id)
            break;
        }
        if (iter == outputIdMap->end())
          break;
      }

      newIdMap[outputId] = id;
    }

    if (vncRandRGetOutputDimensions(i, &x, &y, &width, &height) == 0) {
      layout.add_screen(rfb::Screen(newIdMap[outputId], x, y, width, height, 0));
    }
  }

  // 只保留当前活跃的条目
  *outputIdMap = newIdMap;

  /*
  // 确保有东西可显示。没有活跃输出应该只是暂时的……
   */
  if (layout.num_screens() == 0)
    layout.add_screen(rfb::Screen(0, 0, 0, vncGetScreenWidth(),
                                  vncGetScreenHeight(), 0));

  return layout;
}

static unsigned int _setScreenLayout(bool dryrun,
                                     int fb_width, int fb_height, const rfb::ScreenSet& layout,
                                     OutputIdMap *outputIdMap)
{
  int ret;
  int availableOutputs;
  std::set<unsigned int> disabledOutputs;
  // dryrun 那一趟里打错误信息可能会让人困惑
  const bool logErrors = !dryrun || vlog.getLevel() >= vlog.LEVEL_DEBUG;

  // 支持 RandR 吗？
  if (vncRandRGetOutputCount() == 0)
    return rfb::resultProhibited;

  /*
  // 先检查有没有活跃的克隆模式。那玩意儿太乱了，
  // 我们处理不了。
   */
  if (vncRandRHasOutputClones()) {
    if (logErrors) {
      vlog.error(_("One or more screens are mirrored. Cannot "
                   "reconfigure screen layout."));
    }
    return rfb::resultInvalid;
  }

  // 接下来数数有多少个有用的输出……
  availableOutputs = vncRandRGetAvailableOutputs();

  // 需要的话试着多建几个输出……（只在 Xvnc 上有效）
  if (layout.num_screens() > availableOutputs) {
    vlog.debug("Insufficient screens. Need to create %d more.",
               layout.num_screens() - availableOutputs);

    if (!vncRandRCanCreateOutputs(layout.num_screens() - availableOutputs)) {
      if (logErrors)
        vlog.error(_("Unable to create more screens, as needed by the "
                     "new client layout."));
      return rfb::resultInvalid;
    }

    if (!dryrun) {
      ret = vncRandRCreateOutputs(layout.num_screens() - availableOutputs);
      if (!ret) {
        if (logErrors)
          vlog.error(_("Unable to create more screens, as needed by "
                       "the new client layout."));
        return rfb::resultInvalid;
      }
    }
  }

  // 可能得先改屏幕尺寸
  if ((fb_width != vncGetScreenWidth()) ||
      (fb_height != vncGetScreenHeight())) {
    ret = ResizeScreen(dryrun, fb_width, fb_height, &disabledOutputs);
    if (!ret) {
      if (logErrors) {
        vlog.error(_("Failed to resize screen to %dx%d"),
                   fb_width, fb_height);
      }
      return rfb::resultInvalid;
    }
  }

  // 接下来重新配置所有已知输出
  for (int i = 0;i < vncRandRGetOutputCount();i++) {
    unsigned int output;
    char *name_;
    std::string name;

    rfb::ScreenSet::const_iterator iter;

    output = vncRandRGetOutputId(i);
    name = name_ = vncRandRGetOutputName(i);
    free(name_);

    /* Known? */
    if (outputIdMap->count(output) == 0)
      continue;

  // 找到对应的屏幕……
    for (iter = layout.begin();iter != layout.end();++iter) {
      if (iter->id == (*outputIdMap)[output])
        break;
    }

    /* Missing? */
    if (iter == layout.end()) {
      outputIdMap->erase(output);
      continue;
    }

  // 大概用不着，但保险起见
    if (!vncRandRIsOutputUsable(i)) {
      if (logErrors)
        vlog.error(_("The required output '%s' is not usable"),
                   name.c_str());
      return rfb::resultInvalid;
    }

    // 可能是模式？
    if (!vncRandRCheckOutputMode(i, iter->dimensions.width(),
                                 iter->dimensions.height())) {
      if (logErrors)
        vlog.error(
          _("The output '%s' does not support the required mode %dx%d"),
          name.c_str(),
          iter->dimensions.width(), iter->dimensions.height());
      return rfb::resultInvalid;
    }

    vlog.debug("Reconfiguring output '%s' to %dx%d+%d+%d", name.c_str(),
               iter->dimensions.width(), iter->dimensions.height(),
               iter->dimensions.tl.x, iter->dimensions.tl.y);

    if (dryrun)
      continue;

  // 重新配置新的模式和位置
    ret = vncRandRReconfigureOutput(i,
                                    iter->dimensions.tl.x,
                                    iter->dimensions.tl.y,
                                    iter->dimensions.width(),
                                    iter->dimensions.height());
    if (!ret) {
      if (logErrors)
        vlog.error(
          _("Failed to reconfigure the output '%s' to %dx%d+%d+%d"),
          name.c_str(),
          iter->dimensions.width(), iter->dimensions.height(),
          iter->dimensions.tl.x, iter->dimensions.tl.y);
      return rfb::resultInvalid;
    }
  }

  // 给新屏幕分配新输出
  rfb::ScreenSet::const_iterator iter;
  for (iter = layout.begin();iter != layout.end();++iter) {
    OutputIdMap::const_iterator oi;
    unsigned int output;
    char *name_;
    std::string name;
    int i;

  // 这块屏幕已经有输出了吗？
    for (oi = outputIdMap->begin();oi != outputIdMap->end();++oi) {
      if (oi->second == iter->id)
        break;
    }

    if (oi != outputIdMap->end())
      continue;

  // 找一个没用过的输出
    i = getPreferredScreenOutput(outputIdMap, disabledOutputs);

  // 不该发生
    if (i == -1) {
      if (logErrors)
        vlog.error(_("Cannot find an available output for new screen layout"));
      return rfb::resultInvalid;
    }
    output = vncRandRGetOutputId(i);
    name = name_ = vncRandRGetOutputName(i);
    free(name_);

    /*
  // 确保已经有这个的条目了，否则 computeScreenLayout() 会
  // 以为这是个全新的输出，给它分配一个随机 id。
     */
    (*outputIdMap)[output] = iter->id;

  // 大概用不着，但保险起见
    if (!vncRandRIsOutputUsable(i)) {
      if (logErrors)
        vlog.error(_("The required output '%s' is not usable"),
                   name.c_str());
      return rfb::resultInvalid;
    }

    // 可能是模式？
    if (!vncRandRCheckOutputMode(i, iter->dimensions.width(),
                                 iter->dimensions.height())) {
      if (logErrors)
        vlog.error(
          _("The output '%s' does not support the required mode %dx%d"),
          name.c_str(),
          iter->dimensions.width(), iter->dimensions.height());
      return rfb::resultInvalid;
    }

    vlog.debug("Reconfiguring new output '%s' to %dx%d+%d+%d", name.c_str(),
               iter->dimensions.width(), iter->dimensions.height(),
               iter->dimensions.tl.x, iter->dimensions.tl.y);

    if (dryrun)
      continue;

  // 重新配置新的模式和位置
    ret = vncRandRReconfigureOutput(i,
                                    iter->dimensions.tl.x,
                                    iter->dimensions.tl.y,
                                    iter->dimensions.width(),
                                    iter->dimensions.height());
    if (!ret) {
      if (logErrors)
        vlog.error(
          _("Failed to reconfigure the output '%s' to %dx%d+%d+%d"),
          name.c_str(),
          iter->dimensions.width(), iter->dimensions.height(),
          iter->dimensions.tl.x, iter->dimensions.tl.y);
      return rfb::resultInvalid;
    }
  }

  // 把没用到的输出关掉
  for (int i = 0;i < vncRandRGetOutputCount();i++) {
    unsigned int output = vncRandRGetOutputId(i);

    /* Known? */
    if (outputIdMap->count(output) == 1)
      continue;

    /* Enabled? */
    if (!vncRandRIsOutputEnabled(i))
      continue;

    // 禁用掉，继续
    ret = vncRandRDisableOutput(i);
    char *name = vncRandRGetOutputName(i);
    if (ret) {
      vlog.debug("Disabled unused output '%s'", name);
    } else {
      if (logErrors) {
        vlog.error(_("Failed to disable the output '%s'"), name);
      }
      free(name);
      return rfb::resultInvalid;
    }
    free(name);
  }

  /*
  // 更新「屏幕布局上次变化」的时间戳。
  // 这本来是在 X11 请求处理函数里做的，
  // 所以这儿得手工处理一下。
   */
  vncRandRUpdateSetTime();

  return rfb::resultSuccess;
}


unsigned int setScreenLayout(int fb_width, int fb_height, const rfb::ScreenSet& layout,
                             OutputIdMap *outputIdMap)
{
    return _setScreenLayout(false, fb_width, fb_height, layout, outputIdMap);
}


unsigned int tryScreenLayout(int fb_width, int fb_height, const rfb::ScreenSet& layout,
                             OutputIdMap *outputIdMap)
{
    OutputIdMap dryrunIdMap = *outputIdMap;
    return _setScreenLayout(true, fb_width, fb_height, layout, &dryrunIdMap);
}
