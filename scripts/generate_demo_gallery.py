#!/usr/bin/env python3
"""Generate the original, deterministic sample gallery used for local demos and screenshots.

Everything is drawn procedurally with Pillow + NumPy; no external images are downloaded.
The generated JPEGs also carry standard EXIF examples (capture time, camera, GPS, orientation).
"""

from __future__ import annotations

import math
import os
import shutil
from datetime import datetime, timezone, timedelta
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

ROOT = Path(__file__).resolve().parents[1] / "samples" / "demo-gallery"
TZ = timezone(timedelta(hours=8))
FONT_CN = r"C:\Windows\Fonts\msyh.ttc"
FONT_CN_BOLD = r"C:\Windows\Fonts\msyhbd.ttc"
_ACTIVE_META = None


def rgb(hex_value: str):
    value = hex_value.lstrip("#")
    return tuple(int(value[i : i + 2], 16) for i in (0, 2, 4))


def vertical_gradient(w: int, h: int, stops) -> Image.Image:
    ys = np.linspace(0.0, 1.0, h, dtype=np.float32)
    positions = [p for p, _ in stops]
    colors = np.array([rgb(c) if isinstance(c, str) else c for _, c in stops], dtype=np.float32)
    arr = np.zeros((h, 3), dtype=np.float32)
    for channel in range(3):
        arr[:, channel] = np.interp(ys, positions, colors[:, channel])
    arr = np.repeat(arr[:, None, :], w, axis=1)
    return Image.fromarray(np.uint8(np.clip(arr, 0, 255)), "RGB").convert("RGBA")


def glow_circle(img: Image.Image, cx, cy, r, color, blur=None, alpha=255):
    w, h = img.size
    layer = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer, "RGBA")
    c = rgb(color) if isinstance(color, str) else color
    d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=(*c, alpha))
    if blur:
        layer = layer.filter(ImageFilter.GaussianBlur(blur))
    img.alpha_composite(layer)


def star_field(img: Image.Image, rng, count, max_y, max_r=2.0, alpha=220):
    w, h = img.size
    d = ImageDraw.Draw(img, "RGBA")
    for _ in range(count):
        x = rng.uniform(0, w)
        y = rng.uniform(0, max_y * h)
        r = rng.uniform(0.35, 1.0) * max_r
        a = int(rng.uniform(80, alpha))
        d.ellipse((x - r, y - r, x + r, y + r), fill=(255, 246, 222, a))


def cloud_band(img: Image.Image, rng, base_y, count, color, max_width, blur, alpha_range=(30, 90)):
    w, h = img.size
    layer = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer, "RGBA")
    for _ in range(count):
        cx = rng.uniform(0, w)
        cy = base_y + rng.uniform(-0.045, 0.045) * h
        length = rng.uniform(0.18, max_width) * w
        height = length * rng.uniform(0.07, 0.13)
        a = int(rng.uniform(*alpha_range))
        d.ellipse((cx - length / 2, cy - height / 2, cx + length / 2, cy + height / 2), fill=(*color, a))
        d.ellipse((cx - length * 0.25, cy - height * 0.9, cx + length * 0.22, cy + height * 0.45), fill=(*color, int(a * 0.7)))
    img.alpha_composite(layer.filter(ImageFilter.GaussianBlur(blur)))


def ridge_points(w, h, base_y, amp, peaks, rng, roughness=0.07):
    xs = np.linspace(0, w, 121)
    shape = np.zeros_like(xs)
    for center, width, height in peaks:
        tri = np.maximum(0.0, 1.0 - np.abs(xs / w - center) / width)
        # Slight power <1 gives a softer parabolic shoulder while keeping a crisp summit.
        shape = np.maximum(shape, height * tri**0.88)
    noise = rng.normal(0, 1, 121)
    kernel = np.array([1, 2, 3, 4, 3, 2, 1], dtype=float)
    noise = np.convolve(noise, kernel / kernel.sum(), mode="same")
    noise = noise / max(noise.std(), 1e-6)
    ys = base_y - amp * shape + noise * amp * roughness * (0.3 + shape)
    ys[0] = base_y + 2
    ys[-1] = base_y + 2
    return list(zip(xs, ys)) + [(w, h + 20), (0, h + 20)]


def layer_polygon(img: Image.Image, points, color, alpha=255):
    layer = Image.new("RGBA", img.size, (0, 0, 0, 0))
    ImageDraw.Draw(layer, "RGBA").polygon(points, fill=(*color, alpha))
    img.alpha_composite(layer)


def snow_caps(img: Image.Image, w, h, base_y, amp, peaks, color="#EFF4F3", seed=1):
    rng = np.random.default_rng(seed)
    layer = Image.new("RGBA", img.size, (0, 0, 0, 0))
    d = ImageDraw.Draw(layer, "RGBA")
    for center, width, height in peaks:
        peak_x = center * w
        top = base_y - amp * height
        half = width * w * 0.17
        hem = top + amp * height * 0.27
        pts = [(peak_x, top - 2)]
        count = 7
        for i in range(1, count + 1):
            t = i / count
            x = peak_x + half * t
            y = hem + math.sin(t * 9 + center * 10) * amp * 0.035 + rng.uniform(-0.018, 0.018) * amp
            pts.append((x, y))
        for i in range(1, count):
            t = i / count
            x = peak_x - half * (1 - t)
            y = hem + math.sin(t * 11 + 1) * amp * 0.028 + rng.uniform(-0.012, 0.012) * amp
            pts.append((x, y))
        pts.append((peak_x - half, hem))
        color_rgb = rgb(color)
        d.polygon(pts, fill=(*color_rgb, 240))
    img.alpha_composite(layer.filter(ImageFilter.GaussianBlur(0.8)))


def pine_tree(d: ImageDraw.ImageDraw, x, base_y, height, color, alpha=255):
    width = height * 0.42
    tiers = 4
    trunk = max(2, height * 0.035)
    for i in range(tiers):
        t = i / (tiers - 1)
        tier_top = base_y - height * (0.56 + 0.44 * t)
        tier_width = width * (0.54 + 0.46 * t)
        tier_bottom = base_y - height * (0.62 * (1 - t) + 0.1)
        d.polygon(
            [(x, tier_top), (x - tier_width / 2, tier_bottom), (x + tier_width / 2, tier_bottom)],
            fill=(*color, alpha),
        )
    d.rectangle((x - trunk / 2, base_y - height * 0.16, x + trunk / 2, base_y + height * 0.02), fill=(*color, alpha))


def finish(img: Image.Image, w, h, out_path: Path, rng, grain=2.2, vignette=0.16, quality=88):
    img = img.convert("RGB").resize((w, h), Image.Resampling.LANCZOS)
    arr = np.asarray(img).astype(np.float32)
    if grain > 0:
        arr += rng.normal(0, grain, arr.shape[:2])[:, :, None]
    if vignette > 0:
        yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
        dx = (xx / w - 0.5) * 2
        dy = (yy / h - 0.5) * 2
        v = np.clip(1 - vignette * np.maximum(0, dx * dx + dy * dy - 0.35), 0, 1)
        arr *= v[:, :, None]
    img = Image.fromarray(np.uint8(np.clip(arr, 0, 255)), "RGB")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    if _ACTIVE_META is not None:
        date_time, exif_kwargs = _ACTIVE_META
        kwargs = dict(exif_kwargs)
        kwargs.setdefault("date_text", date_time.strftime("%Y:%m:%d %H:%M:%S"))
        img.save(out_path, "JPEG", quality=quality, optimize=True, progressive=True, exif=make_exif(**kwargs))
        stamp = date_time.timestamp()
        os.utime(out_path, (stamp, stamp))
    else:
        img.save(out_path, "JPEG", quality=quality, optimize=True, progressive=True)


def make_exif(date_text: str, make: str | None = None, model: str | None = None,
              gps: tuple[float, float] | None = None, orientation: int = 1,
              iso: int | None = None, lens: str | None = None,
              keywords: list[str] | None = None) -> Image.Exif:
    ex = Image.Exif()
    ex[306] = date_text
    ex[274] = orientation
    ex[305] = "MeowGallery Demo Studio"
    if make:
        ex[271] = make
    if model:
        ex[272] = model
    exif_ifd = ex.get_ifd(0x8769)
    exif_ifd[36867] = date_text
    exif_ifd[36868] = date_text
    exif_ifd[40961] = 1
    if iso:
        exif_ifd[34855] = iso
    if make:
        exif_ifd[42035] = make
    if lens:
        exif_ifd[42036] = lens
    if gps:
        lat, lon = gps
        def dms(value):
            value = abs(value)
            deg = int(value)
            minute_full = (value - deg) * 60
            minute = int(minute_full)
            second = (minute_full - minute) * 60
            return (float(deg), float(minute), round(second, 4))
        gps_ifd = ex.get_ifd(0x8825)
        gps_ifd[1] = "N" if lat >= 0 else "S"
        gps_ifd[2] = dms(lat)
        gps_ifd[3] = "E" if lon >= 0 else "W"
        gps_ifd[4] = dms(lon)
    if keywords:
        xp = Image.Exif()
        # XPKeywords is a UTF-16LE byte string, rarely exposed by desktop handlers.
        # It is still written so the metadata survives in the original file.
        ex[40094] = (";".join(keywords) + "\x00").encode("utf-16le")
    return ex


