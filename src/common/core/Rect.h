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

// core::Rect 和 core::Point 结构体

#ifndef __CORE_RECT_INCLUDED__
#define __CORE_RECT_INCLUDED__

#include <algorithm>

namespace core {

  // core::Point
  //
  // 表示二维空间里的一个点，用 X、Y 坐标描述。
  // 也可以用来表示两个 Point 之间的差（偏移）。
  // 提供了比较两个 Point 是否相等、以及按偏移量平移的函数。
  // 另外还有对偏移量取反的函数。

  struct Point {
    Point() : x(0), y(0) {}
    Point(int x_, int y_) : x(x_), y(y_) {}
    inline Point negate() const
      __attribute__ ((warn_unused_result))
      {return Point(-x, -y);}
    inline bool operator==(const Point &p) const {return x==p.x && y==p.y;}
    inline bool operator!=(const Point &p) const {return x!=p.x || y!=p.y;}
    inline Point translate(const Point &p) const
      __attribute__ ((warn_unused_result))
      {return Point(x+p.x, y+p.y);}
    inline Point subtract(const Point &p) const
      __attribute__ ((warn_unused_result))
      {return Point(x-p.x, y-p.y);}
    int x, y;
  };

  // core::Rect
  //
  // 表示一块矩形区域，用左上角（tl）和右下角（br）两个点定义。
  // 可以比较两个矩形是否相等，判断是否为空，清空，以及求交集。
  // 能算出两个已有矩形的包围矩形，也能算出一个矩形的面积。
  // 还支持像 Point 那样按偏移量平移。

  struct Rect {
    Rect() {}
    Rect(Point tl_, Point br_) : tl(tl_), br(br_) {}
    Rect(int x1, int y1, int x2, int y2) : tl(x1, y1), br(x2, y2) {}
    inline void setXYWH(int x, int y, int w, int h) {
      tl.x = x; tl.y = y; br.x = x+w; br.y = y+h;
    }
    inline Rect intersect(const Rect &r) const
      __attribute__ ((warn_unused_result))
    {
      Rect result;
      result.tl.x = std::max(tl.x, r.tl.x);
      result.tl.y = std::max(tl.y, r.tl.y);
      result.br.x = std::max(std::min(br.x, r.br.x), result.tl.x);
      result.br.y = std::max(std::min(br.y, r.br.y), result.tl.y);
      return result;
    }
    inline Rect union_boundary(const Rect &r) const
      __attribute__ ((warn_unused_result))
    {
      if (r.is_empty()) return *this;
      if (is_empty()) return r;
      Rect result;
      result.tl.x = std::min(tl.x, r.tl.x);
      result.tl.y = std::min(tl.y, r.tl.y);
      result.br.x = std::max(br.x, r.br.x);
      result.br.y = std::max(br.y, r.br.y);
      return result;
    }
    inline Rect translate(const Point &p) const
      __attribute__ ((warn_unused_result))
    {
      return Rect(tl.translate(p), br.translate(p));
    }
    inline bool operator==(const Rect &r) const {return r.tl == tl && r.br == br;}
    inline bool operator!=(const Rect &r) const {return r.tl != tl || r.br != br;}
    inline bool is_empty() const {return (tl.x >= br.x) || (tl.y >= br.y);}
    inline void clear() {tl = Point(); br = Point();}
    inline bool enclosed_by(const Rect &r) const {
      return (tl.x>=r.tl.x) && (tl.y>=r.tl.y) && (br.x<=r.br.x) && (br.y<=r.br.y);
    }
    inline bool overlaps(const Rect &r) const {
      return tl.x < r.br.x && tl.y < r.br.y && br.x > r.tl.x && br.y > r.tl.y;
    }
    inline int area() const {return is_empty() ? 0 : (br.x-tl.x)*(br.y-tl.y);}
    inline Point dimensions() const {return Point(width(), height());}
    inline int width() const {return br.x-tl.x;}
    inline int height() const {return br.y-tl.y;}
    inline bool contains(const Point &p) const {
      return (tl.x<=p.x) && (tl.y<=p.y) && (br.x>p.x) && (br.y>p.y);
    }
    Point tl;
    Point br;
  };
}
#endif // __CORE_RECT_INCLUDED__
