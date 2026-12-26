#!/usr/bin/env python3
"""Knot 结记 · 90s project explainer video renderer (1920x1080 @ 30fps).

Editable timeline / motion design lives in this file + subtitles.py.
No external video framework is required beyond Pillow + ffmpeg.

Usage:
  python src/render_video.py --preview 0.8,11.2,19.2,31.2,46.2,50.5,64.8,71.0,80.0,86.0
  python src/render_video.py --start 0 --end 2700 --pipe-out build/video_silent.mp4
  python src/render_video.py --all
"""
from __future__ import annotations

import argparse
import math
import os
import random
import re
import subprocess
import sys
import time
from functools import lru_cache
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont

import subtitles

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "assets"
SHOTS = ASSETS / "screenshots"
AUDIO = ROOT / "audio"
BUILD = ROOT / "build"
BUILD.mkdir(exist_ok=True)

W, H, FPS = 1920, 1080, 30
DURATION = 90.0

# ---------------------------------------------------------------- palette
INK = (247, 249, 252, 255)
MUTED = (166, 179, 200, 255)
FAINT = (116, 131, 155, 255)
ORANGE = (226, 98, 27, 255)
ORANGE_L = (255, 138, 61, 255)
ORANGE_P = (255, 176, 122, 255)
PEACH = (255, 192, 138, 255)
GOLD = (255, 205, 130, 255)
RED = (255, 107, 94, 255)
GREEN = (88, 206, 150, 255)
BLUE = (95, 177, 255, 255)
PANEL = (14, 22, 37, 222)
PANEL_2 = (20, 31, 50, 225)
BORDER = (255, 255, 255, 34)

FONT_DIR = Path("/usr/share/fonts/opentype/noto")
FONT_FILES = {
    "black": FONT_DIR / "NotoSansCJK-Black.ttc",
    "bold": FONT_DIR / "NotoSansCJK-Bold.ttc",
    "medium": FONT_DIR / "NotoSansCJK-Medium.ttc",
    "regular": FONT_DIR / "NotoSansCJK-Regular.ttc",
}
MONO_FILE = Path("/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf")
MONO_BOLD = Path("/usr/share/fonts/truetype/dejavu/DejaVuSansMono-Bold.ttf")


@lru_cache(maxsize=512)
def F(size: int, weight: str = "bold", mono: bool = False) -> ImageFont.FreeTypeFont:
    if mono:
        return ImageFont.truetype(str(MONO_BOLD if weight in ("bold", "black") else MONO_FILE), int(size))
    return ImageFont.truetype(str(FONT_FILES[weight]), int(size), index=2)


# ---------------------------------------------------------------- math / easing
def clamp(x: float, a: float = 0.0, b: float = 1.0) -> float:
    return a if x < a else b if x > b else x


def smooth(t: float) -> float:
    t = clamp(t)
    return t * t * (3.0 - 2.0 * t)


def ease_out(t: float) -> float:
    t = clamp(t)
    return 1.0 - (1.0 - t) ** 3


def ease_in_out(t: float) -> float:
    t = clamp(t)
    return 4.0 * t * t * t if t < 0.5 else 1.0 - ((-2.0 * t + 2.0) ** 3) / 2.0


def ease_out_back(t: float) -> float:
    t = clamp(t)
    c1 = 1.70158
    c3 = c1 + 1
    return 1 + c3 * (t - 1) ** 3 + c1 * (t - 1) ** 2


def lerp(a, b, t):
    if isinstance(a, (tuple, list)):
        return tuple(a[i] + (b[i] - a[i]) * t for i in range(len(a)))
    return a + (b - a) * t


def bezier(p0, p1, p2, u):
    v = 1.0 - u
    return (
        v * v * p0[0] + 2 * v * u * p1[0] + u * u * p2[0],
        v * v * p0[1] + 2 * v * u * p1[1] + u * u * p2[1],
    )


# ---------------------------------------------------------------- low-level draw helpers
def _clip_paste(base: Image.Image, ov: Image.Image, x: int, y: int) -> None:
    x = int(round(x)); y = int(round(y))
    sx0 = max(0, -x); sy0 = max(0, -y)
    dx0 = max(0, x); dy0 = max(0, y)
    w = min(ov.width - sx0, base.width - dx0)
    h = min(ov.height - sy0, base.height - dy0)
    if w <= 0 or h <= 0:
        return
    if sx0 or sy0 or w != ov.width or h != ov.height:
        ov = ov.crop((sx0, sy0, sx0 + w, sy0 + h))
    base.paste(ov, (dx0, dy0), ov)


def _alpha(ov: Image.Image, a: float) -> Image.Image:
    if a >= 0.999:
        return ov
    a = clamp(a)
    out = ov.copy()
    out.putalpha(ov.getchannel("A").point(lambda v: int(v * a)))
    return out


def glow_rect(base, rect, radius=20, color=(255, 138, 61, 150), blur=16, grow=0, alpha=1.0):
    x0, y0, x1, y1 = rect
    x0 -= grow; y0 -= grow; x1 += grow; y1 += grow
    pad = int(blur * 3 + 4)
    ox = int(math.floor(x0 - pad)); oy = int(math.floor(y0 - pad))
    w = int(math.ceil(x1 - x0 + 2 * pad)); h = int(math.ceil(y1 - y0 + 2 * pad))
    if w <= 0 or h <= 0:
        return
    local = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(local)
    r, g, b, a = color
    d.rounded_rectangle((x0 - ox, y0 - oy, x1 - ox, y1 - oy), radius=radius, fill=(r, g, b, int(a * alpha)))
    local = local.filter(ImageFilter.GaussianBlur(blur))
    _clip_paste(base, local, ox, oy)


def glow_ring(base, rect, radius=16, color=(255, 138, 61, 160), blur=12, grow=3, width=10, alpha=1.0):
    """Hollow glow halo around a rounded rect (keeps the centre clear for readability)."""
    x0, y0, x1, y1 = rect
    x0 -= grow; y0 -= grow; x1 += grow; y1 += grow
    pad = int(blur * 3 + 4)
    ox = int(math.floor(x0 - pad)); oy = int(math.floor(y0 - pad))
    w = int(math.ceil(x1 - x0 + 2 * pad)); h = int(math.ceil(y1 - y0 + 2 * pad))
    if w <= 0 or h <= 0:
        return
    local = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(local)
    r, g, b, a = color
    d.rounded_rectangle((x0 - ox, y0 - oy, x1 - ox, y1 - oy), radius=max(1, radius + grow),
                        outline=(r, g, b, int(a * alpha)), width=width)
    local = local.filter(ImageFilter.GaussianBlur(blur))
    _clip_paste(base, local, ox, oy)


def glow_circle(base, center, radius, color=(255, 138, 61, 150), blur=40, alpha=1.0):
    cx, cy = center
    pad = int(blur * 3 + 4)
    ox = int(cx - radius - pad); oy = int(cy - radius - pad)
    w = int(2 * (radius + pad)); h = int(2 * (radius + pad))
    local = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(local)
    r, g, b, a = color
    d.ellipse((cx - radius - ox, cy - radius - oy, cx + radius - ox, cy + radius - oy),
              fill=(r, g, b, int(a * alpha)))
    local = local.filter(ImageFilter.GaussianBlur(blur))
    _clip_paste(base, local, ox, oy)


def glass(base, rect, radius=24, fill=PANEL, border=BORDER, shadow=True, shadow_alpha=120,
          border_w=2, glow_color=None, glow_alpha=0.0, glow_blur=22, glow_grow=4):
    x0, y0, x1, y1 = [int(round(v)) for v in rect]
    if glow_color is not None and glow_alpha > 0:
        glow_rect(base, (x0, y0, x1, y1), radius=radius, color=glow_color, blur=glow_blur,
                  grow=glow_grow, alpha=glow_alpha)
    if shadow:
        sh = Image.new("RGBA", (x1 - x0 + 80, y1 - y0 + 80), (0, 0, 0, 0))
        sd = ImageDraw.Draw(sh)
        sd.rounded_rectangle((40, 40 + 12, x1 - x0 + 40, y1 - y0 + 52), radius=radius,
                             fill=(0, 0, 0, shadow_alpha))
        sh = sh.filter(ImageFilter.GaussianBlur(18))
        _clip_paste(base, sh, x0 - 40, y0 - 40)
    w, h = x1 - x0, y1 - y0
    ov = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(ov)
    d.rounded_rectangle((0, 0, w - 1, h - 1), radius=radius, fill=fill, outline=border, width=border_w)
    _clip_paste(base, ov, x0, y0)


def linear_gradient(w, h, c1, c2, horizontal=False):
    img = Image.new("RGBA", (max(1, w), max(1, h)), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    n = w if horizontal else h
    for i in range(n):
        t = i / max(1, n - 1)
        c = tuple(int(c1[k] + (c2[k] - c1[k]) * t) for k in range(len(c1)))
        if horizontal:
            d.line((i, 0, i, h), fill=c)
        else:
            d.line((0, i, w, i), fill=c)
    return img


def gradient_panel(base, rect, radius, c1, c2, border=None, horizontal=True, shadow=False):
    x0, y0, x1, y1 = [int(round(v)) for v in rect]
    w, h = x1 - x0, y1 - y0
    grad = linear_gradient(w, h, c1, c2, horizontal)
    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, w - 1, h - 1), radius=radius, fill=255)
    if shadow:
        sh = Image.new("RGBA", (w + 80, h + 80), (0, 0, 0, 0))
        ImageDraw.Draw(sh).rounded_rectangle((40, 48, w + 40, h + 52), radius=radius, fill=(0, 0, 0, 110))
        _clip_paste(base, sh.filter(ImageFilter.GaussianBlur(16)), x0 - 40, y0 - 40)
    _clip_paste(base, _alpha(grad, 1.0), x0, y0) if False else None
    grad.putalpha(mask)
    _clip_paste(base, grad, x0, y0)
    if border:
        ov = Image.new("RGBA", (w, h), (0, 0, 0, 0))
        ImageDraw.Draw(ov).rounded_rectangle((0, 0, w - 1, h - 1), radius=radius, outline=border, width=2)
        _clip_paste(base, ov, x0, y0)


