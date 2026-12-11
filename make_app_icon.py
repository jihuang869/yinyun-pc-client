#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""纯标准库生成音云客户端图标：翡翠绿圆角底 + 白色音符，输出多尺寸 ICO。"""
import struct, zlib, math, sys, os

def render(size, ss=3):
    """返回 size×size 的 RGBA 像素字节（PNG 行格式，带 filter byte）"""
    n = size * ss
    px = [[(0, 0, 0, 0)] * n for _ in range(n)]

    r = 0.23 * n
    # 音符几何（相对画布 0-1）
    head_cx, head_cy = 0.39 * n, 0.70 * n
    head_rx, head_ry = 0.155 * n, 0.115 * n
    stem_x0, stem_x1 = 0.515 * n, 0.585 * n
    stem_y0, stem_y1 = 0.215 * n, 0.72 * n

    def in_rounded(x, y):
        if r <= x <= n - r or r <= y <= n - r:
            return 0 <= x <= n and 0 <= y <= n
        cx = r if x < r else (n - r if x > n - r else x)
        cy = r if y < r else (n - r if y > n - r else y)
        return (x - cx) ** 2 + (y - cy) ** 2 <= r * r

    def in_note(x, y):
        # 倾斜符头
        dx, dy = x - head_cx, y - head_cy
        a = math.radians(-20)
        xr = dx * math.cos(a) + dy * math.sin(a)
        yr = -dx * math.sin(a) + dy * math.cos(a)
        if (xr / head_rx) ** 2 + (yr / head_ry) ** 2 <= 1:
            return True
        # 符干
        if stem_x0 <= x <= stem_x1 and stem_y0 <= y <= head_cy:
            return True
        # 符尾（从符干顶端向右下弯的旗）
        if x >= stem_x1 - 0.005 * n and x <= stem_x1 + 0.24 * n:
            t = max(0.0, (x - stem_x1) / (0.24 * n))
            top = stem_y0 + 0.19 * n * (t ** 1.6)
            bot = stem_y0 + 0.30 * n
            if top <= y <= bot:
                return True
        return False

    # 翡翠绿渐变：亮 -> 深
    c0 = (52, 211, 153)
    c1 = (4, 120, 87)

    for yy in range(n):
        row = px[yy]
        fy = (yy + 0.5) / n
        for xx in range(n):
            x, y = xx + 0.5, yy + 0.5
            if not in_rounded(x, y):
                continue
            t = (xx + 0.5) / n * 0.45 + fy * 0.55
            base = (int(c0[0] * (1 - t) + c1[0] * t),
                    int(c0[1] * (1 - t) + c1[1] * t),
                    int(c0[2] * (1 - t) + c1[2] * t))
            if in_note(x, y):
                row[xx] = (255, 255, 255, 255)
            else:
                row[xx] = (base[0], base[1], base[2], 255)

    # 下采样（3x3 平均，透明边缘按不透明像素数归一）
    out = bytearray()
    for y in range(size):
        out.append(0)
        for x in range(size):
            acc = [0, 0, 0]
            a_sum = 0
            for dy in range(ss):
                rrow = px[y * ss + dy]
                for dx in range(ss):
                    p = rrow[x * ss + dx]
                    if p[3] > 0:
                        acc[0] += p[0]; acc[1] += p[1]; acc[2] += p[2]
                        a_sum += p[3]
            opaque = sum(1 for dy in range(ss) for dx in range(ss)
                         if px[y * ss + dy][x * ss + dx][3] > 0)
            if opaque:
                out.append(acc[0] // opaque)
                out.append(acc[1] // opaque)
                out.append(acc[2] // opaque)
                out.append(a_sum // (ss * ss))
            else:
                out.extend((0, 0, 0, 0))
    return bytes(out)

def to_png(size, raw):
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xffffffff)
    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", ihdr)
            + chunk(b"IDAT", zlib.compress(raw, 9))
            + chunk(b"IEND", b""))

def write_ico(images, out):
    """images: [(size, png_bytes)]，PNG 压缩格式 ICO（Vista+ 支持）"""
    n = len(images)
    header = struct.pack("<HHH", 0, 1, n)
    entries = b""
    blobs = b""
    offset = 6 + 16 * n
    for size, png in images:
        w = 0 if size >= 256 else size
        h = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", w, h, 0, 0, 1, 32, len(png), offset)
        offset += len(png)
        blobs += png
    with open(out, "wb") as f:
        f.write(header + entries + blobs)
    print(f"{out}: {n} 个尺寸, {len(header + entries + blobs)} bytes")

def main():
    out = sys.argv[1] if len(sys.argv) > 1 else "app.ico"
    sizes = [16, 24, 32, 48, 64, 128, 256]
    images = []
    for s in sizes:
        raw = render(s)
        images.append((s, to_png(s, raw)))
        print(f"  渲染 {s}x{s} 完成")
    write_ico(images, out)

if __name__ == "__main__":
    main()