def save_jpeg(img: Image.Image, path: Path, date_time: datetime, rng, **exif_kwargs):
    exif_kwargs.setdefault("date_text", date_time.strftime("%Y:%m:%d %H:%M:%S"))
    exif = make_exif(**exif_kwargs)
    path.parent.mkdir(parents=True, exist_ok=True)
    img.save(path, "JPEG", quality=89, optimize=True, progressive=True, exif=exif)
    stamp = date_time.timestamp()
    os.utime(path, (stamp, stamp))


def scene_landscape(path: Path, w: int, h: int, variant: str, seed: int, date_time: datetime, rng, **exif_kwargs):
    global _ACTIVE_META
    _ACTIVE_META = (date_time, exif_kwargs)
    S = 2
    W, H = w * S, h * S
    r = np.random.default_rng(seed)
    x = np.linspace(0, 1, W)
    if variant == "mist_valley":
        img = vertical_gradient(W, H, [(0, "#C7D6D1"), (0.38, "#E9E8DB"), (0.62, "#F4E5D2"), (1, "#DCE5DD")])
        glow_circle(img, W * 0.68, H * 0.31, H * 0.075, "#FFF8E8", blur=18, alpha=160)
        glow_circle(img, W * 0.68, H * 0.31, H * 0.042, "#FFF9EB", blur=2, alpha=220)
        base = H * 0.69
        specs = [
            (0.24, H * 0.26, "#9FB8B5"),
            (0.32, H * 0.34, "#769594"),
            (0.25, H * 0.42, "#4F7474"),
            (0.36, H * 0.56, "#29494D"),
        ]
        peak_sets = [
            [(0.18, 0.23, 0.88), (0.48, 0.28, 0.6), (0.8, 0.24, 0.78)],
            [(0.05, 0.2, 0.55), (0.36, 0.3, 0.9), (0.68, 0.25, 0.65), (0.96, 0.19, 0.6)],
            [(0.15, 0.23, 0.6), (0.62, 0.3, 0.93), (0.92, 0.23, 0.6)],
            [(0.04, 0.26, 0.52), (0.26, 0.28, 0.68), (0.88, 0.3, 0.77)],
        ]
        for (base_frac, amp, col), peaks in zip(specs, peak_sets):
            pts = ridge_points(W, H, H * base_frac, amp, peaks, r, 0.06)
            layer_polygon(img, pts, rgb(col), 255)
            mist = Image.new("RGBA", (W, H), (0, 0, 0, 0))
            ImageDraw.Draw(mist, "RGBA").ellipse((-W * 0.1, H * base_frac - amp * 0.23, W * 1.1, H * base_frac + amp * 0.56), fill=(246, 238, 223, 65))
            img.alpha_composite(mist.filter(ImageFilter.GaussianBlur(H * 0.025)))
        layer_polygon(img, ridge_points(W, H, H * 0.86, H * 0.19, [(0.02, 0.3, 0.8), (0.98, 0.38, 0.8)], r, 0.05), rgb("#193B3D"))
        # lake at the bottom reflecting the haze
        lake = vertical_gradient(W, H // 4, [(0, "#AAC0BA"), (0.25, "#789896"), (1, "#2F5559")])
        img.alpha_composite(lake, (0, int(H * 0.745)))
        d = ImageDraw.Draw(img, "RGBA")
        for i in range(70):
            yy = H * 0.76 + r.uniform(0, 0.23) * H
            xx = r.uniform(0, W)
            length = r.uniform(0.02, 0.17) * W * (0.4 + yy / H)
            d.line((xx, yy, xx + length, yy), fill=(230, 239, 232, int(r.uniform(18, 60))), width=max(1, int(1.5 * S)))
        forest = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        fd = ImageDraw.Draw(forest, "RGBA")
        for i in range(95):
            tx = r.uniform(-0.02, 1.02) * W
            ty = H * 0.9 + r.uniform(-0.045, 0.06) * H
            th = r.uniform(0.055, 0.13) * H
            # keep the middle open as a misty lake, with denser framing at both sides
            if 0.32 < tx / W < 0.68 and r.random() < 0.82:
                continue
            pine_tree(fd, tx, ty, th, rgb("#122C30"), int(r.uniform(200, 255)))
        img.alpha_composite(forest)
        finish(img, w, h, path, r, grain=2.0, vignette=0.11)
        return
    if variant == "aurora":
        img = vertical_gradient(W, H, [(0, "#061523"), (0.45, "#0D2A3A"), (0.74, "#184557"), (1, "#0C2632")])
        star_field(img, r, 260, 0.62, max_r=1.8 * S)
        layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        d = ImageDraw.Draw(layer, "RGBA")
        for band, (col, cy, amp) in enumerate([
            ((78, 227, 177), 0.23, 0.07), ((85, 191, 229), 0.32, 0.09),
            ((145, 129, 226), 0.38, 0.085), ((87, 226, 164), 0.47, 0.055),
        ]):
            for i in range(26):
                t = i / 25
                px = W * (t * 1.1 - 0.05)
                yy = H * (cy + math.sin(t * 8 + band * 1.7) * amp + math.sin(t * 21) * amp * 0.2)
                ribbon_h = H * (0.045 + 0.03 * math.sin(t * 8 + band) ** 2)
                d.ellipse((px - W * 0.06, yy - ribbon_h * 0.15, px + W * 0.07, yy + ribbon_h), fill=(*col, 60))
                d.line((px, yy, px + W * 0.035, yy - H * 0.06), fill=(*col, 85), width=int(W * 0.012))
        img.alpha_composite(layer.filter(ImageFilter.GaussianBlur(W * 0.013)))
        layer2 = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        d2 = ImageDraw.Draw(layer2, "RGBA")
        for band, (col, cy, amp) in enumerate([((124, 255, 197), 0.25, 0.07), ((111, 221, 244), 0.36, 0.085)]):
            for i in range(36):
                t = i / 35
                px = W * (t * 1.25 - 0.1)
                yy = H * (cy + math.sin(t * 8 + band * 2.3) * amp) - H * 0.035
                d2.ellipse((px, yy, px + W * 0.025, yy + H * 0.017), fill=(*col, 56))
        img.alpha_composite(layer2.filter(ImageFilter.GaussianBlur(W * 0.003)))
        # Mountains
        base = H * 0.71
        for (bf, amp, col, peaks) in [
            (0.68, H * 0.19, "#173442", [(0.1, 0.25, 0.6), (0.36, 0.28, 0.82), (0.68, 0.25, 0.58), (0.96, 0.2, 0.68)]),
            (0.76, H * 0.18, "#0C222D", [(0.02, 0.25, 0.72), (0.27, 0.24, 0.95), (0.54, 0.26, 0.76), (0.82, 0.28, 0.82)]),
        ]:
            pts = ridge_points(W, H, H * bf, amp, peaks, r, 0.055)
            layer_polygon(img, pts, rgb(col))
        snow_caps(img, W, H, H * 0.76, H * 0.18, [(0.27, 0.24, 0.95), (0.82, 0.28, 0.82)], "#96B3BE", seed=7)
        # Still water and green reflection
        water_top = int(H * 0.785)
        water = vertical_gradient(W, H - water_top, [(0, "#143946"), (0.35, "#123B46"), (1, "#071D29")])
        img.alpha_composite(water, (0, water_top))
        refl = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        rd = ImageDraw.Draw(refl, "RGBA")
        for i in range(34):
            yy = water_top + r.uniform(0.02, 0.93) * (H - water_top)
            xx = W * r.uniform(0.12, 0.82)
            ll = W * r.uniform(0.035, 0.2)
            col = [(94, 236, 187), (94, 196, 222), (147, 141, 225)][int(r.integers(0, 3))]
            rd.line((xx, yy, xx + ll, yy), fill=(*col, int(r.uniform(30, 95))), width=max(1, int(S * r.uniform(1.3, 3.8))))
        img.alpha_composite(refl.filter(ImageFilter.GaussianBlur(S * 1.4)))
        d = ImageDraw.Draw(img, "RGBA")
        for i in range(55):
            yy = water_top + r.uniform(0.03, 0.96) * (H - water_top)
            xx = r.uniform(0, W)
            d.line((xx, yy, xx + W * r.uniform(0.015, 0.1), yy), fill=(170, 214, 212, int(r.uniform(10, 32))), width=S)
        finish(img, w, h, path, r, grain=2.2, vignette=0.22)
        return

    # Shared sunset / sunrise landscape engine
    themes = {
        "coast_dawn": dict(
            sky=[(0, "#F0B7A6"), (0.4, "#F6D0B3"), (0.68, "#FBE2BD")],
            sun=(0.69, 0.48, 0.075, "#FFF0C9"), water=0.57,
            water_stops=[(0, "#F5C6A2"), (0.22, "#DE9A85"), (1, "#335E70")],
            layers=[(0.56, 0.11, "#D2AD9F", [(0.04, 0.22, 0.65), (0.28, 0.22, 0.42)]),
                    (0.57, 0.13, "#9E8785", [(0.02, 0.22, 0.7), (0.21, 0.15, 0.45)]),
                    (0.59, 0.07, "#4D5C5E", [(0.02, 0.28, 0.8), (0.45, 0.36, 0.45)])],
            foreground="#1E393D", clouds=True, birds=True,
        ),
        "lake_sunset": dict(
            sky=[(0, "#3D3A68"), (0.3, "#885B82"), (0.56, "#E58571"), (0.75, "#F7C178")],
            sun=(0.43, 0.56, 0.085, "#FFE4A0"), water=0.6,
            water_stops=[(0, "#E89C6F"), (0.24, "#C56665"), (0.6, "#5B446A"), (1, "#222A49")],
            layers=[(0.59, 0.19, "#6F526B", [(0.04, 0.26, 0.65), (0.76, 0.22, 0.6), (0.98, 0.17, 0.8)]),
                    (0.60, 0.15, "#3D3A58", [(0.01, 0.2, 0.72), (0.9, 0.3, 0.86)]),
                    (0.60, 0.075, "#252A46", [(0.14, 0.23, 0.88), (0.58, 0.17, 0.5), (0.99, 0.22, 0.82)])],
            foreground="#17213B", clouds=True, birds=True,
        ),
        "alpine_snow": dict(
            sky=[(0, "#6FA7CA"), (0.45, "#B6D5E1"), (0.75, "#E8E4D5")],
            sun=(0.79, 0.25, 0.055, "#FFF5DB"), water=None, clouds=True,
            layers=[(0.69, 0.36, "#7D9DAA", [(0.08, 0.23, 0.63), (0.31, 0.25, 0.8), (0.72, 0.24, 0.5), (0.9, 0.19, 0.68)]),
                    (0.74, 0.37, "#4F7582", [(0.02, 0.3, 0.64), (0.24, 0.27, 0.93), (0.58, 0.25, 0.55), (0.88, 0.29, 0.72)]),
                    (0.82, 0.33, "#264C58", [(0.04, 0.25, 0.62), (0.46, 0.26, 0.5), (0.78, 0.26, 0.86), (1.0, 0.24, 0.71)])],
            snow=True, foreground="#122F3B", pines=True, snow_color="#F3F7F5",
        ),
        "golden_hills": dict(
            sky=[(0, "#86B6CF"), (0.45, "#D6E1CB"), (0.75, "#F3D8A6")],
            sun=(0.25, 0.42, 0.06, "#FFF2CA"), water=None, clouds=True,
            layers=[(0.66, 0.16, "#8EA69B", [(0.13, 0.38, 0.82), (0.6, 0.33, 0.56), (0.95, 0.3, 0.76)]),
                    (0.76, 0.19, "#638176", [(0.03, 0.32, 0.73), (0.4, 0.32, 0.63), (0.86, 0.36, 0.96)]),
                    (0.88, 0.14, "#3C5D54", [(0.02, 0.38, 0.67), (0.55, 0.4, 0.62), (1.0, 0.36, 0.9)])],
            foreground="#25443F", birds=True, pines=True,
        ),
        "dunes": dict(
            sky=[(0, "#D7C6B2"), (0.35, "#F1D6AF"), (0.7, "#F5C58F")],
            sun=(0.74, 0.31, 0.075, "#FFF0C1"), water=None, clouds=False,
            dunes=True,
            layers=[(0.62, 0.1, "#D3A06A", [(0.25, 0.5, 0.6)]), (0.72, 0.13, "#BC8458", [(0.75, 0.5, 0.7)]),
                    (0.83, 0.17, "#996447", [(0.28, 0.56, 0.8)]), (0.97, 0.2, "#6D4338", [(0.78, 0.6, 0.75)])],
            foreground="#4C302E",
        ),
    }
    t = themes[variant]
    img = vertical_gradient(W, H, t["sky"])
    sx, sy, sr, sc = t["sun"]
    glow_circle(img, W * sx, H * sy, H * sr * 2.6, sc, blur=H * 0.055, alpha=75)
    glow_circle(img, W * sx, H * sy, H * sr * 1.45, sc, blur=H * 0.008, alpha=130)
    glow_circle(img, W * sx, H * sy, H * sr, sc, blur=1, alpha=255)
    if t.get("clouds"):
        cloud_band(img, r, H * 0.27, 9, (255, 240, 221), 0.28, W * 0.008, (30, 75))
        cloud_band(img, r, H * 0.39, 5, (255, 231, 214), 0.22, W * 0.005, (25, 62))
    if variant == "dunes":
        d = ImageDraw.Draw(img, "RGBA")
        # sweeping dune silhouettes
        for i, (base, amp, col) in enumerate([
            (0.64, 0.07, "#D2A16D"), (0.75, 0.11, "#BB8558"), (0.88, 0.14, "#965F43"), (1.02, 0.18, "#613D33")
        ]):
            pts = [(0, H)]
            for j in range(61):
                u = j / 60
                yy = H * base - H * amp * (0.5 + 0.5 * math.sin(u * math.pi * (1.4 + i * 0.38) + i * 1.1)) ** 0.8
                yy += H * 0.016 * math.sin(u * 15 + i)
                pts.append((u * W, yy))
            pts += [(W, H)]
            layer_polygon(img, pts, rgb(col))
            # sunlit crest strokes
            crest = Image.new("RGBA", (W, H), (0, 0, 0, 0))
            cd = ImageDraw.Draw(crest, "RGBA")
            cd.line(pts[5:57], fill=(255, 222, 170, 50), width=3 * S)
            img.alpha_composite(crest.filter(ImageFilter.GaussianBlur(2 * S)))
        finish(img, w, h, path, r, grain=2.3, vignette=0.18)
        return
    water_y = t.get("water")
    water_limit = int(H * water_y) if water_y else H
    for i, (base, amp, col, peaks) in enumerate(t["layers"]):
        pts = ridge_points(W, H, H * base, H * amp, peaks, r, 0.065)
        if water_y:
            pts = [(px, min(py, water_limit + 2)) for px, py in pts]
        layer_polygon(img, pts, rgb(col))
        if t.get("snow") and i in (0, 1):
            snow_caps(img, W, H, H * base, H * amp, peaks, t.get("snow_color", "#EFF4F0"), seed=seed + i)
    if water_y:
        # water covers the base of the hills and catches the sun
        water_top = water_limit
        water = vertical_gradient(W, H - water_top, t["water_stops"])
        img.alpha_composite(water, (0, water_top))
        refl = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        rd = ImageDraw.Draw(refl, "RGBA")
        for i in range(56):
            depth = r.uniform(0, 1) ** 1.6
            yy = water_top + H * (0.012 + depth * (1 - water_top / H - 0.02))
            spread = W * (0.03 + depth * 0.18)
            xx = W * sx + r.uniform(-spread, spread)
            length = W * r.uniform(0.02, 0.12) * (0.4 + depth)
            alpha = int(r.uniform(40, 145) * (1 - depth * 0.55))
            rd.line((xx - length / 2, yy, xx + length / 2, yy), fill=(255, 226, 166, alpha), width=max(S, int(S * (1.3 + depth * 2.8))))
        img.alpha_composite(refl.filter(ImageFilter.GaussianBlur(S * 1.5)))
        d = ImageDraw.Draw(img, "RGBA")
        for i in range(85):
            yy = water_top + H * r.uniform(0.02, 0.99 - water_top / H)
            xx = r.uniform(0, W)
            ln = W * r.uniform(0.015, 0.12)
            d.line((xx, yy, xx + ln, yy), fill=(255, 244, 227, int(r.uniform(10, 42))), width=S)
        # A darker near shoreline completes the composition.
        shore = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        sd = ImageDraw.Draw(shore, "RGBA")
        for i in range(40):
            xx = r.uniform(0, W)
            yy = H * (0.93 + r.uniform(-0.035, 0.04))
            pine_tree(sd, xx, yy, H * r.uniform(0.04, 0.1), rgb(t["foreground"]), int(r.uniform(150, 240)))
        img.alpha_composite(shore)
    # Foreground hill silhouette
    fg = rgb(t["foreground"])
    pts = ridge_points(W, H, H * (0.95 if not water_y else 0.99), H * (0.075 if not water_y else 0.035),
                       [(0.07, 0.25, 0.62), (0.93, 0.32, 0.55)], r, 0.06)
    layer_polygon(img, pts, fg)
    if t.get("pines"):
        fg_layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        fd = ImageDraw.Draw(fg_layer, "RGBA")
        for i in range(24):
            tx = (i / 23) * W + r.uniform(-0.02, 0.02) * W
            th = H * r.uniform(0.065, 0.19) * (1.25 if tx < W * 0.2 or tx > W * 0.84 else 0.7)
            base = H * (0.96 - 0.035 * abs(tx / W - 0.5)) + (r.uniform(0, 0.045) * H)
            pine_tree(fd, tx, base, th, rgb(t["foreground"]), 255)
        img.alpha_composite(fg_layer)
    if t.get("birds"):
        d = ImageDraw.Draw(img, "RGBA")
        for i in range(7):
            bx = W * (0.44 + i * 0.032 + r.uniform(-0.01, 0.01))
            by = H * (0.19 + (i % 3) * 0.025 + r.uniform(-0.01, 0.01))
            span = W * r.uniform(0.008, 0.014)
            d.arc((bx - span, by - span * 0.35, bx, by + span * 0.45), 205, 335, fill=(60, 66, 70, 190), width=max(2, int(S * 1.1)))
            d.arc((bx, by - span * 0.35, bx + span, by + span * 0.45), 205, 335, fill=(60, 66, 70, 190), width=max(2, int(S * 1.1)))
    finish(img, w, h, path, r, grain=2.2, vignette=0.17)


def scene_city_night(path: Path, w: int, h: int, variant: str, seed: int, date_time: datetime, rng=None, **exif_kwargs):
    global _ACTIVE_META
    _ACTIVE_META = (date_time, exif_kwargs)
    S = 2
    W, H = w * S, h * S
    r = np.random.default_rng(seed)
    if variant == "neon_rain":
        img = vertical_gradient(W, H, [(0, "#11142D"), (0.42, "#242147"), (0.66, "#552E50"), (1, "#121A2C")])
        d = ImageDraw.Draw(img, "RGBA")
        # distant skyline
        x = 0
        while x < W:
            bw = r.uniform(0.035, 0.09) * W
            bh = r.uniform(0.17, 0.4) * H
            top = H * 0.67 - bh
            d.rectangle((x, top, x + bw, H * 0.7), fill=(23, 25, 53, 245))
            for wy in np.arange(top + H * 0.02, H * 0.63, H * 0.031):
                for wx in np.arange(x + bw * 0.16, x + bw * 0.86, bw * 0.22):
                    if r.random() < 0.38:
                        col = [(255, 191, 123), (255, 128, 157), (121, 222, 229), (247, 208, 135)][int(r.integers(0, 4))]
                        d.rectangle((wx, wy, wx + bw * 0.09, wy + H * 0.013), fill=(*col, int(r.uniform(110, 225))))
            x += bw * r.uniform(0.9, 1.1)
        # larger near buildings framing the sides
        for side in (0, 1):
            for j in range(3):
                bw = r.uniform(0.09, 0.15) * W
                bh = r.uniform(0.36, 0.58) * H
                x0 = -bw * 0.15 + j * bw * 0.68 if side == 0 else W - bw * 0.85 - j * bw * 0.68
                top = H * 0.68 - bh
                d.rectangle((x0, top, x0 + bw, H * 0.74), fill=(14, 18, 39, 255))
                for wy in np.arange(top + H * 0.035, H * 0.69, H * 0.045):
                    for wx in np.arange(x0 + bw * 0.15, x0 + bw * 0.88, bw * 0.24):
                        if r.random() < 0.46:
                            col = [(255, 196, 119), (255, 126, 154), (130, 232, 231)][int(r.integers(0, 3))]
                            d.rectangle((wx, wy, wx + bw * 0.1, wy + H * 0.022), fill=(*col, int(r.uniform(140, 240))))
        # wet street plane
        street_top = int(H * 0.69)
        street = vertical_gradient(W, H - street_top, [(0, "#3C3353"), (0.3, "#292B4A"), (1, "#0D1525")])
        img.alpha_composite(street, (0, street_top))
        refl = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        rd = ImageDraw.Draw(refl, "RGBA")
        for i in range(48):
            col = [(248, 107, 137), (101, 215, 234), (252, 181, 105), (168, 118, 227)][int(r.integers(0, 4))]
            yy = street_top + r.uniform(0.02, 0.31) * H
            xx = r.uniform(0.02, 1.05) * W
            length = r.uniform(0.04, 0.33) * W
            rd.line((xx, yy, xx + length, yy), fill=(*col, int(r.uniform(35, 95))), width=int(r.uniform(2, 10) * S))
        img.alpha_composite(refl.filter(ImageFilter.GaussianBlur(S * 5.0)))
        d = ImageDraw.Draw(img, "RGBA")
        for i in range(120):
            xx = r.uniform(0, W)
            yy = r.uniform(0, H)
            ln = r.uniform(0.012, 0.045) * W
            d.line((xx, yy, xx - ln * 0.25, yy + ln), fill=(203, 220, 244, int(r.uniform(18, 58))), width=S)
        # neon strips on the framing buildings
        for xx, col, label in [(W * 0.075, (255, 107, 148), "OPEN"), (W * 0.92, (102, 228, 226), "NIGHT")]:
            glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
            gd = ImageDraw.Draw(glow, "RGBA")
            gd.rounded_rectangle((xx, H * 0.25, xx + W * 0.018, H * 0.59), radius=W * 0.015, fill=(*col, 200))
            img.alpha_composite(glow.filter(ImageFilter.GaussianBlur(W * 0.023)))
            d = ImageDraw.Draw(img, "RGBA")
            d.rounded_rectangle((xx, H * 0.25, xx + W * 0.018, H * 0.59), radius=W * 0.012, fill=(*col, 235))
            d.rounded_rectangle((xx + W * 0.004, H * 0.26, xx + W * 0.009, H * 0.58), radius=W * 0.004, fill=(255, 252, 235, 165))
        finish(img, w, h, path, r, grain=2.6, vignette=0.26)
        return
    if variant == "harbor_dusk":
        img = vertical_gradient(W, H, [(0, "#243D63"), (0.35, "#7A668B"), (0.58, "#E89479"), (0.7, "#F5C07D")])
        glow_circle(img, W * 0.73, H * 0.56, H * 0.06, "#FFE6AC", blur=H * 0.045, alpha=85)
        glow_circle(img, W * 0.73, H * 0.56, H * 0.04, "#FFF1C9", blur=3, alpha=250)
        # distant skyline
        d = ImageDraw.Draw(img, "RGBA")
        x = W * 0.03
        while x < W * 0.97:
            bw = r.uniform(0.02, 0.06) * W
            bh = r.uniform(0.05, 0.27) * H
            top = H * 0.65 - bh
            col = [(52, 54, 86), (72, 63, 94), (37, 48, 75)][int(r.integers(0, 3))]
            d.rectangle((x, top, x + bw, H * 0.67), fill=(*col, 250))
            if r.random() < 0.35:
                d.line((x + bw * 0.5, top, x + bw * 0.5, top - bh * 0.25), fill=(*col, 250), width=max(2, S))
            for wy in np.arange(top + H * 0.018, H * 0.642, H * 0.02):
                for wx in np.arange(x + bw * 0.18, x + bw * 0.86, bw * 0.24):
                    if r.random() < 0.5:
                        colw = (255, 211, 143) if r.random() < 0.7 else (187, 225, 230)
                        d.rectangle((wx, wy, wx + bw * 0.08, wy + H * 0.008), fill=(*colw, int(r.uniform(110, 225))))
            x += bw * r.uniform(1.0, 1.22)
        # harbor water
        water_top = int(H * 0.67)
        water = vertical_gradient(W, H - water_top, [(0, "#E7A382"), (0.16, "#B47C89"), (0.55, "#51446D"), (1, "#1E2948")])
        img.alpha_composite(water, (0, water_top))
        refl = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        rd = ImageDraw.Draw(refl, "RGBA")
        for i in range(85):
            yy = water_top + H * r.uniform(0.015, 0.31)
            depth = (yy - water_top) / (H - water_top)
            xx = r.uniform(0, W)
            ln = W * r.uniform(0.02, 0.16) * (0.4 + depth)
            col = [(255, 190, 135), (243, 128, 130), (164, 148, 212), (255, 226, 171)][int(r.integers(0, 4))]
            rd.line((xx, yy, xx + ln, yy), fill=(*col, int(r.uniform(35, 115))), width=int(S * r.uniform(1.2, 3.6)))
        img.alpha_composite(refl.filter(ImageFilter.GaussianBlur(S * 2.0)))
        # sailboat silhouette
        bx = W * 0.3
        by = H * 0.76
        d = ImageDraw.Draw(img, "RGBA")
        d.polygon([(bx - W * 0.055, by), (bx + W * 0.07, by), (bx + W * 0.048, by + H * 0.014), (bx - W * 0.032, by + H * 0.014)], fill=(25, 31, 55, 245))
        d.line((bx, by, bx, by - H * 0.135), fill=(25, 31, 55, 245), width=max(3, 2 * S))
        d.polygon([(bx + W * 0.004, by - H * 0.132), (bx + W * 0.053, by - H * 0.018), (bx + W * 0.004, by - H * 0.025)], fill=(250, 219, 188, 228))
        d.polygon([(bx - W * 0.006, by - H * 0.115), (bx - W * 0.039, by - H * 0.025), (bx - W * 0.006, by - H * 0.028)], fill=(239, 187, 168, 212))
        finish(img, w, h, path, r, grain=2.4, vignette=0.18)
        return
    # Rooftop sunset / city panorama
    img = vertical_gradient(W, H, [(0, "#3F4471"), (0.28, "#8C608A"), (0.5, "#DF8076"), (0.68, "#F5B778")])
    glow_circle(img, W * 0.66, H * 0.54, H * 0.065, "#FFE7B2", blur=H * 0.06, alpha=80)
    glow_circle(img, W * 0.66, H * 0.54, H * 0.046, "#FFF0CA", blur=2, alpha=250)
    cloud_band(img, r, H * 0.25, 7, (255, 188, 171), 0.3, W * 0.008, (30, 75))
    d = ImageDraw.Draw(img, "RGBA")
    # layered skyline
    for layer in range(3):
        col = ["#664766", "#423657", "#252B45"][layer]
        y_base = H * [0.69, 0.74, 0.8][layer]
        x = -W * 0.02
        while x < W * 1.02:
            bw = r.uniform(0.025, 0.085) * W
            bh = r.uniform(0.045, 0.22 if layer < 2 else 0.29) * H
            top = y_base - bh
            c = rgb(col)
            d.rectangle((x, top, x + bw, H), fill=(*c, 255))
            if layer == 2:
                for wy in np.arange(top + H * 0.025, min(H * 0.92, y_base + H * 0.14), H * 0.038):
                    for wx in np.arange(x + bw * 0.14, x + bw * 0.88, bw * 0.22):
                        if r.random() < 0.46:
                            cw = (255, 206, 126) if r.random() < 0.75 else (176, 222, 225)
                            d.rectangle((wx, wy, wx + bw * 0.095, wy + H * 0.014), fill=(*cw, int(r.uniform(115, 235))))
            x += bw * r.uniform(0.95, 1.2)
    # rooftop foreground with parapet and a small plant silhouette
    d.rectangle((0, H * 0.9, W, H), fill=(22, 29, 44, 255))
    d.rectangle((0, H * 0.89, W, H * 0.905), fill=(37, 45, 61, 255))
    for i in range(5):
        lx = W * (0.08 + i * 0.21)
        d.line((lx, H * 0.89, lx, H * 0.75), fill=(25, 32, 47, 255), width=int(W * 0.008))
        d.ellipse((lx - W * 0.007, H * 0.745, lx + W * 0.007, H * 0.765), fill=(255, 223, 171, 225))
    # birds
    for i in range(8):
        bx = W * (0.3 + i * 0.035 + r.uniform(-0.008, 0.008))
        by = H * (0.17 + (i % 3) * 0.03 + r.uniform(-0.012, 0.012))
        span = W * r.uniform(0.009, 0.016)
        d.arc((bx - span, by - span * 0.4, bx, by + span * 0.45), 205, 335, fill=(56, 53, 76, 200), width=max(2, int(S * 1.1)))
        d.arc((bx, by - span * 0.4, bx + span, by + span * 0.45), 205, 335, fill=(56, 53, 76, 200), width=max(2, int(S * 1.1)))
    finish(img, w, h, path, r, grain=2.3, vignette=0.19)


def scene_sunflower_field(path: Path, w: int, h: int, seed: int, date_time: datetime, rng=None, **exif_kwargs):
    global _ACTIVE_META
    _ACTIVE_META = (date_time, exif_kwargs)
    S = 2
    W, H = w * S, h * S
    r = np.random.default_rng(seed)
    img = vertical_gradient(W, H, [(0, "#7CAFD3"), (0.42, "#C6D9D9"), (0.68, "#F4DDAA"), (0.82, "#E6BC77")])
    glow_circle(img, W * 0.25, H * 0.36, H * 0.12, "#FFF0C0", blur=H * 0.06, alpha=110)
    glow_circle(img, W * 0.25, H * 0.36, H * 0.055, "#FFEFC0", blur=3, alpha=245)
    cloud_band(img, r, H * 0.25, 8, (255, 247, 231), 0.3, W * 0.007, (26, 72))
    for bf, amp, col, peaks in [
        (0.64, 0.09, "#8CA896", [(0.15, 0.35, 0.7), (0.74, 0.4, 0.5)]),
        (0.72, 0.08, "#618978", [(0.32, 0.42, 0.8), (0.94, 0.3, 0.65)]),
        (0.81, 0.05, "#426753", [(0.1, 0.5, 0.55), (0.7, 0.4, 0.8)]),
    ]:
        layer_polygon(img, ridge_points(W, H, H * bf, H * amp, peaks, r, 0.05), rgb(col))
    field = vertical_gradient(W, H - int(H * 0.79), [(0, "#547652"), (0.3, "#345A45"), (1, "#172D2C")])
    img.alpha_composite(field, (0, int(H * 0.79)))
    # perspective rows of sunflowers
    for row in range(16):
        depth = row / 15
        yy = H * (0.81 + (depth**1.35) * 0.2)
        count = int(12 + depth * 20)
        for i in range(count + 1):
            u = (i + 0.5) / (count + 1) + r.uniform(-0.012, 0.012)
            x = u * W + (depth**1.7) * (u - 0.5) * W * 0.45
            if x < -W * 0.05 or x > W * 1.05:
                continue
            yy2 = yy + math.sin(u * math.pi * 2 + row * 0.8) * H * 0.009 + r.uniform(-H * 0.006, H * 0.006)
            radius = W * (0.005 + depth * 0.022)
            # stem
            d = ImageDraw.Draw(img, "RGBA")
            d.line((x, yy2 + radius * 0.4, x + r.uniform(-0.004, 0.004) * W, yy2 + radius * 2.5), fill=(29, 62, 37, 235), width=max(1, int(S * (1 + depth * 2.5))))
            petal_col = (236 + int(r.uniform(-10, 10)), 170 + int(r.uniform(-14, 14)), 44, 255)
            petals = 10 if depth > 0.2 else 7
            for p in range(petals):
                angle = p * 2 * math.pi / petals + r.uniform(-0.08, 0.08)
                px = x + math.cos(angle) * radius * 0.68
                py = yy2 + math.sin(angle) * radius * 0.68
                pr = radius * 0.44
                d.ellipse((px - pr, py - pr * 0.8, px + pr, py + pr * 0.8), fill=petal_col)
            d.ellipse((x - radius * 0.52, yy2 - radius * 0.52, x + radius * 0.52, yy2 + radius * 0.52), fill=(68, 45, 28, 255))
            if depth > 0.35:
                d.ellipse((x - radius * 0.28, yy2 - radius * 0.28, x + radius * 0.28, yy2 + radius * 0.28), fill=(91, 57, 32, 255))
    finish(img, w, h, path, r, grain=2.5, vignette=0.17)


def scene_rainforest(path: Path, w: int, h: int, seed: int, date_time: datetime, rng=None, **exif_kwargs):
    global _ACTIVE_META
    _ACTIVE_META = (date_time, exif_kwargs)
    S = 2
    W, H = w * S, h * S
    r = np.random.default_rng(seed)
    img = vertical_gradient(W, H, [(0, "#C3D9C6"), (0.35, "#8EB9AA"), (0.65, "#4E897D"), (1, "#163B38")])
    # sun shafts
    shafts = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    sd = ImageDraw.Draw(shafts, "RGBA")
    for i in range(5):
        x = W * (0.35 + i * 0.08)
        sd.polygon([(x, -H * 0.05), (x + W * 0.045, -H * 0.05), (x + W * 0.23, H * 0.85), (x + W * 0.08, H * 0.85)], fill=(227, 243, 201, 36))
    img.alpha_composite(shafts.filter(ImageFilter.GaussianBlur(W * 0.022)))
    for bf, amp, col, peaks in [
        (0.55, 0.25, "#6C9F92", [(0.05, 0.3, 0.78), (0.45, 0.25, 0.47), (0.95, 0.32, 0.84)]),
        (0.68, 0.24, "#447E73", [(0.12, 0.27, 0.62), (0.72, 0.3, 0.93), (1.02, 0.25, 0.65)]),
        (0.8, 0.21, "#24574F", [(0.02, 0.3, 0.8), (0.56, 0.25, 0.56), (0.9, 0.3, 0.78)]),
    ]:
        layer_polygon(img, ridge_points(W, H, H * bf, H * amp, peaks, r, 0.085), rgb(col))
    # waterfall ribbon
    fall = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    fd = ImageDraw.Draw(fall, "RGBA")
    fx = W * 0.575
    for i in range(6):
        off = (i - 2.5) * W * 0.004
        fd.polygon([(fx + off, H * 0.52), (fx + off + W * 0.005, H * 0.53), (fx + off + W * 0.052, H * 0.86), (fx + off - W * 0.015, H * 0.86)], fill=(221, 244, 237, 92 - i * 10))
    img.alpha_composite(fall.filter(ImageFilter.GaussianBlur(W * 0.006)))
    mist = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    md = ImageDraw.Draw(mist, "RGBA")
    md.ellipse((W * 0.42, H * 0.75, W * 0.77, H * 0.93), fill=(222, 240, 233, 110))
    img.alpha_composite(mist.filter(ImageFilter.GaussianBlur(H * 0.034)))
    # foreground foliage
    fg = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(fg, "RGBA")
    for side in (0, 1):
        for i in range(28):
            bx = r.uniform(-0.05, 0.15) * W if side == 0 else r.uniform(0.87, 1.05) * W
            by = r.uniform(0.58, 1.04) * H
            length = r.uniform(0.07, 0.2) * W
            angle = r.uniform(-0.9, 0.15) if side == 0 else r.uniform(math.pi - 0.15, math.pi + 0.9)
            tip = (bx + math.cos(angle) * length, by + math.sin(angle) * length)
            normal = (-math.sin(angle) * length * 0.2, math.cos(angle) * length * 0.2)
            d.polygon([(bx, by), (bx + normal[0], by + normal[1]), tip, (bx - normal[0], by - normal[1])],
                      fill=(15 + int(r.integers(0, 14)), 56 + int(r.integers(0, 24)), 49 + int(r.integers(0, 18)), int(r.uniform(205, 255))))
    img.alpha_composite(fg)
    finish(img, w, h, path, r, grain=2.5, vignette=0.2)


def scene_still_life_portrait(path: Path, w: int, h: int, seed: int, date_time: datetime, rng=None, **exif_kwargs):
    """A warm cafe-corner still life in portrait format, original abstract illustration."""
    global _ACTIVE_META
    _ACTIVE_META = (date_time, exif_kwargs)
    S = 2
    W, H = w * S, h * S
    r = np.random.default_rng(seed)
    img = vertical_gradient(W, H, [(0, "#2D3E47"), (0.45, "#544B4C"), (1, "#2A2426")])
    # window with dusk sky
    wx0, wy0, wx1, wy1 = W * 0.12, H * 0.08, W * 0.88, H * 0.56
    ImageDraw.Draw(img, "RGBA").rounded_rectangle((wx0 - W * 0.025, wy0 - W * 0.025, wx1 + W * 0.025, wy1 + W * 0.025), radius=W * 0.03, fill=(35, 27, 30, 255))
    window = vertical_gradient(int(wx1 - wx0), int(wy1 - wy0), [(0, "#202D4C"), (0.45, "#6C4C72"), (0.76, "#D27769"), (1, "#F4BD7A")])
    # city silhouette in window
    wd = ImageDraw.Draw(window, "RGBA")
    ww, wh = window.size
    x = 0
    while x < ww:
        bw = r.uniform(0.06, 0.15) * ww
        bh = r.uniform(0.08, 0.27) * wh
        wd.rectangle((x, wh - bh, x + bw, wh), fill=(27, 32, 52, 255))
        for i in range(8):
            if r.random() < 0.5:
                wx = x + bw * r.uniform(0.15, 0.72)
                wy = wh - bh + r.uniform(0.04, 0.86) * bh
                wd.rectangle((wx, wy, wx + bw * 0.11, wy + max(4, wh * 0.012)), fill=(255, 207, 138, 180))
        x += bw
    img.paste(window, (int(wx0), int(wy0)))
    # light spill on wall
    glow_circle(img, W * 0.75, H * 0.36, W * 0.22, "#F3B877", blur=W * 0.08, alpha=42)
    d = ImageDraw.Draw(img, "RGBA")
    # mullions
    d.rectangle((W * 0.497 - W * 0.011, wy0, W * 0.497 + W * 0.011, wy1), fill=(30, 27, 31, 255))
    d.rectangle((wx0, H * 0.294, wx1, H * 0.294 + W * 0.018), fill=(30, 27, 31, 255))
    # table
    d.polygon([(0, H * 0.72), (W, H * 0.66), (W, H), (0, H)], fill=(55, 37, 32, 255))
    d.polygon([(0, H * 0.72), (W, H * 0.66), (W, H * 0.69), (0, H * 0.75)], fill=(118, 77, 59, 255))
    # vase / coffee cup and saucer
    cx, cy = W * 0.58, H * 0.72
    d.ellipse((cx - W * 0.24, cy - H * 0.018, cx + W * 0.24, cy + H * 0.07), fill=(37, 25, 24, 240))
    d.ellipse((cx - W * 0.23, cy - H * 0.03, cx + W * 0.23, cy + H * 0.045), fill=(223, 189, 151, 255))
    d.ellipse((cx - W * 0.15, cy - H * 0.04, cx + W * 0.15, cy + H * 0.018), fill=(238, 211, 177, 255))
    # cup
    cup_bottom = cy + H * 0.004
    cup_top = cy - H * 0.135
    d.rounded_rectangle((cx - W * 0.115, cup_top, cx + W * 0.115, cup_bottom), radius=W * 0.06, fill=(237, 216, 186, 255))
    d.ellipse((cx - W * 0.115, cup_top - H * 0.019, cx + W * 0.115, cup_top + H * 0.019), fill=(73, 45, 35, 255))
    d.ellipse((cx - W * 0.103, cup_top - H * 0.013, cx + W * 0.103, cup_top + H * 0.012), fill=(147, 87, 53, 255))
    d.arc((cx + W * 0.06, cup_top + H * 0.025, cx + W * 0.19, cup_top + H * 0.105), 280, 105, fill=(225, 202, 170, 255), width=int(W * 0.022))
    # steam wisps
    steam = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    sdraw = ImageDraw.Draw(steam, "RGBA")
    for k in range(3):
        pts = []
        for i in range(26):
            yy = cup_top - H * 0.01 - i * H * 0.011
            xx = cx + (k - 1) * W * 0.045 + math.sin(i * 0.42 + k) * W * 0.018
            pts.append((xx, yy))
        sdraw.line(pts, fill=(253, 238, 220, 46), width=int(W * 0.013))
    img.alpha_composite(steam.filter(ImageFilter.GaussianBlur(W * 0.012)))
    # book on the left
    d = ImageDraw.Draw(img, "RGBA")
    d.polygon([(W * 0.07, H * 0.79), (W * 0.36, H * 0.755), (W * 0.41, H * 0.88), (W * 0.1, H * 0.925)], fill=(40, 65, 70, 255))
    d.polygon([(W * 0.1, H * 0.775), (W * 0.385, H * 0.742), (W * 0.405, H * 0.77), (W * 0.12, H * 0.81)], fill=(223, 211, 186, 255))
    for i in range(4):
        d.line((W * 0.14, H * (0.795 + i * 0.013), W * 0.36, H * (0.772 + i * 0.0135)), fill=(145, 130, 113, 170), width=int(S * 1.6))
    # little plant stems on right
    for i in range(5):
        bx = W * (0.79 + i * 0.018)
        by = H * 0.91
        tx = bx + (i - 2) * W * 0.038
        ty = H * (0.62 + 0.017 * i)
        d.line((bx, by, tx, ty), fill=(32, 69, 55, 255), width=int(W * 0.008))
        for j in range(3):
            u = 0.35 + j * 0.24
            lx = bx + (tx - bx) * u
            ly = by + (ty - by) * u
            d.ellipse((lx - W * 0.035, ly - W * 0.022, lx + W * 0.01, ly + W * 0.012), fill=(48 + j * 8, 103 + j * 8, 77 + j * 4, 255))
    # lamp on far right
    glow_circle(img, W * 0.9, H * 0.11, W * 0.065, "#FFE9B9", blur=W * 0.035, alpha=120)
    glow_circle(img, W * 0.9, H * 0.11, W * 0.025, "#FFF2CF", blur=2, alpha=240)
    finish(img, w, h, path, r, grain=2.5, vignette=0.24)


def scene_glass_portrait(path: Path, w: int, h: int, seed: int, date_time: datetime, rng=None, **exif_kwargs):
    global _ACTIVE_META
    _ACTIVE_META = (date_time, exif_kwargs)
    S = 2
    W, H = w * S, h * S
    r = np.random.default_rng(seed)
    img = vertical_gradient(W, H, [(0, "#B4D2DC"), (0.5, "#78AFC8"), (1, "#365F7C")])
    d = ImageDraw.Draw(img, "RGBA")
    # angled glass panels with mild tint variation
    cols = ["#5D8FA9", "#E8C0A4", "#76B1C8", "#D78D7A", "#3D708C", "#B0D4DD", "#EFD8BF", "#557E9B"]
    vx, vy = W * 0.52, H * 0.42
    for i in range(7):
        x0 = W * (i / 7 - 0.08)
        x1 = W * ((i + 1) / 7 + 0.03)
        c1 = rgb(cols[i % len(cols)])
        c2 = rgb(cols[(i + 3) % len(cols)])
        # gradient panel
        pw, ph = int(x1 - x0), H
        panel = vertical_gradient(pw, ph, [(0, c1), (0.55, c2), (1, tuple(int(v * 0.55) for v in c2))])
        img.alpha_composite(panel, (int(x0), 0))
        d = ImageDraw.Draw(img, "RGBA")
        d.line((x0, 0, x1, 0), fill=(238, 245, 246, 150), width=3 * S)
        d.line((x1, 0, x1, H), fill=(27, 56, 75, 160), width=6 * S)
        d.line((x1 + 5 * S, 0, x1 + 5 * S, H), fill=(235, 244, 245, 70), width=2 * S)
    # reflected sky streak
    streak = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    sd = ImageDraw.Draw(streak, "RGBA")
    sd.polygon([(W * 0.0, H * 0.15), (W * 0.35, H * 0.0), (W * 0.62, H * 0.0), (W * 0.12, H * 0.48), (0, H * 0.48)], fill=(247, 250, 246, 40))
    img.alpha_composite(streak.filter(ImageFilter.GaussianBlur(W * 0.035)))
    # window grid and warm interior light
    d = ImageDraw.Draw(img, "RGBA")
    for y in (H * 0.26, H * 0.52, H * 0.78):
        d.rectangle((0, y, W, y + H * 0.008), fill=(25, 49, 65, 230))
        d.line((0, y + H * 0.012, W, y + H * 0.012), fill=(235, 245, 248, 75), width=2 * S)
    glow_circle(img, W * 0.69, H * 0.7, W * 0.13, "#FFE1A6", blur=W * 0.055, alpha=135)
    # silhouette of a person with umbrella in lower right — a rainy afternoon outside
    d = ImageDraw.Draw(img, "RGBA")
    px, py = W * 0.69, H * 0.73
    d.ellipse((px - W * 0.046, py - H * 0.11, px + W * 0.046, py - H * 0.062), fill=(24, 41, 58, 235))
    d.rounded_rectangle((px - W * 0.068, py - H * 0.062, px + W * 0.07, py + H * 0.055), radius=W * 0.045, fill=(24, 41, 58, 235))
    d.rectangle((px - W * 0.045, py + H * 0.035, px - W * 0.008, py + H * 0.17), fill=(24, 41, 58, 235))
    d.rectangle((px + W * 0.014, py + H * 0.035, px + W * 0.052, py + H * 0.17), fill=(24, 41, 58, 235))
    d.arc((px - W * 0.19, py - H * 0.19, px + W * 0.17, py - H * 0.015), 185, 355, fill=(25, 42, 57, 245), width=int(W * 0.035))
    d.line((px - W * 0.015, py - H * 0.102, px - W * 0.015, py - H * 0.03), fill=(25, 42, 57, 245), width=int(W * 0.012))
    finish(img, w, h, path, r, grain=2.3, vignette=0.18)


def scene_moodboard_png(path: Path, w: int, h: int, seed: int, variant: str, date_time: datetime):
    r = np.random.default_rng(seed)
    img = Image.new("RGBA", (w, h), (245, 239, 228, 255))
    d = ImageDraw.Draw(img, "RGBA")
    font_big = ImageFont.truetype(FONT_CN_BOLD, int(w * 0.074))
    font_mid = ImageFont.truetype(FONT_CN, int(w * 0.032))
    font_small = ImageFont.truetype(FONT_CN, int(w * 0.022))
    font_en = ImageFont.truetype(r"C:\Windows\Fonts\segoeui.ttf", int(w * 0.023))
    if variant == "notes":
        d.text((w * 0.1, h * 0.07), "设计灵感", font=font_big, fill=(38, 49, 46, 255))
        d.text((w * 0.105, h * 0.165), "A quiet visual diary  /  notes 007", font=font_en, fill=(138, 125, 111, 255))
        # big terracotta circle and overlapping teal block
        d.ellipse((w * 0.44, h * 0.25, w * 1.02, h * 0.70), fill=(199, 91, 60, 255))
        d.rounded_rectangle((w * 0.08, h * 0.29, w * 0.56, h * 0.78), radius=w * 0.05, fill=(47, 86, 84, 255))
        d.pieslice((w * 0.12, h * 0.33, w * 0.52, h * 0.74), 180, 360, fill=(242, 211, 166, 255))
        d.ellipse((w * 0.59, h * 0.30, w * 0.71, h * 0.42), fill=(255, 228, 169, 255))
        d.polygon([(w * 0.08, h * 0.79), (w * 0.29, h * 0.59), (w * 0.56, h * 0.79)], fill=(24, 54, 57, 255))
        # paper swatches
        swatches = ["#C75B3C", "#E4B66D", "#315E5A", "#EADCCB", "#7E9B9B", "#27312E"]
        for i, c in enumerate(swatches):
            x0 = w * (0.1 + i * 0.132)
            d.rounded_rectangle((x0, h * 0.835, x0 + w * 0.105, h * 0.92), radius=w * 0.018, fill=rgb(c) + (255,))
        d.text((w * 0.1, h * 0.942), "原始的细节，值得被完整保留。", font=font_mid, fill=(50, 59, 56, 255))
        d.text((w * 0.1, h * 0.974), "Meow Gallery demo board  ·  original illustration", font=font_en, fill=(138, 125, 111, 255))
    elif variant == "color_study":
        d.rectangle((0, 0, w * 2, h * 2), fill=(229, 209, 183, 255))
        for i, c in enumerate(["#D5AA77", "#BD7C5B", "#A85B44", "#6B4A42", "#3C555E", "#E9D9BF"]):
            d.rectangle((i * w * 2 / 6, 0, (i + 1) * w * 2 / 6 + 2, h * 2), fill=rgb(c) + (255,))
        # translucent sweep
        overlay = Image.new("RGBA", img.size, (0, 0, 0, 0))
        od = ImageDraw.Draw(overlay, "RGBA")
        od.ellipse((w * 0.55, h * 0.22, w * 1.75, h * 1.1), fill=(255, 247, 231, 210))
        img.alpha_composite(overlay)
        d = ImageDraw.Draw(img, "RGBA")
        d.text((w * 0.1, h * 0.09), "色彩练习", font=font_big, fill=(56, 44, 42, 255))
        d.text((w * 0.1, h * 0.185), "2024  /  earth & dusk", font=font_en, fill=(83, 65, 58, 255))
        d.text((w * 0.1, h * 0.905), "Terra  ·  Ochre  ·  Clay  ·  Slate", font=font_en, fill=(62, 52, 50, 255))
    else:
        # Minimal interface study for the screenshot-style PNG
        d.rectangle((0, 0, w, h), fill=(32, 42, 40, 255))
        d.rounded_rectangle((w * 0.05, h * 0.08, w * 0.95, h * 0.92), radius=w * 0.04, fill=(247, 243, 235, 255))
        d.rounded_rectangle((w * 0.08, h * 0.13, w * 0.29, h * 0.87), radius=w * 0.025, fill=(235, 228, 217, 255))
        d.text((w * 0.115, h * 0.17), "喵喵图库", font=font_mid, fill=(38, 49, 46, 255))
        d.text((w * 0.115, h * 0.235), "全部图片", font=font_small, fill=(67, 82, 75, 255))
        for i, c in enumerate(["#C75B3C", "#E4B66D", "#406867", "#C9A991", "#E9D5BD", "#7B9A9B"]):
            row, col = divmod(i, 3)
            x0 = w * (0.34 + col * 0.19)
            y0 = h * (0.225 + row * 0.245)
            d.rounded_rectangle((x0, y0, x0 + w * 0.17, y0 + h * 0.19), radius=w * 0.018, fill=(228, 218, 204, 255))
            if i == 0:
                d.ellipse((x0 + w * 0.04, y0 + h * 0.028, x0 + w * 0.12, y0 + h * 0.104), fill=rgb("#FFE1A6") + (255,))
                d.polygon([(x0, y0 + h * 0.19), (x0 + w * 0.06, y0 + h * 0.08), (x0 + w * 0.17, y0 + h * 0.19)], fill=rgb("#315E5A") + (255,))
            else:
                c = ["#D9A374", "#5D8585", "#E2B878", "#8D6B5C", "#A8B9AE"][i - 1]
                d.rounded_rectangle((x0, y0, x0 + w * 0.17, y0 + h * 0.19), radius=w * 0.018, fill=rgb(c) + (255,))
            d.rounded_rectangle((x0, y0 + h * 0.205, x0 + w * 0.11, y0 + h * 0.214), radius=w * 0.003, fill=(76, 87, 80, 180))
        font_board = ImageFont.truetype(FONT_CN_BOLD, int(w * 0.058))
        d.text((w * 0.34, h * 0.105), "全部图片", font=font_board, fill=(38, 49, 46, 255))
        d.text((w * 0.8, h * 0.15), "LOCAL / 2026", font=font_en, fill=(138, 125, 111, 255))
        d.text((w * 0.34, h * 0.83), "A quiet place for every frame.", font=font_mid, fill=(47, 64, 58, 255))
        d.text((w * 0.34, h * 0.875), "UI study  ·  2026-01-08  ·  Meow Gallery concept", font=font_en, fill=(138, 125, 111, 255))
    img = img.convert("RGB").resize((w, h), Image.Resampling.LANCZOS)
    path.parent.mkdir(parents=True, exist_ok=True)
    img.save(path, "PNG", optimize=True)
    stamp = date_time.timestamp()
    os.utime(path, (stamp, stamp))


def scene_floral(path: Path, w: int, h: int, seed: int, date_time: datetime, rng=None, **exif_kwargs):
    global _ACTIVE_META
    _ACTIVE_META = (date_time, exif_kwargs)
    S = 2
    W, H = w * S, h * S
    r = np.random.default_rng(seed)
    img = vertical_gradient(W, H, [(0, "#E9DDC8"), (0.55, "#D9CDBD"), (1, "#A9B3A1")])
    d = ImageDraw.Draw(img, "RGBA")
    # stems and leaves
    for i in range(7):
        x0 = W * (0.2 + i * 0.1)
        pts = []
        for j in range(30):
            t = j / 29
            pts.append((x0 + math.sin(t * 4.5 + i) * W * 0.08, H * (1.02 - t * 0.72)))
        d.line(pts, fill=(43, 77, 61, 230), width=int(W * 0.012))
        for j in range(5):
            t = 0.2 + j * 0.12
            lx = x0 + math.sin(t * 4.5 + i) * W * 0.08
            ly = H * (1.02 - t * 0.72)
            side = -1 if j % 2 == 0 else 1
            lw = W * r.uniform(0.06, 0.1)
            lh = lw * 0.38
            d.ellipse((lx + (0 if side > 0 else -lw), ly - lh / 2, lx + (lw if side > 0 else 0), ly + lh / 2), fill=(54 + j * 4, 105 + j * 4, 80, 245))
    # large flowers
    flowers = [(0.24, 0.32, 0.17, "#E6A07B"), (0.55, 0.24, 0.20, "#D97765"), (0.79, 0.4, 0.15, "#F2C891"), (0.38, 0.47, 0.12, "#EBC8AD")]
    for cx, cy, rad, col in flowers:
        c = rgb(col)
        for layer in range(3):
            petals = 11 - layer * 2
            rr = rad * W * (1 - layer * 0.21)
            for p in range(petals):
                angle = p * 2 * math.pi / petals + layer * 0.27
                px = W * cx + math.cos(angle) * rr * 0.5
                py = H * cy + math.sin(angle) * rr * 0.5
                tone = tuple(min(255, int(v + layer * 16)) for v in c)
                d.ellipse((px - rr * 0.38, py - rr * 0.28, px + rr * 0.38, py + rr * 0.28), fill=(*tone, int(230 - layer * 25)))
        d.ellipse((W * cx - W * rad * 0.2, H * cy - W * rad * 0.2, W * cx + W * rad * 0.2, H * cy + W * rad * 0.2), fill=(105, 67, 40, 255))
    finish(img, w, h, path, r, grain=3.3, vignette=0.16)


def build_demo_gallery():
    if ROOT.exists():
        shutil.rmtree(ROOT)
    ROOT.mkdir(parents=True)
    r = np.random.default_rng(20250816)
    portrait = (1066, 1600)
    landscape = (1600, 1066)

    travel = ROOT / "旅行"
    scene_landscape(travel / "海岸清晨.jpg", *landscape, "coast_dawn", 101, datetime(2025, 8, 16, 6, 42, tzinfo=TZ), r,
                    make="FUJIFILM", model="X-T5", gps=(22.5431, 114.0579), iso=125, lens="XF 23mm F1.4 R LM WR")
    scene_landscape(travel / "雾中山谷.jpg", *landscape, "mist_valley", 102, datetime(2025, 5, 3, 7, 15, tzinfo=TZ), r,
                    make="SONY", model="ILCE-7M4", gps=(30.3191, 103.5112), iso=200, lens="FE 24-70mm F2.8 GM II")
    scene_landscape(travel / "湖畔落日.jpg", *landscape, "lake_sunset", 103, datetime(2025, 7, 19, 19, 12, tzinfo=TZ), r,
                    make="Canon", model="EOS R6 Mark II", gps=(27.8872, 100.2158), iso=100)
    scene_landscape(travel / "沙丘与风.jpg", *landscape, "dunes", 104, datetime(2025, 9, 27, 17, 45, tzinfo=TZ), r,
                    make="NIKON Z 8", model="NIKON Z 8", gps=(40.0768, 94.6620), iso=64)
    scene_landscape(travel / "雪山来信.jpg", *landscape, "alpine_snow", 105, datetime(2025, 1, 3, 9, 26, tzinfo=TZ), r,
                    make="Apple", model="iPhone 15 Pro", gps=(29.6469, 101.9642), iso=80, lens="iPhone 15 Pro back triple camera 6.765mm f/1.78")
    scene_landscape(travel / "极光之夜.jpg", *landscape, "aurora", 106, datetime(2024, 11, 21, 22, 48, tzinfo=TZ), r,
                    make="SONY", model="ILCE-7SM3", gps=(69.6492, 18.9553), iso=3200)
    scene_sunflower_field(travel / "向阳花田.jpg", *landscape, 107, datetime(2025, 6, 21, 16, 38, tzinfo=TZ), r,
                          make="Xiaomi", model="Xiaomi 15 Ultra", gps=(30.5728, 104.0668), iso=50)
    scene_rainforest(travel / "雨林小径.jpg", *landscape, 108, datetime(2025, 4, 11, 10, 22, tzinfo=TZ), r,
                     make="OLYMPUS", model="OM-1", gps=(18.7356, 109.5031), iso=400)
    scene_landscape(travel / "金色丘陵.jpg", *landscape, "golden_hills", 109, datetime(2024, 10, 5, 16, 52, tzinfo=TZ), r,
                    make="FUJIFILM", model="X-T5", gps=(26.2143, 119.6408), iso=160)

    city = ROOT / "城市"
    scene_still_life_portrait(city / "街角咖啡.jpg", *portrait, 201, datetime(2025, 12, 6, 15, 28, tzinfo=TZ), r,
                              make="Apple", model="iPhone 16 Pro", gps=(31.2156, 121.4452), iso=400, lens="iPhone 16 Pro back camera 6.765mm f/1.78")
    scene_city_night(city / "雨夜霓虹.jpg", *landscape, "neon_rain", 202, datetime(2025, 11, 9, 21, 37, tzinfo=TZ), r,
                     make="SONY", model="ILCE-7M4", gps=(31.2397, 121.4998), iso=1600)
    scene_city_night(city / "天台日落.jpg", *landscape, "rooftop", 203, datetime(2025, 10, 18, 18, 2, tzinfo=TZ), r,
                     make="Canon", model="EOS R5", gps=(22.2793, 114.1628), iso=100)
    scene_city_night(city / "海港夜色.jpg", *landscape, "harbor_dusk", 204, datetime(2025, 8, 29, 18, 54, tzinfo=TZ), r,
                     make="NIKON Z 6III", model="NIKON Z6III", gps=(22.2934, 114.1694), iso=200)
    scene_glass_portrait(city / "玻璃幕墙.jpg", *portrait, 205, datetime(2025, 3, 17, 16, 9, tzinfo=TZ), r,
                         make="HUAWEI", model="Pura 70 Ultra", gps=(31.2304, 121.4737), iso=50)

    phone = ROOT / "手机相册" / "DCIM" / "Camera"
    scene_landscape(phone / "IMG_20250816_143200.jpg", *landscape, "coast_dawn", 301, datetime(2025, 8, 16, 14, 32, tzinfo=TZ), r,
                    make="Xiaomi", model="Xiaomi 15 Ultra", gps=(31.230278, 121.473611), iso=100, lens="Leica Summilux 23mm f/1.6")
    scene_sunflower_field(phone / "IMG_20250703_180511.jpg", *landscape, 302, datetime(2025, 7, 3, 18, 5, 11, tzinfo=TZ), r,
                          make="Xiaomi", model="Xiaomi 15 Ultra", gps=(30.5728, 104.0668), iso=50)
    scene_landscape(phone / "IMG_20250501_091522.jpg", *landscape, "lake_sunset", 303, datetime(2025, 5, 1, 9, 15, 22, tzinfo=TZ), r,
                    make="Xiaomi", model="Xiaomi 15 Ultra", gps=(29.5521, 100.2342), iso=64)
    scene_floral(phone / "IMG_20241231_235958.jpg", *landscape, 304, datetime(2024, 12, 31, 23, 59, 58, tzinfo=TZ), r,
                 make="Xiaomi", model="Xiaomi 15 Ultra", gps=(31.2156, 121.4452), iso=400)
    scene_landscape(phone / "IMG_20241002_072233.jpg", *landscape, "golden_hills", 305, datetime(2024, 10, 2, 7, 22, 33, tzinfo=TZ), r,
                    make="Xiaomi", model="Xiaomi 15 Ultra", gps=(26.2143, 119.6408), iso=80)
    scene_rainforest(phone / "IMG_20240406_103045.jpg", *landscape, 306, datetime(2024, 4, 6, 10, 30, 45, tzinfo=TZ), r,
                     make="Xiaomi", model="Xiaomi 15 Ultra", gps=(18.7356, 109.5031), iso=200)
    scene_city_night(phone / "IMG_20250322_193407.jpg", *portrait, "rooftop", 307, datetime(2025, 3, 22, 19, 34, 7, tzinfo=TZ), r,
                     make="Xiaomi", model="Xiaomi 15 Ultra", gps=(31.2156, 121.4452), iso=320)

    favorites = ROOT / "收藏"
    scene_moodboard_png(favorites / "截屏 2026-01-08.png", 1280, 800, 401, "screenshot", datetime(2026, 1, 8, 22, 16, tzinfo=TZ))
    scene_moodboard_png(favorites / "设计灵感_notes.png", 1080, 1350, 402, "notes", datetime(2025, 12, 18, 20, 40, tzinfo=TZ))
    r2 = np.random.default_rng(403)
    tmp = favorites / "_color_tmp.jpg"
    # color study rendered as JPEG via PNG and re-encoded with metadata below
    tmp_png = favorites / "_color_tmp.png"
    scene_moodboard_png(tmp_png, 1400, 960, 403, "color_study", datetime(2024, 12, 2, 11, 5, tzinfo=TZ))
    color_img = Image.open(tmp_png).convert("RGB")
    color_img.save(favorites / "色彩参考_2024.jpg", "JPEG", quality=92, optimize=True, exif=make_exif("2024:12:02 11:05:00"))
    stamp = datetime(2024, 12, 2, 11, 5, tzinfo=TZ).timestamp()
    os.utime(favorites / "色彩参考_2024.jpg", (stamp, stamp))
    tmp_png.unlink(missing_ok=True)
    scene_floral(favorites / "花的练习.jpg", *landscape, 404, datetime(2025, 4, 20, 13, 12, tzinfo=TZ), r2)
    scene_still_life_portrait(favorites / "安静的下午.jpg", *portrait, 405, datetime(2025, 9, 14, 16, 3, tzinfo=TZ), r2,
                              make="LEICA Q3", model="LEICA Q3", iso=200)
    scene_landscape(favorites / "海边的来信.jpg", *portrait, "coast_dawn", 406, datetime(2025, 10, 2, 6, 30, tzinfo=TZ), r2,
                    make="FUJIFILM", model="X100VI", iso=125)
    scene_landscape(favorites / "雪线之上.jpg", *portrait, "alpine_snow", 407, datetime(2025, 2, 14, 10, 18, tzinfo=TZ), r2,
                    make="NIKON Z 8", model="NIKON Z 8", iso=64)
    # A couple of extra names exercise natural name sorting (2 before 10).
    scene_landscape(favorites / "极光 2.jpg", *landscape, "aurora", 408, datetime(2025, 1, 20, 22, 40, tzinfo=TZ), r2,
                    make="SONY", model="ILCE-7SM3", iso=3200)
    scene_landscape(favorites / "极光 10.jpg", *landscape, "aurora", 409, datetime(2025, 1, 21, 23, 3, tzinfo=TZ), r2,
                    make="SONY", model="ILCE-7SM3", iso=3200)
    print(f"Generated demo gallery at {ROOT} with {len(list(ROOT.rglob('*.*')))} files")


if __name__ == "__main__":
    build_demo_gallery()