def pill(base, x, y, text, ft, fill=(255, 138, 61, 34), border=(255, 138, 61, 170),
         fg=ORANGE_P, pad_x=18, pad_y=9, anchor="l", icon_dot=False, mono=False, radius=None):
    d = ImageDraw.Draw(base, "RGBA")
    tw = d.textlength(text, font=ft)
    dot_w = 18 if icon_dot else 0
    w = int(tw + dot_w + 2 * pad_x)
    h = int(ft.size + 2 * pad_y + 4)
    if anchor == "c":
        x = x - w / 2
    elif anchor == "r":
        x = x - w
    x = int(round(x)); y = int(round(y))
    r = radius if radius is not None else h // 2
    d.rounded_rectangle((x, y, x + w, y + h), radius=r, fill=fill, outline=border, width=1)
    if icon_dot:
        d.ellipse((x + pad_x, y + h // 2 - 4, x + pad_x + 8, y + h // 2 + 4), fill=fg)
    d.text((x + pad_x + dot_w, y + h // 2), text, font=ft, fill=fg, anchor="lm")
    return x, y, x + w, y + h


def wrap_lines(text, ft, maxw):
    d = ImageDraw.Draw(Image.new("RGB", (8, 8)))
    out = []
    for para in text.split("\n"):
        if not para:
            out.append("")
            continue
        tokens = re.findall(r"[A-Za-z0-9_./@+\-]+|.", para)
        line = ""
        for tok in tokens:
            test = line + tok
            if not line or d.textlength(test, font=ft) <= maxw:
                line = test
            else:
                out.append(line)
                line = tok
        if line:
            out.append(line)
    return out


def draw_rich(d, x, y, segments, ft, default_fill=INK, anchor="la", spacing=0):
    """Draw segments [(text, color-or-None)] on one line with L/C/R anchor."""
    segs = [(t, (c if c is not None else default_fill)) for t, c in segments if t]
    total = sum(ft.getlength(t) for t, _ in segs) + spacing * max(0, len(segs) - 1)
    if anchor[0] == "m":
        x -= total / 2.0
    elif anchor[0] == "r":
        x -= total
    for t, c in segs:
        d.text((x, y), t, font=ft, fill=c, anchor="l" + anchor[1])
        x += ft.getlength(t) + spacing
    return total


def draw_rich_block(d, x, y, text, ft, fill=INK, hl_fill=ORANGE_P, maxw=1100, line_gap=10,
                    anchor="la", keywords=None):
    """Wrapped rich text with keyword highlighting; returns bottom y."""
    kws = keywords or []
    lines = wrap_lines(text, ft, maxw)
    lh = ft.size + line_gap
    for line in lines:
        if kws:
            segs = split_keywords(line, kws, fill, hl_fill)
        else:
            segs = [(line, fill)]
        draw_rich(d, x, y, segs, ft, fill, anchor)
        y += lh
    return y


KEYWORDS = sorted(
    ["Knot 结记", "团队自研", "自研", "端到端加密", "身份串", "随手记", "本地搜索", "团队共享",
     "修改历史", "历史", "到点提醒", "提醒中心", "加密", "密文", "增量同步", "离线", "冲突副本",
     "逾期", "以后", "没定日期", "四个平台", "安装包", "Vue 3", "Tauri 2", "Rust", ".NET 10"],
    key=len, reverse=True)
KEYWORD_SET = set(KEYWORDS)
_KW_RE = re.compile("(" + "|".join(re.escape(k) for k in KEYWORDS) + ")")


def split_keywords(text, kws, fill, hl_fill):
    out = []
    for part in _KW_RE.split(text):
        if not part:
            continue
        out.append((part, hl_fill if part in KEYWORD_SET and part in kws or part in KEYWORD_SET and kws == "ALL" else fill))
    return out


# ---------------------------------------------------------------- assets & background
LOGO = Image.open(ASSETS / "logo.png").convert("RGBA")
SHOT_NAMES = ["00_setup.png", "01_release_note.png", "02_encryption_note.png", "03_sync_note.png",
              "04_search_filter.png", "05_todo_before_check.png", "06_todo_editor.png", "07_my_todos.png"]
SHOTS_IMG = {n: Image.open(SHOTS / n).convert("RGB") for n in SHOT_NAMES}


@lru_cache(maxsize=64)
def logo_size(size: int) -> Image.Image:
    return LOGO.resize((size, size), Image.Resampling.LANCZOS)


def make_bg() -> Image.Image:
    grad = Image.new("RGBA", (W, H))
    dg = ImageDraw.Draw(grad)
    top = (7, 11, 19)
    bot = (13, 22, 38)
    for y in range(H):
        t = y / (H - 1)
        c = tuple(int(top[k] + (bot[k] - top[k]) * t) for k in range(3)) + (255,)
        dg.line((0, y, W, y), fill=c)
    # soft colour washes
    washes = [
        ((-320, -360, 860, 660), (226, 98, 27, 82), 190),
        ((1280, 560, 2380, 1420), (24, 86, 138, 86), 210),
        ((620, -420, 1480, 360), (74, 48, 140, 48), 200),
    ]
    for box, col, blur in washes:
        ov = Image.new("RGBA", (W, H), (0, 0, 0, 0))
        ImageDraw.Draw(ov).ellipse(box, fill=col)
        ov = ov.filter(ImageFilter.GaussianBlur(blur))
        grad.alpha_composite(ov)
    # fine grid
    grid = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    dg2 = ImageDraw.Draw(grid)
    for x in range(0, W + 1, 64):
        major = (x % 320 == 0)
        dg2.line((x, 0, x, H), fill=(126, 166, 214, 24 if major else 11), width=1)
    for y in range(0, H + 1, 64):
        major = (y % 320 == 0)
        dg2.line((0, y, W, y), fill=(126, 166, 214, 24 if major else 11), width=1)
    grad.alpha_composite(grid)
    # vignette-ish edge dim
    edge = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    de = ImageDraw.Draw(edge)
    de.rectangle((0, 0, W, 70), fill=(0, 0, 0, 88))
    de.rectangle((0, H - 180, W, H), fill=(0, 0, 0, 112))
    edge = edge.filter(ImageFilter.GaussianBlur(46))
    grad.alpha_composite(edge)
    return grad.convert("RGB")


BG = make_bg()
DUST = [(random.Random(i * 7919 + 13).uniform(0, W), random.Random(i * 104729 + 7).uniform(90, 900),
         random.Random(i * 31337 + 3).uniform(0.35, 1.2), random.Random(i * 97 + 5).uniform(1.2, 2.8),
         random.Random(i * 71 + 9).uniform(0, 6.28)) for i in range(26)]


# ---------------------------------------------------------------- camera / browser frame
# content area inside the browser chrome (same in every scene)
CX, CY, CW, CH = 760, 172, 1020, 646
BASE_CAM = (750.0, 475.0, 1.0)


def cam_bounds(cam):
    cx, cy, z = cam
    vw = 1500.0 / z
    vh = 950.0 / z
    left = clamp(cx - vw / 2.0, 0.0, 1500.0 - vw)
    top = clamp(cy - vh / 2.0, 0.0, 950.0 - vh)
    return left, top, vw, vh


def cam_point(cam, sx, sy):
    left, top, vw, vh = cam_bounds(cam)
    return (CX + (sx - left) / vw * CW, CY + (sy - top) / vh * CH)


def cam_rect(cam, r):
    x0, y0 = cam_point(cam, r[0], r[1])
    x1, y1 = cam_point(cam, r[2], r[3])
    return (min(x0, x1), min(y0, y1), max(x0, x1), max(y0, y1))


def cam_mix(a, b, t):
    return (a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t)


@lru_cache(maxsize=32)
def _frame_deco():
    m = Image.new("L", (CW, CH), 0)
    ImageDraw.Draw(m).rounded_rectangle((0, 0, CW - 1, CH - 1), radius=16, fill=255)
    return m


def transform_shot(name, cam):
    left, top, vw, vh = cam_bounds(cam)
    img = SHOTS_IMG[name]
    return img.resize((CW, CH), Image.Resampling.BILINEAR, box=(left, top, left + vw, top + vh))


def draw_browser(base, name, cam, dim=0.0, tag=True, glow=False, title="Knot 结记 · 实时界面"):
    # drop shadow
    glow_rect(base, (CX - 2, CY + 12, CX + CW + 2, CY + CH + 26), radius=22,
              color=(0, 0, 0, 175), blur=26, grow=0)
    if glow:
        glow_rect(base, (CX - 2, CY - 40, CX + CW + 2, CY + CH + 2), radius=22,
                  color=(255, 130, 55, 95), blur=30, grow=4)
    d = ImageDraw.Draw(base, "RGBA")
    # outer window
    d.rounded_rectangle((CX - 2, CY - 42, CX + CW + 2, CY + CH + 2), radius=20,
                        fill=(12, 20, 34, 246), outline=(255, 255, 255, 36), width=2)
    # title bar
    for i, col in enumerate(((255, 95, 86, 230), (255, 189, 46, 230), (39, 201, 99, 230))):
        d.ellipse((CX + 18 + i * 22, CY - 26, CX + 30 + i * 22, CY - 14), fill=col)
    d.text((CX + 92, CY - 20), title, font=F(15, "regular"), fill=(163, 176, 198, 255), anchor="lm")
    if tag:
        tf = F(14, "bold")
        tw = d.textlength("真实界面截图", font=tf)
        bx1 = CX + CW - 16
        bx0 = bx1 - tw - 24
        d.rounded_rectangle((bx0, CY - 31, bx1, CY - 9), radius=11, fill=(255, 138, 61, 26),
                            outline=(255, 138, 61, 130), width=1)
        d.text(((bx0 + bx1) / 2, CY - 20), "真实界面截图", font=tf, fill=ORANGE_P, anchor="mm")
    shot = transform_shot(name, cam)
    if dim > 0:
        shot = Image.blend(shot, Image.new("RGB", shot.size, (5, 8, 16)), clamp(dim))
    base.paste(shot, (CX, CY), _frame_deco())


def draw_cam_and_focus(base, name, cam, focus_src_rect, label_title, label_sub, t_in,
                       label_pos, darken=0.58, stage=(0, 86, W, 922), dim=0.0, tag=True,
                       pulse=0.0, label_w=None):
    """Draw browser, then darken outside a mapped source rect + orange outline + callout."""
    d = ImageDraw.Draw(base, "RGBA")
    e = smooth(clamp(t_in / 0.26))
    rect = cam_rect(cam, focus_src_rect) if focus_src_rect is not None else None
    if rect is not None and e > 0:
        x0, y0, x1, y1 = [int(round(v)) for v in rect]
        pad = 8
        hole = (x0 - pad, y0 - pad, x1 + pad, y1 + pad)
        mask = Image.new("L", (W, H), 0)
        dm = ImageDraw.Draw(mask)
        dm.rectangle(stage, fill=int(255 * darken * e))
        dm.rounded_rectangle(hole, radius=16, fill=0)
        base.paste((4, 8, 16), (0, 0), mask)
        glow_ring(base, hole, radius=16, color=(255, 138, 61, 185), blur=12, grow=3, width=8, alpha=e)
        d.rounded_rectangle(hole, radius=16, outline=(255, 156, 86, int(250 * e)), width=3)
        # corner ticks
        for (cx0, cy0, sx, sy) in ((hole[0], hole[1], 1, 1), (hole[2], hole[1], -1, 1),
                                   (hole[0], hole[3], 1, -1), (hole[2], hole[3], -1, -1)):
            d.line((cx0, cy0, cx0 + sx * 26, cy0), fill=ORANGE_L, width=5)
            d.line((cx0, cy0, cx0, cy0 + sy * 26), fill=ORANGE_L, width=5)
        # callout box
        draw_callout(base, hole, label_title, label_sub, e, label_pos, label_w=label_w)
    elif rect is None and e > 0 and label_title:
        draw_callout(base, None, label_title, label_sub, e, label_pos, label_w=label_w)


def draw_callout(base, hole, title, sub, e, label_pos, label_w=None):
    if not title:
        return
    d = ImageDraw.Draw(base, "RGBA")
    ft_t = F(27, "bold")
    ft_s = F(19, "regular")
    maxw = label_w or 420
    lines_t = wrap_lines(title, ft_t, maxw - 48)
    lines_s = wrap_lines(sub, ft_s, maxw - 48) if sub else []
    w = max([int(ft_t.getlength(l)) for l in lines_t] + [int(ft_s.getlength(l)) for l in lines_s] + [0]) + 48
    w = max(210, min(maxw, w))
    h = 20 + len(lines_t) * 36 + (len(lines_s) * 26 + 4 if lines_s else 0) + 16
    lx, ly = label_pos
    lx = int(clamp(lx + (1 - e) * 14, 20, W - w - 20))
    ly = int(clamp(ly + (1 - e) * 12, 98, 905 - h))
    box = (lx, ly, lx + w, ly + h)
    # connector line
    if hole is not None:
        hx0, hy0, hx1, hy1 = hole
        # choose nearest point on box and hole
        bx = clamp((hx0 + hx1) / 2, lx, lx + w)
        by = clamp((hy0 + hy1) / 2, ly, ly + h)
        tx = clamp(bx, hx0, hx1)
        ty = clamp(by, hy0, hy1)
        # if box center is outside hole, clamp gives nearest edge
        if hx0 <= bx <= hx1 and (hy0 <= ly + h / 2 <= hy1):
            ty = hy0 if ly + h / 2 < hy0 else hy1
        d.line((bx, by, tx, ty), fill=(255, 150, 80, int(190 * e)), width=3)
        d.ellipse((tx - 8, ty - 8, tx + 8, ty + 8), fill=(255, 138, 61, int(245 * e)))
        d.ellipse((tx - 3, ty - 3, tx + 3, ty + 3), fill=(255, 247, 238, int(255 * e)))
    glass(base, box, radius=16, fill=(12, 20, 35, 244), border=(255, 138, 61, 140), shadow=True,
          shadow_alpha=130, border_w=2, glow_color=(255, 120, 45, int(65 * e)), glow_blur=18, glow_grow=2)
    d = ImageDraw.Draw(base, "RGBA")
    d.rounded_rectangle((lx, ly + 14, lx + 5, ly + h - 14), radius=3, fill=(255, 138, 61, int(255 * e)))
    cy = ly + 18
    for line in lines_t:
        d.text((lx + 24, cy), line, font=ft_t, fill=(255, 246, 236, int(255 * e)), anchor="la")
        cy += 36
    if lines_s:
        cy += 2
        for line in lines_s:
            d.text((lx + 24, cy), line, font=ft_s, fill=(186, 199, 219, int(255 * e)), anchor="la")
            cy += 26


# ---------------------------------------------------------------- cursor / click / burst
@lru_cache(maxsize=32)
def cursor_img(scale: float) -> Image.Image:
    s = 32
    pts = [(0, 0), (0, 40), (10, 31), (18, 49), (27, 45), (19, 28), (33, 28)]
    sc = int(round(scale * 10))
    dim = int(70 * scale)
    img = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    tx, ty = 5 * scale, 5 * scale
    poly = [(tx + x * scale, ty + y * scale) for x, y in pts]
    # shadow
    sh = Image.new("RGBA", (dim, dim), (0, 0, 0, 0))
    ds = ImageDraw.Draw(sh)
    ds.polygon([(x + 3 * scale, y + 4 * scale) for x, y in poly], fill=(0, 0, 0, 130))
    sh = sh.filter(ImageFilter.GaussianBlur(2.4 * scale))
    img.alpha_composite(sh)
    d = ImageDraw.Draw(img)
    d.polygon(poly, fill=(252, 252, 255, 255))
    d.line(poly + [poly[0]], fill=(10, 15, 26, 255), width=max(2, int(2.6 * scale)), joint="curve")
    # tip highlight
    d.ellipse((tx - 2, ty - 2, tx + 2, ty + 2), fill=(255, 255, 255, 255))
    return img


def draw_cursor(base, pos, scale=1.5, alpha=1.0):
    img = cursor_img(round(scale, 1))
    if alpha < 1.0:
        img = _alpha(img, alpha)
    s = round(scale, 1)
    _clip_paste(base, img, int(pos[0] - 5 * s), int(pos[1] - 5 * s))


def draw_dashed_bezier(base, p0, p1, p2, upto=1.0, alpha=0.85, width=4, color=ORANGE_L,
                       dash=14, gap=10, arrow=True):
    if upto <= 0.02:
        return
    ov = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(ov)
    # sample polyline
    steps = 84
    pts = [bezier(p0, p1, p2, clamp(upto) * i / steps) for i in range(steps + 1)]
    # glow layer (wide, low alpha)
    glow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    dg = ImageDraw.Draw(glow)
    dg.line(pts, fill=(255, 125, 50, int(90 * alpha)), width=width + 8, joint="curve")
    glow = glow.filter(ImageFilter.GaussianBlur(7))
    _clip_paste(base, glow, 0, 0)
    dist = 0.0
    on = True
    run = 0.0
    col = (color[0], color[1], color[2], int(235 * alpha))
    for i in range(1, len(pts)):
        a, b = pts[i - 1], pts[i]
        seg = math.hypot(b[0] - a[0], b[1] - a[1])
        if on:
            d.line((a, b), fill=col, width=width)
        run += seg
        limit = dash if on else gap
        if run >= limit:
            run = 0.0
            on = not on
    if arrow and upto > 0.1:
        a = pts[-4]
        b = pts[-1]
        ang = math.atan2(b[1] - a[1], b[0] - a[0])
        al = 20
        aw = 11
        tip = b
        left = (tip[0] - al * math.cos(ang) + aw * math.sin(ang), tip[1] - al * math.sin(ang) - aw * math.cos(ang))
        right = (tip[0] - al * math.cos(ang) - aw * math.sin(ang), tip[1] - al * math.sin(ang) + aw * math.cos(ang))
        d.polygon([tip, left, right], fill=col)
    _clip_paste(base, ov, 0, 0)


def draw_click_motion(base, t, t_start, t_click, start, target, ctrl=None, t_hide=1.1, path=True,
                      glow_color=(255, 138, 61, 180)):
    """Cursor glides along a bezier path, hovers (enlarges), clicks with glow + ripples."""
    if t < t_start - 0.12:
        return
    if t > t_click + t_hide:
        return
    u = ease_in_out(clamp((t - t_start) / max(0.001, t_click - t_start)))
    if ctrl is None:
        ctrl = ((start[0] + target[0]) / 2 + 60, (start[1] + target[1]) / 2 + 170)
    pos = bezier(start, ctrl, target, u) if t < t_click else target
    if t > t_click + 0.35:
        drift = smooth((t - t_click - 0.35) / 0.5)
        pos = (target[0] + 16 * drift, target[1] + 10 * drift)
    # aura / button glow around target
    pre = smooth(clamp((t - (t_click - 0.22)) / 0.22))
    post = math.exp(-max(0.0, t - t_click) * 2.8) if t >= t_click else 1.0
    ga = clamp(pre * post) if t <= t_click + 0.9 else 0.0
    if ga > 0.01:
        glow_circle(base, target, 34, color=glow_color, blur=30 + 10 * ga, alpha=0.85 * ga)
        glow_circle(base, target, 20, color=(255, 214, 170, 200), blur=10, alpha=0.65 * ga)
    # path arrow
    if path and t < t_click + 0.35:
        pa = smooth(clamp((t - (t_start - 0.12)) / 0.25))
        pf = 0.6 * pa if t < t_start else (0.65 + 0.30 * u)
        if t > t_click:
            pf = 0.95 + 0.05 * clamp((t - t_click) / 0.2)
            pa *= 1.0 - clamp((t - t_click) / 0.35)
        draw_dashed_bezier(base, start, ctrl, target, upto=pf, alpha=pa * 0.9)
    ov = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(ov)
    # ripples
    if t >= t_click:
        dt = t - t_click
        for k in range(3):
            q = (dt - k * 0.07) / 0.62
            if 0 <= q <= 1:
                r = 16 + 86 * ease_out(q)
                a = int(235 * (1 - q) ** 1.5)
                d.ellipse((target[0] - r, target[1] - r, target[0] + r, target[1] + r),
                          outline=(255, 165, 95, a), width=max(2, int(6 * (1 - q) + 1)))
                if k == 0:
                    d.ellipse((target[0] - r * 0.55, target[1] - r * 0.55, target[0] + r * 0.55, target[1] + r * 0.55),
                              outline=(255, 226, 190, int(a * 0.55)), width=2)
    _clip_paste(base, ov, 0, 0)
    # cursor scale: enlarge on approach + bump at click
    hover = smooth(clamp((u - 0.5) / 0.5))
    click_bump = 0.35 * math.exp(-((t - t_click) / 0.11) ** 2)
    scale = 1.45 + 0.55 * hover + click_bump
    ca = 1.0
    if t > t_click + 0.65:
        ca = 1.0 - smooth(clamp((t - t_click - 0.65) / (t_hide - 0.65)))
    draw_cursor(base, pos, scale=round(scale, 1), alpha=ca * 0.98)


@lru_cache(maxsize=8)
def _burst_params(seed: int, n: int, rmax: float):
    rng = random.Random(seed)
    out = []
    for i in range(n):
        ang = rng.uniform(0, 2 * math.pi)
        rad = rmax * (0.16 + 0.84 * rng.random() ** 0.75)
        size = rng.uniform(2.2, 6.4)
        kind = rng.choice([0, 0, 0, 1, 1, 2])
        delay = rng.uniform(0.0, 0.05)
        out.append((ang, rad, size, kind, delay))
    return out


def draw_burst(base, t, t0, center, seed=1, n=88, rmax=420, life=0.62, glow_size=200, glow_alpha=115):
    p = (t - t0) / life
    if p < 0 or p > 1:
        return
    cx, cy = center
    ep = 1.0 - (1.0 - p) ** 2.4
    # soft bloom behind
    ga = glow_alpha * (1 - p) ** 1.4
    glow_circle(base, (cx, cy), glow_size * (0.55 + 0.55 * ep), color=(255, 116, 46, 170), blur=70, alpha=ga / 170.0)
    glow_circle(base, (cx, cy), glow_size * 0.45, color=(255, 205, 140, 180), blur=36, alpha=ga / 200.0 * (1 - p))
    ov = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(ov)
    for (ang, rad, size, kind, delay) in _burst_params(seed, n, rmax):
        pp = clamp((p - delay) / (1 - delay))
        if pp <= 0 or pp >= 1:
            continue
        e = 1.0 - (1.0 - pp) ** 2.6
        e2 = 1.0 - (1.0 - clamp(pp - 0.07)) ** 2.6
        x1 = cx + math.cos(ang) * rad * e
        y1 = cy + math.sin(ang) * rad * e * 0.86 + 46 * pp * pp
        x0 = cx + math.cos(ang) * rad * e2
        y0 = cy + math.sin(ang) * rad * e2 * 0.86 + 46 * max(0, pp - 0.07) ** 2
        a = int(245 * (1 - pp) ** 1.25)
        col = [(255, 134, 58), (255, 190, 110), (255, 244, 228)][kind]
        w = max(1, int(size * (1 - pp * 0.65)))
        d.line((x0, y0, x1, y1), fill=col + (a,), width=w)
        if kind != 2:
            d.ellipse((x1 - w / 2, y1 - w / 2, x1 + w / 2, y1 + w / 2), fill=col + (min(255, a + 20),))
    _clip_paste(base, ov, 0, 0)


# ---------------------------------------------------------------- generic drawing pieces
def draw_eyebrow(d, x, y, text, color=ORANGE_P, size=24):
    # small orange dash + tracked-ish uppercase label
    d.rounded_rectangle((x, y + 12, x + 34, y + 16), radius=2, fill=ORANGE_L)
    d.text((x + 48, y), text, font=F(size, "bold"), fill=color, anchor="la")


def draw_title(d, x, y, text, size=86, weight="black", fill=INK, anchor="la"):
    d.text((x, y), text, font=F(size, weight), fill=fill, anchor=anchor)


def draw_soft_shadow_text(d, x, y, text, ft, fill, anchor="la"):
    d.text((x + 2, y + 3), text, font=ft, fill=(0, 0, 0, 140), anchor=anchor)
    d.text((x, y), text, font=ft, fill=fill, anchor=anchor)


def check_row(d, x, y, text, sub=None, ft=None, color=ORANGE_L, icon="check"):
    ft = ft or F(31, "medium")
    # icon circle
    r = 17
    d.ellipse((x, y + 2, x + 2 * r, y + 2 + 2 * r), fill=(255, 138, 61, 32), outline=(255, 138, 61, 190), width=2)
    if icon == "check":
        d.line((x + 9, y + 21, x + 15, y + 27, x + 26, y + 13), fill=ORANGE_P, width=3, joint="curve")
    else:
        d.ellipse((x + 12, y + 14, x + 22, y + 24), fill=ORANGE_P)
    d.text((x + 50, y - 2), text, font=ft, fill=INK, anchor="la")
    if sub:
        d.text((x + 50, y + 39), sub, font=F(21, "regular"), fill=MUTED, anchor="la")


def pointer_arrow(d, x0, y0, x1, y1, color=ORANGE_L, width=4, head=16, alpha=255):
    """Simple straight orange arrow with head."""
    col = color[:3] + (alpha,)
    d.line((x0, y0, x1, y1), fill=col, width=width)
    ang = math.atan2(y1 - y0, x1 - x0)
    left = (x1 - head * math.cos(ang) + head * 0.55 * math.sin(ang), y1 - head * math.sin(ang) - head * 0.55 * math.cos(ang))
    right = (x1 - head * math.cos(ang) - head * 0.55 * math.sin(ang), y1 - head * math.sin(ang) + head * 0.55 * math.cos(ang))
    d.polygon([(x1, y1), left, right], fill=col)


def draw_logo(base, cx, cy, size, glow=0.0, glow_color=(255, 120, 50, 160), rotate=0.0):
    if glow > 0:
        glow_circle(base, (cx, cy), size * 0.72, color=glow_color, blur=int(size * 0.35), alpha=glow)
    img = logo_size(int(size))
    if rotate:
        img = img.rotate(rotate, resample=Image.Resampling.BICUBIC, expand=True)
    _clip_paste(base, img, int(cx - img.width / 2), int(cy - img.height / 2))


def draw_chapter_left(base, x, y, eyebrow, title, lines, chips=None, accent=ORANGE_L, bullet_chips=False):
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, x, y, eyebrow)
    draw_title(d, x, y + 46, title, size=88, weight="black", fill=INK)
    yy = y + 170
    for line in lines:
        d.text((x, yy), line, font=F(31, "regular"), fill=(213, 222, 237, 255), anchor="la")
        yy += 46
    if chips:
        cx_, cy_ = x, yy + 22
        for i, ch in enumerate(chips):
            w = int(F(24, "bold").getlength(ch) + 36)
            if cx_ + w > x + 590:
                cx_ = x
                cy_ += 58
            pill(base, cx_, cy_, ch, F(24, "bold"), fill=(255, 138, 61, 24),
                 border=(255, 138, 61, 140), fg=ORANGE_P)
            cx_ += w + 12
    return yy


# ================================================================ SCENES
# ---------- Hook: 0.0–5.0
def phase_intro(t):
    base = BG.copy()
    d = ImageDraw.Draw(base, "RGBA")
    p = ease_out(clamp(t / 0.52))
    glow_circle(base, (960, 455), 190 + 70 * p, color=(255, 118, 48, 170), blur=80, alpha=0.65 * p)
    draw_logo(base, 960, 455, 160 * (0.72 + 0.28 * p) + 6 * math.sin(t * 3), glow=0.55 * p)
    # rotating ring accent
    ring = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    dr = ImageDraw.Draw(ring)
    r = 150
    for k in range(3):
        a0 = (t * 40 + k * 120) % 360
        dr.arc((960 - r, 455 - r, 960 + r, 455 + r), a0, a0 + 62, fill=(255, 150, 85, int(130 * p)), width=3)
    _clip_paste(base, ring, 0, 0)
    d = ImageDraw.Draw(base, "RGBA")
    draw_rich(d, 960, 585, [("Knot ", INK), ("结记", ORANGE_P)], F(86, "black"), INK, anchor="ma")
    d.text((960, 700), "跨端加密记事与待办", font=F(30, "regular"), fill=(205, 216, 233, int(255 * p)), anchor="ma")
    draw_burst(base, t, 0.30, (960, 455), seed=101, n=92, rmax=430, life=0.68, glow_size=220, glow_alpha=125)
    return base


def phase_hook(t):
    base = BG.copy()
    # warm glow behind action
    glow_circle(base, (1430, 430), 300, color=(255, 105, 40, 95), blur=110, alpha=0.85)
    d = ImageDraw.Draw(base, "RGBA")
    lt = t - 0.55
    # left headline
    a = smooth(clamp(lt / 0.28))
    d.text((176, 258 + (1 - a) * 16), "待办记在电脑上，", font=F(78, "bold"), fill=(int(255 * a), int(250 * a), int(245 * a), 255), anchor="la")
    d.text((166, 362 + (1 - a) * 18), "出门就", font=F(118, "black"), fill=INK, anchor="la")
    d.text((486, 356 + (1 - a) * 18), "忘了？", font=F(124, "black"), fill=ORANGE_L, anchor="la")
    d.rounded_rectangle((176, 540, 300, 547), radius=4, fill=(255, 138, 61, int(230 * a)))
    d.text((176, 574), "不是没记，是记在了带不走的地方。", font=F(31, "regular"), fill=(203, 214, 232, int(255 * a)), anchor="la")
    # three mini chips
    yy = 686
    items = [("电脑上记的", (255, 255, 255, 225), (24, 35, 54, 200)),
             ("出门就断线", (255, 194, 144, 255), (70, 34, 18, 210)),
             ("真的忘了", (255, 255, 255, 230), (24, 35, 54, 200))]
    xx = 176
    for i, (txt, fg, bg) in enumerate(items):
        px = xx + i * 0
        w = int(F(26, "bold").getlength(txt) + 40)
        pill(base, px, yy, txt, F(26, "bold"), fill=bg, border=(255, 255, 255, 38), fg=fg)
        if i < 2:
            pointer_arrow(d, px + w + 12, yy + 25, px + w + 48, yy + 25, color=ORANGE_L, width=3, head=11)
        xx += w + 64
    # right: laptop + todo card drifting away
    # laptop outline
    lap = (1230, 592, 1616, 772)
    glass(base, lap, radius=18, fill=(12, 21, 36, 190), border=(255, 255, 255, 40), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.rounded_rectangle((1200, 770, 1648, 794), radius=10, fill=(29, 42, 64, 225), outline=(255, 255, 255, 36), width=1)
    d.text((1423, 654), "桌面端", font=F(22, "bold"), fill=(170, 186, 210, 220), anchor="ma")
    d.text((1423, 688), "待办只留在这块屏幕里", font=F(20, "regular"), fill=(120, 137, 162, 230), anchor="ma")
    # dashed flight path
    pth = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    dp = ImageDraw.Draw(pth)
    ctrl0 = (1490, 420)
    p0 = (1430, 500)
    p2 = (1735, 285)
    draw_dashed_bezier(base, p0, ctrl0, p2, upto=clamp((lt - 0.15) / 2.4), alpha=0.75, width=3, dash=12, gap=10, arrow=True)
    # todo card image
    card_w, card_h = 390, 250
    card = Image.new("RGBA", (card_w + 60, card_h + 60), (0, 0, 0, 0))
    dc = ImageDraw.Draw(card)
    dc.rounded_rectangle((30, 42, 30 + card_w, 42 + card_h), radius=22, fill=(0, 0, 0, 110))
    card = card.filter(ImageFilter.GaussianBlur(0))  # keep sharp
    dc = ImageDraw.Draw(card)
    dc.rounded_rectangle((30, 30, 30 + card_w, 30 + card_h), radius=24, fill=(19, 30, 49, 248),
                         outline=(255, 148, 84, 210), width=2)
    dc.rounded_rectangle((30, 30, 30 + card_w, 30 + 66), radius=24, fill=(255, 138, 61, 32))
    dc.text((56, 46), "本周待办", font=F(22, "bold"), fill=ORANGE_P, anchor="la")
    dc.text((56 + card_w - 54, 46), "1 项", font=F(20, "regular"), fill=MUTED, anchor="ra")
    dc.rounded_rectangle((58, 118, 96, 156), radius=8, outline=(255, 176, 122, 230), width=3)
    dc.text((116, 112), "周五前发版", font=F(37, "bold"), fill=(255, 247, 238, 255), anchor="la")
    dc.text((116, 166), "确认发布清单 · 通知团队", font=F(21, "regular"), fill=MUTED, anchor="la")
    dc.line((58, 218, 30 + card_w - 28, 218), fill=(255, 255, 255, 34), width=1)
    dc.text((58, 230), "记在电脑上", font=F(19, "regular"), fill=(130, 145, 169, 255), anchor="la")
    dc.text((30 + card_w - 28, 230), "带不走", font=F(19, "bold"), fill=ORANGE_P, anchor="ra")
    # animate card: starts near laptop, drifts up-right and rotates, fades near end
    appear = smooth(clamp((lt - 0.05) / 0.35))
    drift = smooth(clamp((lt - 0.55) / 3.4))
    rot = 10.0 * drift
    cx_ = lerp(1410, 1640, drift)
    cy_ = lerp(512, 352, drift) + 8 * math.sin(lt * 2.1)
    fade = 1.0 - 0.55 * smooth(clamp((lt - 3.1) / 1.1))
    rot_img = card.rotate(-rot, resample=Image.Resampling.BICUBIC, expand=True)
    rot_img = _alpha(rot_img, appear * fade)
    _clip_paste(base, rot_img, int(cx_ - rot_img.width / 2), int(cy_ - rot_img.height / 2))
    # question mark bubble
    qa = smooth(clamp((lt - 1.9) / 0.35))
    if qa > 0:
        qx, qy = 1690, 262 - 6 * math.sin(lt * 2.6)
        glow_circle(base, (qx, qy), 50, color=(255, 130, 55, 120), blur=30, alpha=0.6 * qa)
        d = ImageDraw.Draw(base, "RGBA")
        d.ellipse((qx - 47 * qa, qy - 47 * qa, qx + 47 * qa, qy + 47 * qa), fill=(24, 35, 55, 242),
                  outline=(255, 152, 86, 230), width=2)
        d.text((qx, qy - 3), "?", font=F(int(58 * qa) + 4, "black"), fill=ORANGE_P, anchor="mm")
    # residual burst from intro
    draw_burst(base, t, 0.30, (960, 455), seed=101, n=92, rmax=430, life=0.68, glow_size=220, glow_alpha=125)
    return base


def scene_hook(t):
    return render_phased([(0.0, phase_intro), (0.55, phase_hook)], t, blend=0.24)


# ---------- Positioning: 5.0–15.0
def phase_pos_a(t):
    base = BG.copy()
    glow_circle(base, (960, 420), 340, color=(255, 112, 46, 100), blur=120, alpha=0.9)
    d = ImageDraw.Draw(base, "RGBA")
    lt = t - 5.0
    # logo lockup
    la = smooth(clamp(lt / 0.35))
    draw_logo(base, 960, 318 - 10 * (1 - la), 142, glow=0.5 * la, glow_color=(255, 120, 50, 150))
    draw_rich(d, 960, 414, [("Knot ", INK), ("结记", ORANGE_P)], F(104, "black"), INK, anchor="ma")
    d.text((960, 548), "跨端协作的加密记事 + 待办", font=F(38, "medium"), fill=(222, 231, 244, 255), anchor="ma")
    # sweeping underline
    lw = 520 * ease_out(clamp((lt - 0.35) / 0.6))
    d.rounded_rectangle((960 - lw / 2, 606, 960 + lw / 2, 611), radius=3, fill=(255, 138, 61, 230))
    # feature pills staggered
    pills = ["端到端加密", "多端同步", "多人协作", "离线优先"]
    widths = [d.textlength(p, font=F(28, "bold")) + 68 for p in pills]
    total = sum(widths) + 18 * 3
    x = 960 - total / 2
    for i, p in enumerate(pills):
        pa = ease_out_back(clamp((lt - 0.55 - i * 0.13) / 0.36))
        y = 676 + (1 - pa) * 16
        if pa > 0.01:
            w = widths[i]
            al = clamp(pa)
            d.rounded_rectangle((x, y, x + w, y + 52), radius=26, fill=(16, 27, 45, int(210 * al)),
                                outline=(255, 138, 61, int(150 * al)), width=2)
            d.ellipse((x + 20, y + 22, x + 28, y + 30), fill=(255, 150, 84, int(255 * al)))
            d.text((x + 40, y + 25), p, font=F(28, "bold"), fill=(255, 238, 224, int(255 * al)), anchor="lm")
        x += widths[i] + 18
    # tiny footer
    d.text((960, 768), "Tauri 2  ·  Vue 3  ·  Rust  ·  .NET 10", font=F(20, "regular"), fill=(125, 142, 168, 255), anchor="ma")
    return base


def phase_pos_b(t):
    base = BG.copy()
    lt = t - 8.3
    d = ImageDraw.Draw(base, "RGBA")
    # left column
    x = 118
    draw_eyebrow(d, x, 214, "NO SIGN-UP  ·  不用注册")
    draw_title(d, x, 258, "一串身份串", size=78, weight="black")
    d.text((x, 356), "就是账号，也是恢复码", font=F(38, "medium"), fill=(226, 234, 246, 255), anchor="la")
    d.text((x, 418), "不用邮箱，不用密码，也没有注册流程。", font=F(28, "regular"), fill=MUTED, anchor="la")
    check_row(d, x, 492, "没有邮箱", sub="本机生成身份，不绑定手机号")
    check_row(d, x, 586, "没有密码", sub="挑战-签名登录，服务端只存公钥")
    # micro note
    pill(base, x, 704, "身份串丢失后无法找回 · 请离线备份", F(22, "medium"),
         fill=(255, 180, 90, 24), border=(255, 170, 90, 100), fg=(255, 201, 150, 255), pad_x=18, pad_y=10)
    # right screenshot
    cam_anim = ease_in_out(clamp((lt - 1.15) / 0.75))
    cam = cam_mix(BASE_CAM, (1010.0, 450.0, 1.42), cam_anim)
    draw_browser(base, "00_setup.png", cam, glow=True)
    # simulated click on 生成身份串 (source 1030, 628)
    target = cam_point((1010.0, 450.0, 1.42), 1030.0, 669.0)
    # zoom starts at lt=1.15 (abs 9.45), cursor from 10.15 to 11.05, click 11.05
    click_abs = 11.05
    focus_t = t - 11.15
    if focus_t > 0:
        draw_cam_and_focus(base, "00_setup.png", (1010.0, 450.0, 1.42),
                           (852.0, 638.0, 1210.0, 702.0), "生成身份串", "得到账号 + 恢复码",
                           focus_t, label_pos=(880, 700), darken=0.46, label_w=360, tag=False)
    # motion overlays
    draw_click_motion(base, t, 10.18, click_abs, (1705.0, 742.0), target,
                      ctrl=(1530.0, 790.0), t_hide=1.05)
    return base


def scene_position(t):
    return render_phased([(5.0, phase_pos_a), (8.3, phase_pos_b)], t, blend=0.28)


# ---------- Scene 1: 随手记 15.0–25.0
def phase_s1_a(t):
    base = BG.copy()
    lt = t - 15.0
    d = ImageDraw.Draw(base, "RGBA")
    draw_chapter_left(base, 118, 210, "场景 01  /  USE CASE", "随手记",
                      ["开会、看书、突然想到，", "先记下来。打上标签，", "回头一眼就能找到。"],
                      chips=["#发布", "#加密", "#同步", "#离线"])
    # small note card in left bottom
    glass(base, (118, 700, 610, 806), radius=18, fill=(14, 23, 39, 200), border=(255, 255, 255, 28), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.text((144, 720), "本地保存  ·  Markdown 渲染  ·  标签筛选", font=F(22, "medium"), fill=(203, 214, 231, 255), anchor="la")
    d.text((144, 758), "一件小事，30 秒记完；标签一打，回头好找。", font=F(19, "regular"), fill=(130, 147, 172, 255), anchor="la")
    cam = cam_mix(BASE_CAM, (750.0, 445.0, 1.05), ease_in_out(clamp(lt / 3.0)))
    draw_browser(base, "01_release_note.png", cam, glow=True)
    return base


def phase_s1_b(t):
    base = BG.copy()
    lt = t - 18.0
    d = ImageDraw.Draw(base, "RGBA")
    draw_chapter_left(base, 118, 210, "场景 01  /  随手记", "本地搜索",
                      ["标题、正文、待办项，", "在本地直接过滤。", "输入关键词，马上看到结果。"],
                      chips=["不联网也能搜", "即时过滤"])
    # stat card in left bottom
    glass(base, (118, 690, 610, 812), radius=20, fill=(14, 23, 39, 215), border=(255, 138, 61, 90), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.text((144, 712), "本地搜索", font=F(22, "bold"), fill=ORANGE_P, anchor="la")
    d.text((144, 744), "3 / 4", font=F(54, "black"), fill=(255, 246, 236, 255), anchor="la")
    d.text((324, 764), "条演示记录命中「加密」", font=F(23, "regular"), fill=(196, 209, 228, 255), anchor="la")
    draw_browser(base, "04_search_filter.png", (430.0, 360.0, 1.5), glow=True)
    # click search box at source (398, 191)
    target = cam_point((430.0, 360.0, 1.5), 398.0, 191.0)
    # click at 18.95 -> focus from 19.1
    focus_t = t - 19.1
    if focus_t > 0:
        draw_cam_and_focus(base, "04_search_filter.png", (430.0, 360.0, 1.5),
                           (246.0, 156.0, 600.0, 226.0), "本地搜索", "输入「加密」，3 / 4 条命中",
                           focus_t, label_pos=(1010, 420), darken=0.48, label_w=390, tag=False)
    draw_click_motion(base, t, 18.2, 18.95, (1640.0, 742.0), target, ctrl=(1420.0, 760.0), t_hide=1.2)
    return base


def phase_s1_c(t):
    base = BG.copy()
    lt = t - 21.8
    d = ImageDraw.Draw(base, "RGBA")
    draw_chapter_left(base, 118, 210, "场景 01  /  随手记", "标签归档",
                      ["发布、加密、同步、离线……", "标签一点，内容自己排好队。", "笔记和待办，共用一套标签。"],
                      chips=["#发布", "#加密", "#同步", "#离线"])
    cam = cam_mix(BASE_CAM, (520.0, 330.0, 1.30), ease_in_out(clamp(lt / 0.7)))
    draw_browser(base, "03_sync_note.png", cam, glow=True)
    # highlight tag filter row (source 248..700, 102..168) with outline, no darkening
    a = smooth(clamp((lt - 0.55) / 0.3))
    if a > 0:
        r = cam_rect(cam, (246.0, 102.0, 700.0, 168.0))
        d2 = ImageDraw.Draw(base, "RGBA")
        glow_ring(base, r, radius=14, color=(255, 138, 61, 170), blur=12, grow=3, width=7, alpha=a)
        d2.rounded_rectangle(r, radius=14, outline=(255, 156, 86, int(240 * a)), width=3)
        # small callout below
        draw_callout(base, r, "标签筛选", "点击标签，只留下这类记录", a, (int(r[0] + 20), int(r[3] + 26)), label_w=360)
    return base


def scene_s1(t):
    return render_phased([(15.0, phase_s1_a), (18.0, phase_s1_b), (21.8, phase_s1_c)], t, blend=0.24)


# ---------- Scene 2: 团队共享 25.0–35.0
def phase_s2_a(t):
    base = BG.copy()
    lt = t - 25.0
    d = ImageDraw.Draw(base, "RGBA")
    draw_chapter_left(base, 118, 205, "场景 02  /  USE CASE", "团队共享",
                      ["建一个组织，把发布清单", "和待办放进去。", "谁改了哪条，历史里都查得到。"],
                      chips=["同一个组织", "条目权限", "评论 @", "修改历史"])
    # org card
    glass(base, (118, 720, 610, 808), radius=18, fill=(14, 23, 39, 205), border=(255, 255, 255, 28), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.rounded_rectangle((140, 742, 184, 786), radius=12, fill=(255, 138, 61, 50), outline=(255, 138, 61, 170), width=2)
    d.text((162, 764), "产", font=F(22, "bold"), fill=ORANGE_P, anchor="mm")
    d.text((198, 744), "产品工作室", font=F(24, "bold"), fill=INK, anchor="la")
    d.text((198, 774), "邀请串直通入组 · 成员按角色与拼音排序", font=F(18, "regular"), fill=MUTED, anchor="la")
    cam = cam_mix(BASE_CAM, (750.0, 450.0, 1.05), ease_in_out(clamp(lt / 4.0)))
    draw_browser(base, "01_release_note.png", cam, glow=True)
    # click list item 本周发布待办 (source 380, 236) at t=28.95
    target = cam_point(cam, 385.0, 236.0)
    # freeze click target at the end-of-phase cam
    end_cam = (750.0, 450.0, 1.05)
    target = cam_point(end_cam, 385.0, 236.0)
    # outline the list item before click
    a = smooth(clamp((lt - 2.9) / 0.3))
    if a > 0:
        r = cam_rect(cam, (250.0, 205.0, 562.0, 270.0))
        glow_ring(base, r, radius=14, color=(255, 138, 61, 170), blur=12, grow=3, width=7, alpha=a)
        ImageDraw.Draw(base, "RGBA").rounded_rectangle(r, radius=14, outline=(255, 156, 86, int(235 * a)), width=3)
    draw_click_motion(base, t, 28.05, 28.95, (1640.0, 740.0), target, ctrl=(1390.0, 720.0), t_hide=0.6)
    return base


def phase_s2_b(t):
    base = BG.copy()
    d = ImageDraw.Draw(base, "RGBA")
    draw_chapter_left(base, 118, 205, "场景 02  /  团队共享", "清单和待办",
                      ["发布清单、待办，都挂在", "同一个组织里。", "勾掉一项，剩余数马上更新。"],
                      chips=["同一份清单", "实时剩余数", "修改历史"])
    glass(base, (118, 720, 610, 808), radius=18, fill=(14, 23, 39, 205), border=(255, 255, 255, 28), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.text((142, 742), "历史可查", font=F(22, "bold"), fill=ORANGE_P, anchor="la")
    d.text((142, 774), "字段级 diff：标题 / 正文 / 标签 / 待办项", font=F(19, "regular"), fill=MUTED, anchor="la")
    cam = (1040.0, 300.0, 1.32)
    name = "05_todo_before_check.png" if t < 31.0 else "06_todo_editor.png"
    draw_browser(base, name, cam, glow=True,
                 title="Knot 结记 · 实时界面" if t < 31.0 else "Knot 结记 · 勾选后")
    target = cam_point(cam, 628.0, 221.0)
    # after click: focus on completed row + remaining counter
    focus_t = t - 31.05
    if focus_t > 0:
        rect_src = cam_rect(cam, (600.0, 196.0, 1450.0, 246.0))
        # manual focus only on row + small counter badge (custom hole is row)
        draw_cam_and_focus(base, "06_todo_editor.png", cam, (598.0, 192.0, 1458.0, 250.0),
                           "勾选完成", "剩余 3 / 4，已完成行加删除线",
                           focus_t, label_pos=(1120, 568), darken=0.50, label_w=420, tag=False)
        # mini badge for counter (top-left inside screenshot)
        b = smooth(clamp((focus_t - 0.1) / 0.25))
        if b > 0:
            r = cam_rect(cam, (618.0, 22.0, 706.0, 54.0))
            dd = ImageDraw.Draw(base, "RGBA")
            dd.rounded_rectangle((r[0] - 10, r[1] - 7, r[2] + 10, r[3] + 7), radius=10,
                                 fill=(255, 138, 61, int(40 * b)), outline=(255, 156, 86, int(220 * b)), width=2)
    # click motion from checkbox-approach to checkbox, click at 31.0
    draw_click_motion(base, t, 30.0, 31.0, (1450.0, 740.0), target, ctrl=(1200.0, 640.0), t_hide=1.35)
    return base


def scene_s2(t):
    return render_phased([(25.0, phase_s2_a), (29.0, phase_s2_b)], t, blend=0.24)


# ---------- Scene 3: 到点提醒 35.0–45.0
def phase_s3_a(t):
    base = BG.copy()
    lt = t - 35.0
    d = ImageDraw.Draw(base, "RGBA")
    draw_chapter_left(base, 118, 205, "场景 03  /  USE CASE", "到点提醒",
                      ["待办设好截止时间，", "重复待办勾完自动顺延。", "到期了，提醒中心统一处理。"],
                      chips=["截止时间", "每天 / 工作日 / 每周 / 每月", "稍后 10 分钟 / 1 小时"])
    glass(base, (118, 720, 640, 808), radius=18, fill=(14, 23, 39, 205), border=(255, 255, 255, 28), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.text((142, 742), "到点提醒", font=F(22, "bold"), fill=ORANGE_P, anchor="la")
    d.text((142, 774), "系统通知 + 提醒历史；桌面端关闭窗口后仍在托盘运行", font=F(19, "regular"), fill=MUTED, anchor="la")
    cam = cam_mix(BASE_CAM, (1240.0, 275.0, 1.36), ease_in_out(clamp((lt - 0.15) / 0.8)))
    draw_browser(base, "06_todo_editor.png", cam, glow=True)
    focus_t = t - 36.15
    if focus_t > 0:
        draw_cam_and_focus(base, "06_todo_editor.png", (1240.0, 275.0, 1.36),
                           (1128.0, 142.0, 1438.0, 352.0), "截止时间 + 重复规则", "到期提醒，重复待办自动顺延",
                           focus_t, label_pos=(1030, 592), darken=0.52, label_w=400, tag=False)
    return base


def phase_s3_b(t):
    base = BG.copy()
    lt = t - 39.0
    d = ImageDraw.Draw(base, "RGBA")
    draw_chapter_left(base, 118, 205, "场景 03  /  到点提醒", "所有待办",
                      ["不同组织的待办，", "聚在同一个视图里。", "逾期、以后、无日期，自动分组。"],
                      chips=["我的待办", "跨组织聚合", "一眼看清"])
    # stats row in left card
    glass(base, (118, 680, 640, 808), radius=20, fill=(14, 23, 39, 215), border=(255, 255, 255, 30), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    stats = [("已逾期", "1", RED), ("以后", "1", ORANGE_L), ("无日期", "1", (150, 168, 198, 255))]
    sx = 146
    for label, num, col in stats:
        d.text((sx, 702), label, font=F(21, "medium"), fill=col, anchor="la")
        d.text((sx, 730), num, font=F(46, "black"), fill=(255, 246, 236, 255), anchor="la")
        sx += 150
    # screenshot with zoom to left list
    cam = cam_mix((750.0, 475.0, 1.04), (430.0, 310.0, 1.48), ease_in_out(clamp((lt - 0.25) / 0.85)))
    draw_browser(base, "07_my_todos.png", cam, glow=True)
    end_cam = (430.0, 310.0, 1.48)
    focus_t = t - 40.2
    if focus_t > 0:
        hole_src = (236.0, 58.0, 568.0, 356.0)
        e = smooth(clamp(focus_t / 0.28))
        rect = cam_rect(end_cam, hole_src)
        # custom focus (draw_cam_and_focus handles outline + callout); use label on the right
        draw_cam_and_focus(base, "07_my_todos.png", end_cam, hole_src, None, None,
                           focus_t, label_pos=(1372, 300), darken=0.62, label_w=340, tag=False)
        # external three-row callout on the right
        a = smooth(clamp((focus_t - 0.18) / 0.3))
        if a > 0:
            bx, by, bw, bh = 1372, 300, 350, 268
            glass(base, (bx, by, bx + bw, by + bh), radius=18, fill=(12, 20, 35, 244), border=(255, 138, 61, 140),
                  shadow=True, border_w=2, glow_color=(255, 120, 45, int(50 * a)), glow_blur=18, glow_grow=2)
            dd = ImageDraw.Draw(base, "RGBA")
            rows = [("已逾期", "先处理", RED), ("以后", "排期", ORANGE_L), ("无日期", "找时间", (160, 178, 208, 255))]
            # which row is active (42.5–43.3 overdue, 43.3–44.1 later, 44.1+ none -> all shown)
            tt = t - 42.45
            active = 0 if tt < 0.85 else 1 if tt < 1.7 else 2 if tt < 2.65 else -1
            if tt < 0:
                active = -1
            for i, (lab, act, col) in enumerate(rows):
                ry = by + 22 + i * 78
                if i == active:
                    dd.rounded_rectangle((bx + 14, ry - 6, bx + bw - 14, ry + 62), radius=14,
                                         fill=(255, 138, 61, 34), outline=(255, 156, 86, int(210 * a)), width=2)
                dd.ellipse((bx + 32, ry + 18, bx + 44, ry + 30), fill=col)
                dd.text((bx + 58, ry + 6), lab, font=F(29, "bold"), fill=INK if i == active else (226, 232, 242, 255), anchor="la")
                pill(base, bx + bw - 24, ry + 6, act, F(21, "bold"), anchor="r",
                     fill=(255, 138, 61, 36) if i == active else (255, 255, 255, 14),
                     border=(255, 138, 61, 160) if i == active else (255, 255, 255, 35),
                     fg=ORANGE_P if i == active else MUTED, pad_x=14, pad_y=6)
            # connector from callout to hole
            dd = ImageDraw.Draw(base, "RGBA")
            hx0, hy0, hx1, hy1 = rect
            dd.line((bx - 2, by + bh / 2, hx1 + 6, by + bh / 2), fill=(255, 150, 80, int(190 * a)), width=3)
            dd.ellipse((hx1 - 2, by + bh / 2 - 8, hx1 + 14, by + bh / 2 + 8), fill=(255, 138, 61, int(240 * a)))
        # subtle sequential ring inside list
        if focus_t > 0.25:
            groups = [(238.0, 62.0, 566.0, 150.0), (238.0, 158.0, 566.0, 258.0), (238.0, 266.0, 566.0, 354.0)]
            tt = t - 42.45
            idx = 0 if tt < 0.85 else 1 if tt < 1.7 else 2 if tt < 2.65 else -1
            if idx >= 0:
                gr = cam_rect(end_cam, groups[idx])
                dd = ImageDraw.Draw(base, "RGBA")
                dd.rounded_rectangle(gr, radius=12, fill=(255, 138, 61, 26), outline=(255, 156, 86, 220), width=2)
    return base


def scene_s3(t):
    return render_phased([(35.0, phase_s3_a), (39.0, phase_s3_b)], t, blend=0.26)


# ---------- Feature 1: 端到端加密 45.0–53.0
def shield_shape(cx, cy, w, h):
    """Return polygon points for a simple shield."""
    pts = []
    # top edge with slight curve via points
    for i in range(21):
        u = i / 20
        x = cx - w / 2 + u * w
        y = cy - h / 2 + 14 * math.cos((u - 0.5) * math.pi)
        pts.append((x, y))
    # right side curve to bottom point
    for i in range(1, 16):
        u = i / 15
        x = cx + w / 2 * (1 - u ** 1.7)
        y = cy - h / 2 + h * 0.20 + u * h * 0.80 - 18 * u * (1 - u)
        pts.append((x, y))
    for i in range(1, 16):
        u = i / 15
        x = cx - w / 2 * (u ** 1.7)
        y = cy + h / 2 - u * h * 0.80 + 18 * u * (1 - u)
        pts.append((x, y))
    # left side upward
    for i in range(1, 15):
        u = i / 14
        x = cx - w / 2
        y = cy - h / 2 + h * 0.2 - u * h * 0.2
        pts.append((x, y))
    return pts


def phase_f1_a(t):
    base = BG.copy()
    lt = t - 45.0
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 118, 168, "核心功能 01  /  ENCRYPTION")
    draw_title(d, 118, 210, "先看加密", size=78, weight="black")
    d.text((120, 318), "标题、正文、附件，先在本地加密；", font=F(30, "regular"), fill=(213, 222, 237, 255), anchor="la")
    d.text((120, 364), "服务端拿到的只有密文。", font=F(30, "regular"), fill=(213, 222, 237, 255), anchor="la")

    # layout anchors
    card_x, card_w, card_h = 560, 250, 74
    shield_c = (1120, 498)
    shield_w, shield_h = 300, 348
    # data cards (left of shield)
    labels = [("标题", 0.0), ("正文", 1.0), ("附件", 2.0)]
    for i, (lab, _) in enumerate(labels):
        y = 346 + i * 112
        # slide in
        a = ease_out(clamp((lt - 0.12 - i * 0.1) / 0.4))
        x = card_x - (1 - a) * 40
        glass(base, (x, y, x + card_w, y + card_h), radius=16, fill=(17, 28, 47, 226),
              border=(255, 255, 255, 34), shadow=True, shadow_alpha=80)
        d = ImageDraw.Draw(base, "RGBA")
        d.rounded_rectangle((x + 16, y + 18, x + 54, y + 56), radius=9, fill=(255, 138, 61, 28),
                            outline=(255, 138, 61, 160), width=2)
        d.text((x + 35, y + 37), lab[0], font=F(20, "bold"), fill=ORANGE_P, anchor="mm")
        d.text((x + 68, y + 15), lab, font=F(27, "bold"), fill=INK, anchor="la")
        d.text((x + 68, y + 48), "明文 · 留在本机", font=F(17, "regular"), fill=MUTED, anchor="la")
        # dashed connector + travelling packet
        pointer_arrow(d, x + card_w + 12, y + 37, shield_c[0] - 178, y + 37 + (shield_c[1] - (y + 37)) * -0.0, color=ORANGE_L, width=3, head=11, alpha=120)
        # animated dot along the connector
        for k in range(2):
            u = ((lt * 0.75 + k * 0.5 + i * 0.17) % 1.0)
            px = lerp(x + card_w + 24, shield_c[0] - 172, u)
            d.ellipse((px - 5, y + 32, px + 5, y + 42), fill=(255, 180, 110, int(220 * math.sin(math.pi * u))))

    # shield with glow
    pulse = 0.5 + 0.5 * math.sin(lt * 2.6)
    glow_circle(base, shield_c, 190, color=(255, 118, 48, 135), blur=70, alpha=0.55 + 0.25 * pulse)
    pts = shield_shape(shield_c[0], shield_c[1], shield_w, shield_h)
    # shadow + fill gradient-ish
    grad_shield = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    dg = ImageDraw.Draw(grad_shield)
    dg.polygon(pts, fill=(15, 26, 45, 246))
    _clip_paste(base, grad_shield.filter(ImageFilter.GaussianBlur(0.1)), 0, 0)
    d = ImageDraw.Draw(base, "RGBA")
    d.line(pts + [pts[0]], fill=(255, 152, 86, 240), width=5, joint="curve")
    # inner highlight
    inner = shield_shape(shield_c[0], shield_c[1] + 4, shield_w - 36, shield_h - 40)
    d.line(inner + [inner[0]], fill=(255, 255, 255, 30), width=2, joint="curve")
    # lock icon
    lx, ly = shield_c[0], shield_c[1] + 18
    d.arc((lx - 38, ly - 80, lx + 38, ly - 4), 180, 360, fill=(255, 190, 140, 250), width=12)
    d.line((lx - 38, ly - 42, lx - 38, ly - 8), fill=(255, 190, 140, 250), width=12)
    d.line((lx + 38, ly - 42, lx + 38, ly - 8), fill=(255, 190, 140, 250), width=12)
    d.rounded_rectangle((lx - 62, ly - 12, lx + 62, ly + 86), radius=20, fill=(255, 138, 61, 235),
                        outline=(255, 214, 176, 255), width=3)
    d.ellipse((lx - 10, ly + 24, lx + 10, ly + 44), fill=(45, 21, 10, 255))
    d.rounded_rectangle((lx - 4, ly + 38, lx + 4, ly + 62), radius=3, fill=(45, 21, 10, 255))
    d.text((shield_c[0], shield_c[1] + 148), "本地加密", font=F(26, "bold"), fill=(255, 236, 220, 255), anchor="ma")

    # ciphertext blocks (right)
    for i, w in enumerate((232, 190, 214, 168)):
        y = 414 + i * 52
        a = ease_out(clamp((lt - 0.45 - i * 0.1) / 0.4))
        if a <= 0:
            continue
        x = 1408 + (1 - a) * 36
        d.rounded_rectangle((x, y, x + w, y + 28), radius=9, fill=(255, 138, 61, int(30 * a)),
                            outline=(255, 138, 61, int(115 * a)), width=1)
        d.text((x + 14, y + 14), "AES-256-GCM  ▓▓▓▓", font=F(15, "bold", mono=True), fill=(255, 190, 140, int(230 * a)), anchor="lm")
    d.text((1408, 322), "服务端只存密文", font=F(30, "bold"), fill=INK, anchor="la")
    d.text((1408, 362), "看不到明文内容", font=F(22, "regular"), fill=MUTED, anchor="la")
    # arrow from shield to ciphertext
    pointer_arrow(d, shield_c[0] + 150, 610, 1396, 610, color=ORANGE_L, width=4, head=14, alpha=180)

    # explosion 2 at 46.00
    draw_burst(base, t, 46.00, shield_c, seed=202, n=90, rmax=360, life=0.62, glow_size=190, glow_alpha=120)
    return base


def phase_f1_b(t):
    base = BG.copy()
    lt = t - 47.0
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 110, 176, "核心功能 01  /  加密")
    draw_title(d, 110, 218, "本地加密", size=78, weight="black")
    check_row(d, 110, 354, "先加密，再上传", sub="标题、正文、附件在客户端完成加密")
    check_row(d, 110, 452, "每条记录独立密钥", sub="AES-256-GCM，由组织密钥包裹")
    check_row(d, 110, 550, "服务端只见密文", sub="拿不到标题、正文和附件内容")
    # mini flow diagram at left bottom
    glass(base, (110, 678, 650, 812), radius=18, fill=(14, 23, 39, 210), border=(255, 255, 255, 28), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    box_data = [("明文", 136, (255, 255, 255, 20)), ("本地加密", 248, (255, 138, 61, 46)), ("密文", 446, (255, 255, 255, 20)),
                ("服务端", 552, (255, 255, 255, 20))]
    for txt, bx, bg in box_data:
        bw = 84 if txt != "本地加密" else 136
        d.rounded_rectangle((bx, 744, bx + bw, 790), radius=12, fill=bg, outline=(255, 255, 255, 46), width=1)
        d.text((bx + bw / 2, 767), txt, font=F(23 if txt == "本地加密" else 22, "bold"), fill=ORANGE_P if txt == "本地加密" else (228, 236, 247, 255), anchor="mm")
    pointer_arrow(d, 224, 767, 244, 767, width=3, head=9)
    pointer_arrow(d, 388, 767, 442, 767, width=3, head=9)
    pointer_arrow(d, 536, 767, 548, 767, width=3, head=9)
    # moving packet along diagram
    u = (lt * 0.55) % 1.0
    px = lerp(140, 610, u)
    d.ellipse((px - 5, 760, px + 5, 770), fill=(255, 188, 128, 230))
    d.text((136, 700), "数据流", font=F(20, "bold"), fill=MUTED, anchor="la")

    # screenshot: camera zooms on content
    cam_anim = ease_in_out(clamp((lt - 0.1) / 0.75))
    cam = cam_mix((750.0, 475.0, 1.0), (1035.0, 378.0, 1.30), cam_anim)
    draw_browser(base, "02_encryption_note.png", cam, glow=True)
    end_cam = (1035.0, 378.0, 1.30)
    # two-stage focus: keys block then "server can't see" block
    if t >= 47.85:
        if t < 50.05:
            ft = t - 47.85
            draw_cam_and_focus(base, "02_encryption_note.png", end_cam,
                               (598.0, 304.0, 1238.0, 436.0), "每条记录独立密钥", "AES-256-GCM · 组织密钥包裹",
                               ft, label_pos=(1050, 604), darken=0.52, label_w=400, tag=False)
        else:
            ft = t - 50.05
            draw_cam_and_focus(base, "02_encryption_note.png", end_cam,
                               (598.0, 468.0, 1098.0, 592.0), "服务端看不到明文", "拿到的只有密文与必要元数据",
                               ft, label_pos=(1110, 722), darken=0.56, label_w=400, tag=False)
    return base


def scene_encrypt(t):
    return render_phased([(45.0, phase_f1_a), (47.0, phase_f1_b)], t, blend=0.26)


# ---------- Feature 2: 跨端同步 53.0–62.8
def device_laptop(base, rect, title, sub):
    x0, y0, x1, y1 = rect
    glass(base, rect, radius=24, fill=(16, 27, 46, 228), border=(255, 255, 255, 36), shadow=True, shadow_alpha=90, glow_color=(255, 130, 55, 60), glow_alpha=0.6, glow_blur=26, glow_grow=3)
    d = ImageDraw.Draw(base, "RGBA")
    cx = (x0 + x1) / 2
    # laptop glyph
    d.rounded_rectangle((cx - 84, y0 + 48, cx + 84, y0 + 150), radius=12, outline=(255, 190, 140, 240), width=5)
    d.rounded_rectangle((cx - 66, y0 + 66, cx + 66, y0 + 132), radius=6, fill=(255, 138, 61, 34))
    d.rounded_rectangle((cx - 112, y0 + 168, cx + 112, y0 + 182), radius=8, fill=(255, 138, 61, 110))
    d.text((cx, y0 + 212), title, font=F(34, "bold"), fill=INK, anchor="ma")
    d.text((cx, y0 + 258), sub, font=F(22, "regular"), fill=MUTED, anchor="ma")


def device_phone(base, rect, title, sub):
    x0, y0, x1, y1 = rect
    glass(base, rect, radius=24, fill=(16, 27, 46, 228), border=(255, 255, 255, 36), shadow=True, shadow_alpha=90, glow_color=(255, 130, 55, 60), glow_alpha=0.6, glow_blur=26, glow_grow=3)
    d = ImageDraw.Draw(base, "RGBA")
    cx = (x0 + x1) / 2
    d.rounded_rectangle((cx - 54, y0 + 34, cx + 54, y0 + 176), radius=18, outline=(255, 190, 140, 240), width=5)
    d.rounded_rectangle((cx - 38, y0 + 56, cx + 38, y0 + 152), radius=8, fill=(255, 138, 61, 34))
    d.line((cx - 12, y0 + 42, cx + 12, y0 + 42), fill=(255, 190, 140, 200), width=4)
    d.ellipse((cx - 6, y0 + 162, cx + 6, y0 + 174), outline=(255, 190, 140, 200), width=2)
    d.text((cx, y0 + 208), title, font=F(34, "bold"), fill=INK, anchor="ma")
    d.text((cx, y0 + 254), sub, font=F(22, "regular"), fill=MUTED, anchor="ma")


def phase_f2_a(t):
    base = BG.copy()
    lt = t - 53.3
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 118, 160, "核心功能 02  /  SYNC")
    draw_title(d, 118, 200, "多端同步", size=74, weight="black")
    d.text((120, 300), "电脑、手机增量同步；离线先写本地库，联网自动补传。", font=F(29, "regular"), fill=(213, 222, 237, 255), anchor="la")
    # three columns
    laptop = (120, 430, 500, 760)
    phone = (1420, 430, 1800, 760)
    server = (770, 404, 1150, 756)
    device_laptop(base, laptop, "电脑 · 桌面端", "本地加密库")
    device_phone(base, phone, "手机 · Android", "本地加密库")
    glass(base, server, radius=26, fill=(18, 30, 50, 235), border=(255, 138, 61, 130), shadow=True, shadow_alpha=95,
          glow_color=(255, 130, 55, 85), glow_alpha=0.65, glow_blur=28, glow_grow=4)
    d = ImageDraw.Draw(base, "RGBA")
    sx = (server[0] + server[2]) / 2
    # server glyph: three stacked bars + lock
    for i in range(3):
        yy = server[1] + 58 + i * 44
        d.rounded_rectangle((sx - 98, yy, sx + 98, yy + 30), radius=9, fill=(255, 138, 61, 28 + i * 8), outline=(255, 160, 95, 150), width=2)
        d.ellipse((sx - 82, yy + 10, sx - 72, yy + 20), fill=ORANGE_P)
    d.text((sx, server[1] + 210), "服务端", font=F(36, "bold"), fill=INK, anchor="ma")
    d.text((sx, server[1] + 258), "只存密文", font=F(24, "medium"), fill=ORANGE_P, anchor="ma")
    d.text((sx, server[1] + 296), "增量拉取  ·  SSE + 60s 兜底轮询", font=F(19, "regular"), fill=MUTED, anchor="ma")
    # paths with animated packets
    p_l = ((500, 560), (620, 560), (770, 560))
    p_r = ((1420, 560), (1300, 560), (1150, 560))
    draw_dashed_bezier(base, p_l[0], p_l[1], p_l[2], upto=1.0, alpha=0.85, width=3, dash=12, gap=10, arrow=False)
    draw_dashed_bezier(base, p_r[0], p_r[1], p_r[2], upto=1.0, alpha=0.85, width=3, dash=12, gap=10, arrow=False)
    # reverse lines (server -> client) slightly above
    draw_dashed_bezier(base, (770, 520), (640, 500), (500, 520), upto=1.0, alpha=0.5, width=2, dash=8, gap=12, arrow=True, color=(150, 190, 255, 255))
    draw_dashed_bezier(base, (1150, 520), (1280, 500), (1420, 520), upto=1.0, alpha=0.5, width=2, dash=8, gap=12, arrow=True, color=(150, 190, 255, 255))
    d = ImageDraw.Draw(base, "RGBA")
    for k in range(4):
        u = (lt * 0.42 + k * 0.25) % 1.0
        # left -> server
        px = lerp(500, 770, u); py = 560
        a = math.sin(math.pi * u)
        glow_circle(base, (px, py), 8, color=(255, 140, 65, 180), blur=8, alpha=a)
        d.ellipse((px - 6, py - 6, px + 6, py + 6), fill=(255, 205, 150, int(245 * a)))
        # right -> server
        px2 = lerp(1420, 1150, u); py2 = 560
        d.ellipse((px2 - 6, py2 - 6, px2 + 6, py2 + 6), fill=(255, 205, 150, int(245 * a)))
        # server -> clients (blue packets, phase shifted)
        u2 = (u + 0.5) % 1.0
        px3 = lerp(770, 500, u2); py3 = 520
        a2 = math.sin(math.pi * u2)
        d.ellipse((px3 - 5, py3 - 5, px3 + 5, py3 + 5), fill=(150, 200, 255, int(235 * a2)))
        px4 = lerp(1150, 1420, u2)
        d.ellipse((px4 - 5, py4 - 5 if False else py3 - 5, px4 + 5, py3 + 5), fill=(150, 200, 255, int(235 * a2)))
    # labels
    pill(base, 635, 470, "增量同步", F(22, "bold"), anchor="c", fill=(12, 20, 35, 220), border=(255, 138, 61, 120), fg=ORANGE_P)
    # bottom chips
    pill(base, 960, 806, "离线优先  ·  联网自动补传  ·  冲突保留副本", F(25, "bold"), anchor="c",
         fill=(12, 20, 35, 220), border=(255, 255, 255, 40), fg=(232, 238, 247, 255), pad_x=26, pad_y=12)
    return base


def phase_f2_b(t):
    base = BG.copy()
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 110, 176, "核心功能 02  /  同步")
    draw_title(d, 110, 218, "离线也能写", size=74, weight="black")
    check_row(d, 110, 350, "SSE 实时推送", sub="断线时 60 秒兜底轮询补齐")
    check_row(d, 110, 448, "先写本地加密库", sub="没网也能照常记录")
    check_row(d, 110, 546, "联网自动补传", sub="增量拉取，不重复搬运")
    glass(base, (110, 690, 650, 808), radius=18, fill=(14, 23, 39, 210), border=(255, 255, 255, 28), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.text((136, 712), "同步状态", font=F(21, "bold"), fill=ORANGE_P, anchor="la")
    d.text((136, 750), "离线编辑 → 本地加密 → 联网补传", font=F(26, "bold"), fill=(233, 240, 250, 255), anchor="la")
    cam = (1005.0, 300.0, 1.36)
    draw_browser(base, "03_sync_note.png", cam, glow=True)
    ft = t - 57.3
    if ft > 0:
        # highlight paragraph "同步策略" body
        draw_cam_and_focus(base, "03_sync_note.png", cam, (598.0, 190.0, 1300.0, 400.0),
                           "增量同步", "SSE 实时推送 + 60 秒兜底轮询",
                           ft, label_pos=(1030, 580), darken=0.54, label_w=420, tag=False)
    return base


def phase_f2_c(t):
    base = BG.copy()
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 110, 176, "核心功能 02  /  冲突处理")
    draw_title(d, 110, 218, "冲突不丢数据", size=68, weight="black")
    d.text((112, 322), "两边同时改了同一条，不覆盖。", font=F(29, "regular"), fill=(213, 222, 237, 255), anchor="la")
    d.text((112, 366), "自动留一份冲突副本，打开对比再采纳。", font=F(29, "regular"), fill=(213, 222, 237, 255), anchor="la")
    # mini conflict cards
    lt = t - 59.5
    a1 = smooth(clamp(lt / 0.35))
    a2 = smooth(clamp((lt - 0.2) / 0.35))
    glass(base, (118, 458, 520, 572), radius=18, fill=(18, 30, 50, 226), border=(255, 255, 255, 35), shadow=True, shadow_alpha=70)
    glass(base, (176, 528, 578, 642), radius=18, fill=(22, 32, 50, 232), border=(255, 160, 95, 140), shadow=True, shadow_alpha=80)
    d = ImageDraw.Draw(base, "RGBA")
    d.rounded_rectangle((140, 478, 168, 506), radius=8, fill=(95, 177, 255, 50), outline=(95, 177, 255, 200), width=2)
    d.text((180, 476), "设备 A 的修改", font=F(26, "bold"), fill=INK, anchor="la")
    d.text((142, 518), "「先合并发布清单」", font=F(20, "regular"), fill=MUTED, anchor="la")
    d.rounded_rectangle((198, 548, 226, 576), radius=8, fill=(255, 138, 61, 50), outline=(255, 160, 95, 220), width=2)
    d.text((238, 546), "设备 B 的修改", font=F(26, "bold"), fill=INK, anchor="la")
    d.text((200, 588), "「先补 Android 版本号」", font=F(20, "regular"), fill=MUTED, anchor="la")
    # arrow down to conflict copy pill
    pointer_arrow(d, 350, 654, 350, 686, color=ORANGE_L, width=4, head=12, alpha=220)
    pill(base, 350, 696, "冲突副本 · 左右对比 · 再采纳", F(22, "bold"), anchor="c",
         fill=(255, 138, 61, 30), border=(255, 150, 85, 170), fg=ORANGE_P, pad_x=18, pad_y=10)
    cam = (1010.0, 408.0, 1.46)
    draw_browser(base, "03_sync_note.png", cam, glow=True)
    ft = t - 60.25
    if ft > 0:
        draw_cam_and_focus(base, "03_sync_note.png", cam, (598.0, 358.0, 1138.0, 482.0),
                           "冲突不丢数据", "不覆盖，保留冲突副本",
                           ft, label_pos=(1060, 602), darken=0.54, label_w=400, tag=False)
    return base


def scene_sync(t):
    return render_phased([(53.3, phase_f2_a), (56.6, phase_f2_b), (59.5, phase_f2_c)], t, blend=0.24)


# ---------- Feature 3: 到点提醒 / 我的待办 62.8–70.0
def phase_f3_a(t):
    base = BG.copy()
    lt = t - 62.8
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 110, 172, "核心功能 03  /  到期提醒")
    draw_title(d, 110, 214, "待办聚在一处", size=74, weight="black")
    d.text((112, 320), "各组织的待办自动汇总，", font=F(30, "regular"), fill=(213, 222, 237, 255), anchor="la")
    d.text((112, 366), "按状态分组，打开就知道先做什么。", font=F(30, "regular"), fill=(213, 222, 237, 255), anchor="la")
    # stat tiles 3 in a row (fits left panel 110..700)
    tiles = [("已逾期", "1", "先处理", RED, (255, 107, 94, 30)),
             ("以后", "1", "排期", ORANGE_L, (255, 138, 61, 30)),
             ("无日期", "1", "找时间", (170, 188, 218, 255), (255, 255, 255, 16))]
    tw = 178
    for i, (lab, num, sub, col, bg) in enumerate(tiles):
        x = 110 + i * (tw + 16)
        a = ease_out(clamp((lt - 0.15 - i * 0.1) / 0.35))
        if a <= 0:
            continue
        y = 478 + (1 - a) * 18
        glass(base, (x, y, x + tw, y + 200), radius=20, fill=(14, 23, 39, 222), border=(255, 255, 255, 30), shadow=True, shadow_alpha=70)
        dd = ImageDraw.Draw(base, "RGBA")
        dd.rounded_rectangle((x + 16, y + 18, x + 16 + 54, y + 24), radius=3, fill=col)
        dd.text((x + 18, y + 34), lab, font=F(25, "bold"), fill=col, anchor="la")
        dd.text((x + 18, y + 70), num, font=F(64, "black"), fill=(255, 246, 236, 255), anchor="la")
        dd.text((x + 18, y + 160), sub, font=F(20, "regular"), fill=MUTED, anchor="la")
    pill(base, 110, 706, "系统通知 + 提醒中心（稍后 10 分钟 / 1 小时）", F(22, "medium"),
         fill=(12, 20, 35, 218), border=(255, 255, 255, 36), fg=(220, 230, 244, 255), pad_x=18, pad_y=10)
    cam = cam_mix(BASE_CAM, (750.0, 475.0, 1.05), ease_in_out(clamp(lt / 3.0)))
    draw_browser(base, "07_my_todos.png", cam, glow=True)
    # subtle pointer from stat tiles to the actual groups
    a = smooth(clamp((lt - 1.0) / 0.45))
    if a > 0:
        r = cam_rect(cam, (240.0, 60.0, 565.0, 354.0))
        dd = ImageDraw.Draw(base, "RGBA")
        glow_ring(base, r, radius=16, color=(255, 138, 61, 160), blur=14, grow=3, width=8, alpha=a)
        dd.rounded_rectangle(r, radius=16, outline=(255, 156, 86, int(205 * a)), width=3)
    return base


def phase_f3_b(t):
    base = BG.copy()
    lt = t - 66.4
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 110, 172, "核心功能 03  /  我的待办")
    draw_title(d, 110, 214, "分得清清楚楚", size=68, weight="black")
    d.text((112, 318), "三组状态，三种处理节奏。", font=F(30, "regular"), fill=(213, 222, 237, 255), anchor="la")
    # legend / active rows in left panel
    rows = [("已逾期", "先处理，别让事情堆着", RED, "已逾期"),
            ("以后", "排进日程，按计划推进", ORANGE_L, "以后"),
            ("无日期", "找个时间，定下来", (170, 188, 218, 255), "无日期")]
    tt = t - 66.75
    active = 0 if tt < 0.9 else 1 if tt < 1.8 else 2 if tt < 2.75 else -1
    if tt < 0:
        active = -1
    for i, (lab, desc, col, _) in enumerate(rows):
        y = 400 + i * 112
        if i == active:
            glass(base, (110, y - 12, 650, y + 88), radius=18, fill=(255, 138, 61, 26), border=(255, 156, 86, 190), shadow=False)
        d = ImageDraw.Draw(base, "RGBA")
        d.ellipse((132, y + 20, 152, y + 40), fill=col)
        d.text((172, y + 6), lab, font=F(38, "bold"), fill=INK if i == active else (220, 229, 242, 255), anchor="la")
        d.text((172, y + 54), desc, font=F(22, "regular"), fill=MUTED, anchor="la")
        if i == active:
            pill(base, 632, y + 10, "当前焦点", F(18, "bold"), anchor="r", fill=(255, 138, 61, 46),
                 border=(255, 138, 61, 170), fg=ORANGE_P, pad_x=12, pad_y=5)
    cam = cam_mix(BASE_CAM, (430.0, 310.0, 1.48), ease_in_out(clamp(lt / 0.55)))
    draw_browser(base, "07_my_todos.png", cam, glow=True)
    end_cam = (430.0, 310.0, 1.48)
    groups = [(238.0, 62.0, 566.0, 150.0), (238.0, 158.0, 566.0, 258.0), (238.0, 266.0, 566.0, 354.0)]
    # darken outside the list and outline active group
    ft = t - 66.95
    if ft > 0:
        e = smooth(clamp(ft / 0.26))
        hole_src = (236.0, 58.0, 568.0, 356.0)
        rect = cam_rect(end_cam, hole_src)
        mask = Image.new("L", (W, H), 0)
        dm = ImageDraw.Draw(mask)
        dm.rectangle((0, 86, W, 922), fill=int(255 * 0.55 * e))
        dm.rounded_rectangle((rect[0] - 8, rect[1] - 8, rect[2] + 8, rect[3] + 8), radius=16, fill=0)
        base.paste((4, 8, 16), (0, 0), mask)
        glow_ring(base, (rect[0] - 8, rect[1] - 8, rect[2] + 8, rect[3] + 8), radius=16, color=(255, 138, 61, 180), blur=13, grow=3, width=8, alpha=e)
        d = ImageDraw.Draw(base, "RGBA")
        d.rounded_rectangle((rect[0] - 8, rect[1] - 8, rect[2] + 8, rect[3] + 8), radius=16, outline=(255, 156, 86, int(235 * e)), width=3)
        if active >= 0:
            gr = cam_rect(end_cam, groups[active])
            # pop the active group slightly with outline + translucent fill
            d.rounded_rectangle(gr, radius=12, fill=(255, 138, 61, 28), outline=(255, 166, 96, 245), width=3)
        # label card at right
        lx, ly = 1396, 286
        glass(base, (lx, ly, lx + 330, ly + 236), radius=18, fill=(12, 20, 35, 244), border=(255, 138, 61, 140),
              shadow=True, border_w=2, glow_color=(255, 120, 45, 40), glow_blur=18, glow_grow=2)
        dd = ImageDraw.Draw(base, "RGBA")
        dd.line((lx - 2, ly + 118, rect[2] + 14, ly + 118), fill=(255, 150, 80, int(180 * e)), width=3)
        dd.text((lx + 24, ly + 22), "三组状态", font=F(28, "bold"), fill=INK, anchor="la")
        dd.text((lx + 24, ly + 66), "待办不再散落各处", font=F(21, "regular"), fill=MUTED, anchor="la")
        dd.rounded_rectangle((lx + 24, ly + 112, lx + 306, ly + 118), radius=3, fill=(255, 255, 255, 26))
        dd.text((lx + 24, ly + 136), "逾期  →  以后  →  无日期", font=F(24, "bold"), fill=ORANGE_P, anchor="la")
        dd.text((lx + 24, ly + 180), "自动汇总，不遗漏", font=F(21, "regular"), fill=MUTED, anchor="la")
    return base


def scene_todos(t):
    return render_phased([(62.8, phase_f3_a), (66.4, phase_f3_b)], t, blend=0.24)


def scene_feature(t):
    if t < 53.0:
        return scene_encrypt(t)
    if t < 62.8:
        return scene_sync(t)
    return scene_todos(t)


# ---------- Self-developed + highlights: 70.0–85.0
def phase_g_a(t):
    base = BG.copy()
    lt = t - 70.25
    glow_circle(base, (1420, 500), 330, color=(255, 108, 42, 110), blur=120, alpha=0.9)
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 120, 208, "SELF-DEVELOPED  /  自研说明")
    draw_title(d, 120, 252, "从界面到服务端", size=92, weight="black")
    draw_rich(d, 112, 372, [("都是我们", INK), ("自己写的", ORANGE_L)], F(108, "black"), INK, anchor="la")
    # underline sweep
    uw = 640 * ease_out(clamp(lt / 0.5))
    d.rounded_rectangle((120, 520, 120 + uw, 526), radius=3, fill=(255, 138, 61, 230))
    d.text((122, 558), "不是套壳，也不是拼装：客户端、加密、同步、服务端都在同一个仓库里。", font=F(29, "regular"), fill=(211, 222, 238, 255), anchor="la")
    # self-dev badge strip
    pill(base, 120, 646, "本项目为团队自研", F(34, "bold"), fill=(255, 138, 61, 34), border=(255, 150, 85, 210),
         fg=(255, 226, 204, 255), pad_x=30, pad_y=15, icon_dot=True)
    pill(base, 478, 654, "团队第一人称 · 真实仓库 · 可复现构建", F(22, "medium"), fill=(12, 20, 35, 220),
         border=(255, 255, 255, 36), fg=(190, 204, 224, 255), pad_x=18, pad_y=10)
    # right giant logo with rotating orbit
    lx, ly = 1430, 492
    orbit = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    do = ImageDraw.Draw(orbit)
    for k, (rr, col, wdt) in enumerate(((250, (255, 138, 61, 90), 3), (310, (255, 255, 255, 28), 2), (370, (255, 138, 61, 45), 2))):
        a0 = (lt * 32 + k * 55) % 360
        do.arc((lx - rr, ly - rr, lx + rr, ly + rr), a0, a0 + 130, fill=col, width=wdt)
        do.arc((lx - rr, ly - rr, lx + rr, ly + rr), a0 + 180, a0 + 250, fill=col[:3] + (col[3] // 2,), width=wdt)
    _clip_paste(base, orbit, 0, 0)
    draw_logo(base, lx, ly, 214, glow=0.65, glow_color=(255, 120, 50, 160))
    d = ImageDraw.Draw(base, "RGBA")
    d.text((lx, ly + 152), "Knot 结记", font=F(36, "black"), fill=(255, 245, 236, 255), anchor="ma")
    # explosion 3 at 70.50 behind logo
    draw_burst(base, t, 70.50, (lx, ly), seed=303, n=92, rmax=380, life=0.64, glow_size=200, glow_alpha=120)
    return base


def arch_card(base, rect, kicker, title, lines, accent, a, glyph):
    if a <= 0:
        return
    x0, y0, x1, y1 = rect
    y0 += (1 - a) * 24
    y1 += (1 - a) * 24
    glass(base, (x0, y0, x1, y1), radius=24, fill=(15, 25, 43, 232), border=(255, 255, 255, 36), shadow=True,
          shadow_alpha=100, glow_color=accent + (90,), glow_alpha=0.55 * a, glow_blur=26, glow_grow=3)
    d = ImageDraw.Draw(base, "RGBA")
    # glyph circle
    d.rounded_rectangle((x0 + 26, y0 + 26, x0 + 82, y0 + 82), radius=16, fill=accent + (36,), outline=accent + (180,), width=2)
    cx, cy = x0 + 54, y0 + 54
    if glyph == "ui":
        d.rounded_rectangle((cx - 15, cy - 12, cx + 15, cy + 10), radius=4, outline=accent + (245,), width=3)
        d.line((cx - 15, cy - 3, cx + 15, cy - 3), fill=accent + (230,), width=2)
        d.line((cx - 5, cy + 16, cx + 5, cy + 16), fill=accent + (230,), width=3)
    elif glyph == "core":
        for i in range(3):
            yy = cy - 12 + i * 11
            d.rounded_rectangle((cx - 16 + i * 3, yy, cx + 16 - i * 3, yy + 5), radius=2, fill=accent + (235,))
    else:
        d.rounded_rectangle((cx - 15, cy - 14, cx + 15, cy - 2), radius=4, outline=accent + (245,), width=3)
        d.rounded_rectangle((cx - 15, cy + 4, cx + 15, cy + 16), radius=4, outline=accent + (245,), width=3)
        d.ellipse((cx - 9, cy - 10, cx - 5, cy - 6), fill=accent + (240,))
        d.ellipse((cx - 9, cy + 8, cx - 5, cy + 12), fill=accent + (240,))
    d.text((x0 + 100, y0 + 30), kicker, font=F(23, "bold"), fill=accent + (255,), anchor="la")
    d.text((x0 + 100, y0 + 62), title, font=F(38, "black"), fill=INK, anchor="la")
    yy = y0 + 128
    for ln in lines:
        d.ellipse((x0 + 30, yy + 12, x0 + 38, yy + 20), fill=accent + (220,))
        d.text((x0 + 52, yy), ln, font=F(25, "regular"), fill=(208, 220, 237, 255), anchor="la")
        yy += 46
    # subtle bottom accent line
    d.rounded_rectangle((x0 + 28, y1 - 30, x0 + 110, y1 - 26), radius=2, fill=accent + (180,))


def phase_g_b(t):
    base = BG.copy()
    lt = t - 73.5
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 110, 150, "技术栈  /  ARCHITECTURE")
    draw_title(d, 110, 190, "三层架构，都是自己写", size=64, weight="black")
    d.text((112, 278), "同一套代码，从界面管到服务端。", font=F(29, "regular"), fill=(211, 222, 238, 255), anchor="la")
    cards = [
        ((106, 372, 606, 742), "界面层", "Vue 3 + TypeScript", ["桌面端与 Android 共用界面", "Pinia 状态 · Markdown 编辑", "标签、搜索、提醒中心"], ORANGE_L, "ui", 0.0),
        ((710, 372, 1210, 742), "客户端核心", "Tauri 2 + Rust", ["端到端加密 · 本地 SQLite", "Ed25519 / X25519 / AES-GCM", "同步引擎 · 冲突副本"], (255, 176, 104), "core", 0.16),
        ((1314, 372, 1814, 742), "服务端", ".NET 10", ["Minimal API · JWT · SSE", "组织 / 邀请 / 密文条目", "PostgreSQL 或 SQLite 单机档"], (120, 190, 255), "server", 0.32),
    ]
    for rect, kicker, title, lines, accent, glyph, delay in cards:
        a = ease_out(clamp((lt - delay) / 0.5))
        arch_card(base, rect, kicker, title, lines, accent[:3], a, glyph)
    # arrows + packets between cards
    d = ImageDraw.Draw(base, "RGBA")
    for i, (x0, x1) in enumerate(((606, 710), (1210, 1314))):
        ay = 552
        pointer_arrow(d, x0 + 10, ay, x1 - 12, ay, color=ORANGE_L, width=4, head=14, alpha=220)
        pointer_arrow(d, x1 - 10, ay + 54, x0 + 12, ay + 54, color=(150, 190, 255, 255), width=3, head=12, alpha=150)
        for k in range(2):
            u = (lt * 0.7 + k * 0.5 + i * 0.2) % 1.0
            px = lerp(x0 + 14, x1 - 16, u)
            d.ellipse((px - 5, ay - 5, px + 5, ay + 5), fill=(255, 202, 148, int(240 * math.sin(math.pi * u))))
    # bottom strip
    glass(base, (106, 786, 1814, 866), radius=20, fill=(12, 20, 35, 224), border=(255, 255, 255, 34), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.text((134, 812), "加密原语", font=F(22, "bold"), fill=ORANGE_P, anchor="la")
    x = 264
    for chip in ["Ed25519", "X25519", "HKDF", "AES-256-GCM", "Argon2id"]:
        x0, y0, x1, y1 = pill(base, x, 806, chip, F(21, "bold", mono=True), fill=(255, 138, 61, 24),
                              border=(255, 138, 61, 110), fg=(255, 200, 154, 255), pad_x=15, pad_y=8)
        x = x1 + 12
    d = ImageDraw.Draw(base, "RGBA")
    d.text((1790, 812), "客户端加密后，服务端只存密文", font=F(22, "medium"), fill=(205, 218, 236, 255), anchor="ra")
    return base


def platform_card(base, rect, name, filetype, lines, glyph, accent, a, active_glow=0.0):
    if a <= 0:
        return
    x0, y0, x1, y1 = rect
    y0 += (1 - a) * 26
    y1 += (1 - a) * 26
    glass(base, (x0, y0, x1, y1), radius=24, fill=(15, 25, 43, 232), border=(255, 255, 255, 36), shadow=True,
          shadow_alpha=100, glow_color=accent + (100,), glow_alpha=0.38 * a + 0.35 * active_glow, glow_blur=26, glow_grow=3)
    d = ImageDraw.Draw(base, "RGBA")
    cx = (x0 + x1) / 2
    # platform glyph inside rounded square
    gy = y0 + 48
    d.rounded_rectangle((cx - 42, gy, cx + 42, gy + 84), radius=20, fill=accent + (28,), outline=accent + (150,), width=2)
    gx, gyy = cx, gy + 42
    if glyph == "mac":
        # apple-ish abstract: circle + leaf
        d.ellipse((gx - 20, gyy - 16, gx + 18, gyy + 22), fill=accent + (235,))
        d.ellipse((gx + 5, gyy - 22, gx + 17, gyy - 8), fill=accent + (235,))
        d.polygon([(gx + 14, gyy + 16), (gx + 26, gyy + 30), (gx + 4, gyy + 30)], fill=accent + (200,))
    elif glyph == "win":
        for ix in range(2):
            for iy in range(2):
                d.rectangle((gx - 22 + ix * 24, gyy - 22 + iy * 24, gx - 2 + ix * 24, gyy - 2 + iy * 24), fill=accent + (235,))
    elif glyph == "linux":
        # penguin-ish minimal: body
        d.ellipse((gx - 16, gyy - 24, gx + 16, gyy + 18), fill=accent + (235,))
        d.ellipse((gx - 8, gyy - 8, gx + 8, gyy + 22), fill=(15, 25, 43, 255))
        d.rectangle((gx - 14, gyy + 18, gx + 14, gyy + 25), fill=accent + (235,))
        d.ellipse((gx - 10, gyy + 11, gx - 2, gyy + 19), fill=accent + (235,))
        d.ellipse((gx + 2, gyy + 11, gx + 10, gyy + 19), fill=accent + (235,))
        d.polygon([(gx - 4, gyy - 2), (gx + 4, gyy - 2), (gx, gyy + 5)], fill=accent + (255,))
    else:  # android robot
        d.arc((gx - 22, gyy - 18, gx + 22, gyy + 26), 180, 360, fill=accent + (240,), width=6)
        d.rectangle((gx - 22, gyy + 4, gx + 22, gyy + 22), fill=accent + (235,))
        d.ellipse((gx - 13, gyy - 7, gx - 7, gyy - 1), fill=(15, 25, 43, 255))
        d.ellipse((gx + 7, gyy - 7, gx + 13, gyy - 1), fill=(15, 25, 43, 255))
        d.line((gx - 19, gyy - 25, gx - 14, gyy - 14), fill=accent + (235,), width=3)
        d.line((gx + 19, gyy - 25, gx + 14, gyy - 14), fill=accent + (235,), width=3)
    d.text((cx, gy + 108), name, font=F(42, "black"), fill=INK, anchor="ma")
    d.text((cx, gy + 168), filetype, font=F(23, "bold", mono=True), fill=accent + (255,), anchor="ma")
    yy = gy + 216
    for ln in lines:
        d.text((cx, yy), ln, font=F(21, "regular"), fill=MUTED, anchor="ma")
        yy += 32
    # check badge
    d.ellipse((x1 - 58, y0 + 24, x1 - 24, y0 + 58), fill=(88, 206, 150, 36), outline=(88, 206, 150, 210), width=2)
    d.line((x1 - 50, y0 + 41, x1 - 44, y0 + 47, x1 - 32, y0 + 34), fill=(130, 232, 182, 255), width=3, joint="curve")


def phase_g_c(t):
    base = BG.copy()
    lt = t - 77.0
    d = ImageDraw.Draw(base, "RGBA")
    draw_eyebrow(d, 106, 148, "已产出安装包  /  v0.2.5")
    draw_title(d, 106, 188, "四个平台，都已出包", size=64, weight="black")
    d.text((110, 274), "不是只跑在开发机上的 Demo：仓库里已有可安装的构建产物。", font=F(28, "regular"), fill=(211, 222, 238, 255), anchor="la")
    plats = [
        ("macOS", ".dmg · universal", ["arm64 + x86_64 通用包", "ad-hoc 签名"], "mac", ORANGE_L, 0.0),
        ("Windows", "x64 setup.exe", ["NSIS 安装包", "含 WebView2 引导"], "win", (110, 184, 255), 0.12),
        ("Linux", ".deb · amd64", ["Debian / Ubuntu", "22.04 环境构建"], "linux", (255, 200, 120), 0.24),
        ("Android", ".apk · arm64", ["已签名 release 包", "约 26 MB"], "android", (124, 222, 166), 0.36),
    ]
    cw, gap = 406, 28
    x = 106
    active = int(clamp((lt - 0.9) / 0.85, 0, 3.99)) if lt > 0.9 and lt < 4.2 else -1
    for i, (name, ft, lines, glyph, accent, delay) in enumerate(plats):
        a = ease_out(clamp((lt - delay) / 0.5))
        rect = (x, 358, x + cw, 720)
        platform_card(base, rect, name, ft, lines, glyph, accent[:3], a, active_glow=1.0 if i == active else 0.0)
        x += cw + gap
    # honest footnote + self-dev ribbon
    d = ImageDraw.Draw(base, "RGBA")
    d.text((110, 752), "iOS 客户端待完善  ·  产物以仓库实际文件为准", font=F(22, "regular"), fill=(142, 158, 183, 255), anchor="la")
    # self-dev ribbon
    glass(base, (110, 802, 1810, 864), radius=18, fill=(255, 138, 61, 24), border=(255, 138, 61, 110), shadow=False)
    d = ImageDraw.Draw(base, "RGBA")
    d.ellipse((136, 824, 154, 842), fill=ORANGE_L)
    d.text((170, 832), "本项目为团队自研", font=F(27, "bold"), fill=(255, 232, 214, 255), anchor="lm")
    d.text((1790, 832), "Knot 结记  ·  v0.2.5", font=F(23, "medium"), fill=(255, 200, 154, 255), anchor="rm")
    return base


def scene_selfdev(t):
    return render_phased([(70.25, phase_g_a), (73.5, phase_g_b), (77.0, phase_g_c)], t, blend=0.26)


# ---------- CTA 85.0–90.0
def scene_cta(t):
    base = BG.copy()
    lt = t - 85.0
    glow_circle(base, (960, 500), 420, color=(255, 108, 42, 90), blur=140, alpha=0.85)
    # main glass panel
    glass(base, (330, 150, 1590, 896), radius=34, fill=(12, 20, 35, 224), border=(255, 255, 255, 38), shadow=True,
          shadow_alpha=140, glow_color=(255, 120, 48, 80), glow_alpha=0.6, glow_blur=40, glow_grow=6)
    d = ImageDraw.Draw(base, "RGBA")
    a = ease_out(clamp(lt / 0.5))
    # logo
    draw_logo(base, 960, 296, 128, glow=0.55, glow_color=(255, 120, 50, 160))
    draw_rich(d, 960, 388, [("Knot ", INK), ("结记", ORANGE_P)], F(82, "black"), INK, anchor="ma")
    d.text((960, 496), "把想法记下来，只属于你们。", font=F(38, "medium"), fill=(234, 240, 250, 255), anchor="ma")
    d.rounded_rectangle((760, 566, 1160, 570), radius=2, fill=(255, 255, 255, 36))
    # info flow: 安装包 / 文档 / 源码 -> 项目仓库
    x = 520
    for i, chip in enumerate(["安装包", "文档", "源码"]):
        tw = int(F(28, "bold").getlength(chip) + 52)
        pill(base, x, 610, chip, F(28, "bold"), fill=(255, 138, 61, 26), border=(255, 138, 61, 130), fg=ORANGE_P, pad_x=26, pad_y=12)
        x += tw + 18
        if i < 2:
            d = ImageDraw.Draw(base, "RGBA")
            d.text((x - 10, 638), "+", font=F(24, "bold"), fill=MUTED, anchor="mm")
            x += 16
    d = ImageDraw.Draw(base, "RGBA")
    pointer_arrow(d, x + 16, 642, x + 62, 642, color=ORANGE_L, width=4, head=12)
    pill(base, x + 78, 606, "都在项目仓库", F(30, "bold"), fill=(12, 22, 37, 240), border=(255, 160, 95, 200),
         fg=(255, 236, 220, 255), pad_x=28, pad_y=14)
    # contact placeholder + self-dev
    pill(base, 960, 704, "联系团队：待补充", F(25, "medium"), anchor="c", fill=(255, 255, 255, 12),
         border=(255, 255, 255, 40), fg=(188, 202, 222, 255), pad_x=24, pad_y=10)
    pill(base, 960, 782, "本项目为团队自研", F(34, "black"), anchor="c", fill=(255, 138, 61, 34),
         border=(255, 150, 85, 220), fg=(255, 230, 210, 255), pad_x=36, pad_y=16, icon_dot=True)
    # decorative corner dots
    for (dx, dy) in ((372, 192), (1548, 192), (372, 854), (1548, 854)):
        d.ellipse((dx - 5, dy - 5, dx + 5, dy + 5), fill=(255, 138, 61, 170))
    return base


# ================================================================ transitions & global overlay
TRANSITIONS = [
    (4.82, 5.16, "hook", "position"),
    (14.82, 15.16, "position", "s1"),
    (24.82, 25.16, "s1", "s2"),
    (34.82, 35.16, "s2", "s3"),
    (44.82, 45.16, "s3", "feature"),
    (53.02, 53.30, "encrypt", "sync"),
    (62.62, 62.86, "sync", "todos"),
    (69.92, 70.26, "feature", "selfdev"),
    (84.70, 85.04, "selfdev", "cta"),
]
SCENE_KEYS = ["hook", "position", "s1", "s2", "s3", "feature", "selfdev", "cta"]


def render_scene(name: str, t: float) -> Image.Image:
    if name == "hook":
        return scene_hook(t)
    if name == "position":
        return scene_position(t)
    if name == "s1":
        return scene_s1(t)
    if name == "s2":
        return scene_s2(t)
    if name == "s3":
        return scene_s3(t)
    if name == "feature":
        return scene_feature(t)
    if name == "encrypt":
        return scene_encrypt(t)
    if name == "sync":
        return scene_sync(t)
    if name == "todos":
        return scene_todos(t)
    if name == "selfdev":
        return scene_selfdev(t)
    if name == "cta":
        return scene_cta(t)
    raise ValueError(name)


def render_phased(phases, t, blend=0.25):
    idx = 0
    for i, (st, fn) in enumerate(phases):
        if t >= st:
            idx = i
    st, fn = phases[idx]
    if idx > 0 and t < st + blend:
        p = smooth((t - st) / blend)
        prev = phases[idx - 1][1](st - 0.001)
        cur = fn(t)
        return Image.blend(prev, cur, p)
    return fn(t)


@lru_cache(maxsize=4)
def light_band(w=420, h=H) -> Image.Image:
    """Vertical warm light band used in transitions."""
    img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    px = img.load()
    for x in range(w):
        u = x / (w - 1)
        prof = math.exp(-((u - 0.5) / 0.17) ** 2)
        edge = math.sin(math.pi * u) ** 0.6
        a = int(155 * prof * edge)
        core = int(110 * math.exp(-((u - 0.5) / 0.055) ** 2) * edge)
        px[x, 0] = (255, 150, 86, a)
        # vertical gradient: dim toward top/bottom slightly
        col = (255, 238, 220, min(255, a + core))
        for y in range(h):
            vy = 0.72 + 0.28 * math.sin(math.pi * y / (h - 1))
            px[x, y] = (col[0], col[1], col[2], int(col[3] * vy))
    return img


def push_zoom(img: Image.Image, scale: float) -> Image.Image:
    if abs(scale - 1.0) < 1e-4:
        return img
    w, h = img.size
    nw, nh = int(w * scale), int(h * scale)
    out = img.resize((nw, nh), Image.Resampling.BILINEAR)
    ox = (nw - w) // 2
    oy = (nh - h) // 2
    return out.crop((ox, oy, ox + w, oy + h))


def light_transition(prev_img: Image.Image, next_img: Image.Image, p: float) -> Image.Image:
    e = ease_in_out(p)
    # push-in / pull-out zoom (subtle)
    pz = push_zoom(prev_img, 1.0 + 0.035 * e)
    nz = push_zoom(next_img, 1.045 - 0.045 * e)
    blended = Image.blend(pz, nz, e)
    # warm flash + light band sweep
    warm_a = int(42 * math.sin(math.pi * p) ** 1.2)
    if warm_a > 0:
        blended = Image.blend(blended, Image.new("RGB", (W, H), (255, 128, 62)), warm_a / 255.0 * 0.55)
    band = light_band()
    bx = int(lerp(-band.width, W + 40, e))
    _clip_paste(blended, _alpha(band, 0.92), bx, 0)
    # tiny bright core line
    d = ImageDraw.Draw(blended, "RGBA")
    d.rectangle((bx + band.width // 2 - 2, 0, bx + band.width // 2 + 2, H), fill=(255, 244, 232, int(120 * math.sin(math.pi * p))))
    return blended


def content_at(t: float) -> Image.Image:
    for a, b, prev_name, next_name in TRANSITIONS:
        if a <= t < b:
            prev_img = render_scene(prev_name, t)
            next_img = render_scene(next_name, t)
            return light_transition(prev_img, next_img, (t - a) / (b - a))
    # normal scene selection
    if t < 5.0:
        name = "hook"
    elif t < 15.0:
        name = "position"
    elif t < 25.0:
        name = "s1"
    elif t < 35.0:
        name = "s2"
    elif t < 45.0:
        name = "s3"
    elif t < 70.0:
        name = "feature"
    elif t < 85.0:
        name = "selfdev"
    else:
        name = "cta"
    return render_scene(name, t)


def add_global_overlays(base: Image.Image, t: float) -> Image.Image:
    d = ImageDraw.Draw(base, "RGBA")
    fade_global = 1.0 - smooth(clamp((t - 88.7) / 1.15))
    # ambient dust
    if fade_global > 0.02:
        for i, (x0, y0, spd, r, ph) in enumerate(DUST):
            x = (x0 + t * 10 * spd) % (W + 40) - 20
            y = y0 + 16 * math.sin(t * 0.35 * spd + ph)
            a = int((16 + 14 * math.sin(t * 0.8 + ph)) * fade_global)
            d.ellipse((x - r, y - r, x + r, y + r), fill=(255, 184, 130, max(0, a)))
    # top brand lockup (after intro logo opens)
    ba = smooth(clamp((t - 0.35) / 0.5)) * fade_global
    if ba > 0.01:
        draw_logo(base, 82, 62, 46, glow=0.18)
        d = ImageDraw.Draw(base, "RGBA")
        d.text((120, 42), "Knot 结记", font=F(25, "bold"), fill=(250, 244, 236, int(255 * ba)), anchor="la")
        d.text((121, 74), "跨端加密记事与待办", font=F(14, "regular"), fill=(160, 176, 200, int(235 * ba)), anchor="la")
    # persistent top-right self-developed badge (0.2s -> 89.5s)
    sa = smooth(clamp((t - 0.16) / 0.32)) * (1.0 - smooth(clamp((t - 89.1) / 0.45)))
    if sa > 0.01:
        bx1, by0, bx0, by1 = W - 58, 34, W - 58 - 198, 88
        pulse = 0.0
        if 70.25 <= t <= 73.7:
            pulse = 0.55 + 0.35 * math.sin((t - 70.25) * 4.2)
        glow_rect(base, (bx0, by0, bx1, by1), radius=27, color=(255, 130, 55, int((90 + 90 * pulse) * sa)), blur=16, grow=2)
        ov = Image.new("RGBA", (bx1 - bx0 + 2, by1 - by0 + 2), (0, 0, 0, 0))
        do = ImageDraw.Draw(ov)
        do.rounded_rectangle((0, 0, ov.width - 1, ov.height - 1), radius=27, fill=(52, 28, 16, 235),
                             outline=(255, 150, 86, 220), width=2)
        do.ellipse((22, 22, 38, 38), fill=(255, 154, 86, 255))
        do.text((52, ov.height // 2 - 1), "自研项目", font=F(26, "black"), fill=(255, 244, 234, 255), anchor="lm")
        _clip_paste(base, _alpha(ov, sa), bx0, by0)
    # subtitles
    cue = subtitles.active_cue(t)
    if cue and fade_global > 0.05:
        c_start, c_end, text = cue
        ft = F(40, "bold")
        d = ImageDraw.Draw(base, "RGBA")
        segs = split_keywords(text, "ALL", (247, 250, 252, 255), (255, 156, 88, 255))
        total = sum(ft.getlength(s) for s, _ in segs)
        # fade in/out 0.1s
        ca = clamp(min((t - c_start) / 0.1, (c_end - t) / 0.1))
        pad_x, pad_y = 30, 13
        bw = int(total + pad_x * 2)
        bh = int(ft.size + pad_y * 2 + 6)
        bx0 = int(960 - bw / 2); by0 = 948; bx1 = bx0 + bw; by1 = by0 + bh
        glass(base, (bx0, by0, bx1, by1), radius=bh // 2, fill=(6, 10, 19, 216), border=(255, 255, 255, 30),
              shadow=True, shadow_alpha=110, border_w=1)
        d = ImageDraw.Draw(base, "RGBA")
        d.rounded_rectangle((bx0 + 16, by0 + 14, bx0 + 20, by1 - 14), radius=2, fill=(255, 138, 61, int(230 * ca)))
        x = 960 - total / 2
        for s, col in segs:
            d.text((x, (by0 + by1) / 2 - 2), s, font=ft, fill=col, anchor="lm")
            x += ft.getlength(s)
    # thin progress bar
    if fade_global > 0.02:
        d = ImageDraw.Draw(base, "RGBA")
        d.rectangle((0, H - 5, W, H), fill=(8, 12, 20, 235))
        d.rectangle((0, H - 5, int(W * clamp(t / DURATION)), H), fill=(255, 138, 61, 235))
        # small tick marks at section boundaries
        for tb in (5, 15, 25, 35, 45, 70, 85):
            x = int(W * tb / DURATION)
            d.rectangle((x - 1, H - 8, x + 1, H), fill=(255, 224, 198, 160))
    # ending fade to black (also fades global overlays)
    fa = smooth(clamp((t - 88.85) / 1.05))
    if fa > 0:
        base.paste((0, 0, 0), (0, 0), Image.new("L", (W, H), int(255 * fa)))
    return base


def render_frame(t: float) -> Image.Image:
    base = content_at(t)
    return add_global_overlays(base, t)


# ================================================================ CLI
def render_to_video(start: int, end: int, out_path: Path, crf: int = 18, preset: str = "medium", log_path: Path | None = None):
    cmd = [
        "ffmpeg", "-y", "-hide_banner", "-loglevel", "error",
        "-f", "rawvideo", "-vcodec", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{W}x{H}", "-r", str(FPS),
        "-i", "-", "-an", "-c:v", "libx264", "-preset", preset, "-crf", str(crf),
        "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-r", str(FPS), str(out_path),
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE)
    t0 = time.time()
    logf = open(log_path, "a") if log_path else None
    for fi in range(start, end):
        t = fi / FPS
        img = render_frame(t).convert("RGB")
        proc.stdin.write(img.tobytes())
        if (fi - start) % 30 == 0:
            el = time.time() - t0
            done = fi - start + 1
            msg = f"frame {fi}/{end} t={t:.2f}s elapsed={el:.1f}s rate={done/max(el,0.001):.2f}fps"
            if logf:
                logf.write(msg + "\n"); logf.flush()
            if fi % 90 == 0:
                print(msg, flush=True)
    proc.stdin.close()
    rc = proc.wait()
    if logf:
        logf.write(f"ffmpeg rc={rc} total={time.time()-t0:.1f}s\n"); logf.close()
    if rc != 0:
        raise RuntimeError(f"ffmpeg exited with {rc}")


def render_previews(times, outdir: Path, prefix: str = "preview"):
    outdir.mkdir(parents=True, exist_ok=True)
    for t in times:
        t0 = time.time()
        img = render_frame(t).convert("RGB")
        p = outdir / f"{prefix}_{t:06.2f}.png"
        img.save(p)
        print(f"preview t={t:.2f}s -> {p} ({time.time()-t0:.2f}s)", flush=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--preview", help="comma separated timestamps (seconds) to render as PNG")
    ap.add_argument("--preview-dir", default=str(BUILD / "preview"))
    ap.add_argument("--start", type=int, default=0)
    ap.add_argument("--end", type=int, default=int(DURATION * FPS))
    ap.add_argument("--pipe-out", help="silent mp4 output for frame range")
    ap.add_argument("--crf", type=int, default=18)
    ap.add_argument("--preset", default="medium")
    ap.add_argument("--all", action="store_true", help="render full video, mux audio, write srt")
    ap.add_argument("--no-video", action="store_true")
    args = ap.parse_args()

    if args.preview:
        times = [float(x) for x in args.preview.split(",") if x.strip()]
        render_previews(times, Path(args.preview_dir))
        return

    if args.all:
        subtitles.write_srt(ROOT / "subtitles.srt")
        silent = BUILD / "video_silent.mp4"
        log = BUILD / "render.log"
        if not args.no_video:
            render_to_video(0, int(DURATION * FPS), silent, crf=args.crf, preset=args.preset, log_path=log)
        final = ROOT / "final.mp4"
        cmd = [
            "ffmpeg", "-y", "-hide_banner", "-loglevel", "error",
            "-i", str(silent), "-i", str(AUDIO / "mix_final.wav"),
            "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-ar", "48000",
            "-t", f"{DURATION:.3f}", "-movflags", "+faststart",
            "-metadata", "title=Knot 结记 · 项目讲解（团队自研）", str(final),
        ]
        subprocess.run(cmd, check=True)
        print("wrote", final)
        return

    if args.pipe_out:
        render_to_video(args.start, args.end, Path(args.pipe_out), crf=args.crf, preset=args.preset, log_path=BUILD / "render.log")
        return
    ap.print_help()


if __name__ == "__main__":
    main()
