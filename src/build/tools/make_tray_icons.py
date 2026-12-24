# 生成托盘状态图标（被控端用）
#
# 用途：把品牌猪头图标 tupigvnc.ico 做成四个状态变体，
#       供被控端托盘按「待连接 / 有连接 / 禁止·待连接 / 禁止·有连接」显示。
#
# 为什么不能只靠「同一个 ico 指向四个 ID」：
#   那样四个状态长得一模一样，用户看不出「现在有没有客户端连着」。
#
# 变体规则：
#   idle        原图
#   active      原图 + 左下角绿点（有客户端连着）
#   idle_dis    原图置灰（禁止新客户端接入，但当前没人连）
#   active_dis  置灰 + 左下角绿点（禁止新客户端接入，但有客户端连着）
#   ⚠️ active_dis 的绿点**保持绿色**：「有连接」是事实，不该被「禁止」抹掉。
#
# 输出 ICO 用 PNG 帧（和仓库里的 tupigvnc.ico 一致），手写容器
# ——Pillow 的 save(sizes=) 只会写最小尺寸。

import os
import struct
import sys

from PIL import Image, ImageDraw
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
SRC = os.path.join(ROOT, 'src', 'assets', 'icons', 'tupigvnc_256.png')
OUT_DIR = os.path.join(ROOT, 'src', 'assets', 'icons', 'tray')
SIZES = [16, 22, 24, 32, 48, 64, 128, 256]
GREEN = (34, 197, 94)


def desaturate(img, amount=0.85, darken=0.72):
    """置灰：去饱和 + 压暗。保留可辨识度，不会变成纯黑糊一团。"""
    a = np.asarray(img).astype(np.float32)
    rgb = a[:, :, :3]
    lum = (rgb[:, :, 0] * 0.299 + rgb[:, :, 1] * 0.587 + rgb[:, :, 2] * 0.114)[:, :, None]
    rgb = rgb * (1 - amount) + lum * amount
    rgb = rgb * darken
    out = np.dstack([np.clip(rgb, 0, 255), a[:, :, 3:4]]).astype(np.uint8)
    return Image.fromarray(out, 'RGBA')


def badge(img, color):
    """左下角加小圆点。位置选左下角：右上角会盖住猪头（实测）。"""
    w, h = img.size
    r = max(2, round(w * 0.13))
    cx, cy = round(w * 0.20), round(h * 0.80)
    layer = Image.new('RGBA', img.size, (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    d.ellipse([cx - r - 1, cy - r - 1, cx + r + 1, cy + r + 1], fill=(255, 255, 255, 255))
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=color + (255,))
    return Image.alpha_composite(img, layer)


def write_ico(path, frames):
    """把 PNG 帧打包成 ICO 容器（每帧一个 PNG，格式与 tupigvnc.ico 一致）。"""
    blobs = []
    for size, img in frames:
        import io
        buf = io.BytesIO()
        img.save(buf, format='PNG')
        blobs.append((size, buf.getvalue()))

    offset = 6 + 16 * len(blobs)
    header = struct.pack('<HHH', 0, 1, len(blobs))
    entries = b''
    data = b''
    for size, blob in blobs:
        dim = 0 if size >= 256 else size
        entries += struct.pack('<BBBBHHII', dim, dim, 0, 0, 1, 32, len(blob), offset)
        data += blob
        offset += len(blob)
    with open(path, 'wb') as f:
        f.write(header + entries + data)


def main():
    src = Image.open(SRC).convert('RGBA')
    os.makedirs(OUT_DIR, exist_ok=True)

    variants = {
        'idle': lambda im: im,
        'active': lambda im: badge(im, GREEN),
        'idle_dis': lambda im: desaturate(im),
        'active_dis': lambda im: badge(desaturate(im), GREEN),
    }

    for name, fn in variants.items():
        base = fn(src.copy())
        frames = [(s, base.resize((s, s), Image.LANCZOS)) for s in SIZES]
        path = os.path.join(OUT_DIR, f'tray_{name}.ico')
        write_ico(path, frames)

        # 自检：读回来数帧
        with open(path, 'rb') as f:
            d = f.read()
        n = struct.unpack('<H', d[4:6])[0]
        print(f'{os.path.basename(path)}: {n} 帧, {len(d)} 字节')
        if n != len(SIZES):
            print(f'  !! 帧数不对，期望 {len(SIZES)}', file=sys.stderr)
            return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
