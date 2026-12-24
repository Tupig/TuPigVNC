/* Copyright (C) 2000-2005 Constantin Kaplinsky.  All Rights Reserved.
 * Copyright (C) 2011 D. R. Commander.  All Rights Reserved.
 * Copyright 2014 Pierre Ossman for Cendio AB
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
#ifndef __RFB_PALETTE_H__
#define __RFB_PALETTE_H__

#include <assert.h>
#include <string.h>
#include <stdint.h>

namespace rfb {
  class Palette {
  public:
    Palette() { clear(); }
    ~Palette() {}

    int size() const { return numColours; }

    void clear() { numColours = 0; memset(hash, 0, sizeof(hash)); }

    inline bool insert(uint32_t colour, int numPixels);
    inline unsigned char lookup(uint32_t colour) const;
    inline uint32_t getColour(unsigned char index) const;
    inline int getCount(unsigned char index) const;

  protected:
    inline unsigned char genHash(uint32_t colour) const;

  protected:
    int numColours;

    struct PaletteListNode {
      PaletteListNode *next;
      unsigned char idx;
      uint32_t colour;
    };

    struct PaletteEntry {
      PaletteListNode *listNode;
      int numPixels;
    };

  // 这是原始的颜色列表，从 0 开始往上分配
    PaletteListNode list[256];
  // 快速查上面这个列表的哈希表
    PaletteListNode *hash[256];
  // 每个颜色出现的次数，第 0 项是最常见的。
  // 索引也指向这个数组。
    PaletteEntry entry[256];
  };
}

inline bool rfb::Palette::insert(uint32_t colour, int numPixels)
{
  PaletteListNode* pnode;
  PaletteListNode* prev_pnode;
  unsigned char hash_key, idx;

  hash_key = genHash(colour);

  pnode = hash[hash_key];
  prev_pnode = nullptr;

  // 这个颜色已经有条目了？
  while (pnode != nullptr) {
    if (pnode->colour == colour) {
      // Yup

      idx = pnode->idx;
      numPixels = entry[idx].numPixels + numPixels;

  // 多出来的像素可能意味着得调整排序列表
      while (idx > 0) {
        if (entry[idx-1].numPixels >= numPixels)
          break;
        entry[idx] = entry[idx-1];
        entry[idx].listNode->idx = idx;
        idx--;
      }

      if (idx != pnode->idx) {
        entry[idx].listNode = pnode;
        pnode->idx = idx;
      }

      entry[idx].numPixels = numPixels;

      return true;
    }

    prev_pnode = pnode;
    pnode = pnode->next;
  }

  // 检查调色板是不是满了。
  if (numColours == 256)
    return false;

  // 建一个新的颜色条目
  pnode = &list[numColours];
  pnode->next = nullptr;
  pnode->idx = 0;
  pnode->colour = colour;

  // 加进哈希表
  if (prev_pnode != nullptr)
    prev_pnode->next = pnode;
  else
    hash[hash_key] = pnode;

  // 把像素数更少的调色板条目往后挪。
  idx = (unsigned char)numColours;
  while (idx > 0) {
    if (entry[idx-1].numPixels >= numPixels)
      break;
    entry[idx] = entry[idx-1];
    entry[idx].listNode->idx = idx;
    idx--;
  }

  // 然后填进空出来的位置。
  pnode->idx = idx;
  entry[idx].listNode = pnode;
  entry[idx].numPixels = numPixels;

  numColours++;

  return true;
}

inline unsigned char rfb::Palette::lookup(uint32_t colour) const
{
  unsigned char hash_key;
  PaletteListNode* pnode;

  hash_key = genHash(colour);
  pnode = hash[hash_key];

  while (pnode != nullptr) {
    if (pnode->colour == colour)
      return pnode->idx;
    pnode = pnode->next;
  }

  // 有人喂了个坏颜色进来
  assert(false);

  return 0;
}

inline uint32_t rfb::Palette::getColour(unsigned char index) const
{
  return entry[index].listNode->colour;
}

inline int rfb::Palette::getCount(unsigned char index) const
{
  return entry[index].numPixels;
}

inline unsigned char rfb::Palette::genHash(uint32_t colour) const
{
  unsigned char hash_key;

  // djb2 哈希函数
  hash_key = 5; // 5381 & 0xff
  for (int i = 0; i < 32; i += 8)
    hash_key = (unsigned char)(((hash_key << 5) + hash_key) ^ (colour >> i));

  return hash_key;
}

#endif
