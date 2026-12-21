#!/usr/bin/env python3
"""Create tiny deterministic binary fixtures for PicViewer.Core.Tests.

Run from any directory with Pillow installed. The generated files are checked in so
the C# test harness itself has no Python dependency.
"""

from __future__ import annotations

import os
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent


def build():
    # 1) Camera + GPS + timestamp fixture, inside a DCIM/Camera like phone folder.
    camera_path = ROOT / "DCIM" / "Camera" / "IMG_20250816_143200.jpg"
    camera_path.parent.mkdir(parents=True, exist_ok=True)
    im = Image.new("RGB", (640, 400), (206, 126, 88))
    draw = ImageDraw.Draw(im)
    draw.ellipse((390, 70, 590, 270), fill=(255, 224, 155))
    draw.polygon([(0, 400), (0, 300), (170, 190), (300, 285), (428, 230), (640, 400)], fill=(39, 73, 81))
    exif = Image.Exif()
    exif[271] = "Xiaomi"
    exif[272] = "Xiaomi 15 Ultra"
    exif[274] = 1
    exif[305] = "MeowGallery Fixture 1.0"
    exif[306] = "2025:08:16 14:32:00"
    ex = exif.get_ifd(0x8769)
    ex[36867] = "2025:08:16 14:32:00"
    ex[36868] = "2025:08:16 14:32:00"
    ex[34855] = 100
    ex[40961] = 1
    ex[42035] = "Xiaomi"
    ex[42036] = "Leica Summilux 23mm f/1.6"
    gps = exif.get_ifd(0x8825)
    gps[1] = "N"
    gps[2] = (31.0, 13.0, 49.0)
    gps[3] = "E"
    gps[4] = (121.0, 28.0, 25.0)
    gps[5] = b"\x00"
    gps[6] = 12.5
    im.save(camera_path, "JPEG", quality=93, optimize=True, exif=exif)

    # 2) Orientation fixture: raw 400x240 quadrants, EXIF Orientation=6 (rotate 90 CW).
    # After rotation the top-left quadrant must be the original bottom-left (blue).
    orientation_path = ROOT / "orientation6.jpg"
    raw = Image.new("RGB", (400, 240), (0, 0, 0))
    d = ImageDraw.Draw(raw)
    d.rectangle((0, 0, 199, 119), fill=(230, 60, 50))       # raw TL = red
    d.rectangle((200, 0, 399, 119), fill=(40, 175, 85))    # raw TR = green
    d.rectangle((0, 120, 199, 239), fill=(35, 100, 220))   # raw BL = blue
    d.rectangle((200, 120, 399, 239), fill=(245, 198, 54)) # raw BR = yellow
    exif2 = Image.Exif()
    exif2[271] = "Orientation Lab"
    exif2[272] = "Rotate90"
    exif2[274] = 6
    exif2[306] = "2024:01:02 03:04:05"
    exif2.get_ifd(0x8769)[36867] = "2024:01:02 03:04:05"
    raw.save(orientation_path, "JPEG", quality=96, subsampling=0, optimize=True, exif=exif2)

    # 3) Transparent PNG with a small colored square.
    png = Image.new("RGBA", (320, 200), (0, 0, 0, 0))
    pd = ImageDraw.Draw(png, "RGBA")
    pd.rounded_rectangle((55, 35, 265, 165), radius=28, fill=(32, 115, 110, 255))
    pd.ellipse((120, 64, 200, 144), fill=(255, 224, 158, 255))
    png.save(ROOT / "alpha.png", "PNG", optimize=True)

    # 4) A file with a supported image extension but invalid image contents.
    (ROOT / "corrupt.jpg").write_bytes(b"this is intentionally not a JPEG image\x00\x01\x02")

    # Deterministic timestamps so repeated test runs do not churn mtimes.
    for path, stamp in [
        (camera_path, 1755325920),  # 2025-08-16 06:32:00 UTC
        (orientation_path, 1704164645),
        (ROOT / "alpha.png", 1700000000),
        (ROOT / "corrupt.jpg", 1700000100),
    ]:
        os.utime(path, (stamp, stamp))
    print(f"fixtures generated under {ROOT}: {camera_path.stat().st_size}B camera, {orientation_path.stat().st_size}B orientation")


if __name__ == "__main__":
    build()
