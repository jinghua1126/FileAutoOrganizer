# -*- coding: utf-8 -*-
"""
从 icon_master.png 生成 app.ico（多尺寸）。

icon_master.png 是 1024×1024 的母版：蓝色多层文件夹 + 黄色对勾，套在浅色圆角底板上，
由设计稿裁掉多余留白、按 84% 占比居中而来（见 tools/crop_icon.py 的裁剪逻辑说明）。

注意：必须用 BMP(DIB) 编码的 ICO 帧。PIL 默认把帧存成 PNG 压缩，
而 .NET Framework 的 System.Drawing.Icon 读不了 PNG 帧，会导致
Form.Icon 失效、任务栏显示系统默认图标。所以这里手写 ICO 结构。
"""
import os
import struct

from PIL import Image

SIZES = [16, 24, 32, 48, 64, 128, 256]


def dib_frame(img, size):
    """RGBA 图 → ICO 内嵌 BMP(DIB) 帧：BITMAPINFOHEADER + BGRA 倒序像素 + AND mask"""
    im = img.resize((size, size), Image.LANCZOS)
    px = im.load()

    xor = bytearray()
    for y in range(size - 1, -1, -1):           # BMP 自下而上
        for x in range(size):
            r, g, b, a = px[x, y]
            xor += bytes((b, g, r, a))

    mask_row = ((size + 31) // 32) * 4          # 1bpp，每行 4 字节对齐
    andmask = b"\x00" * (mask_row * size)       # 32bpp 靠 alpha 透明，mask 全 0

    header = struct.pack(
        "<IiiHHIIiiII",
        40,                       # biSize
        size,                     # biWidth
        size * 2,                 # biHeight = XOR + AND
        1,                        # biPlanes
        32,                       # biBitCount
        0,                        # biCompression = BI_RGB
        len(xor) + len(andmask),  # biSizeImage
        0, 0, 0, 0,
    )
    return header + bytes(xor) + andmask


def save_ico(img, path, sizes):
    frames = [dib_frame(img, n) for n in sizes]
    head = struct.pack("<HHH", 0, 1, len(sizes))
    offset = 6 + 16 * len(sizes)
    dirs = b""
    for n, data in zip(sizes, frames):
        dirs += struct.pack("<BBBBHHII", n if n < 256 else 0, n if n < 256 else 0,
                            0, 0, 1, 32, len(data), offset)
        offset += len(data)
    with open(path, "wb") as f:
        f.write(head + dirs + b"".join(frames))


def main():
    here = os.path.dirname(os.path.abspath(__file__))
    src = os.path.join(here, "icon_master.png")
    if not os.path.exists(src):
        raise SystemExit("缺 icon_master.png，无法生成图标")
    img = Image.open(src).convert("RGBA")
    if img.size != (1024, 1024):
        img = img.resize((1024, 1024), Image.LANCZOS)

    out = os.path.join(here, "app.ico")
    save_ico(img, out, SIZES)
    img.resize((256, 256), Image.LANCZOS).save(os.path.join(here, "icon_preview.png"))
    print("ICON_OK", out, "frames=", len(SIZES))


if __name__ == "__main__":
    main()
