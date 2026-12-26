#!/usr/bin/env python3
"""Generate the 16:9 Bilibili cover (1920x1080) from real project assets."""
from __future__ import annotations

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from PIL import Image, ImageDraw, ImageFilter  # noqa: E402

import render_video as rv  # noqa: E402


def main() -> None:
    W, H = 1920, 1080
    base = rv.BG.copy()
    d = ImageDraw.Draw(base, "RGBA")
    rv.glow_circle(base, (1380, 470), 420, color=(255, 105, 40, 110), blur=140, alpha=0.85)
    d = ImageDraw.Draw(base, "RGBA")

    # top-left brand
    rv.draw_logo(base, 150, 118, 88, glow=0.35, glow_color=(255, 120, 50, 150))
    d = ImageDraw.Draw(base, "RGBA")
    d.text((212, 84), "Knot 结记", font=rv.F(46, "black"), fill=(255, 246, 236, 255), anchor="la")
    d.text((214, 142), "跨端加密记事 + 待办", font=rv.F(23, "regular"), fill=(174, 189, 211, 255), anchor="la")

    # headline
    d.text((92, 256), "待办记在电脑上，", font=rv.F(76, "bold"), fill=(250, 246, 240, 255), anchor="la")
    d.text((84, 344), "出门就", font=rv.F(112, "black"), fill=(250, 246, 240, 255), anchor="la")
    d.text((430, 338), "忘了？", font=rv.F(118, "black"), fill=(255, 138, 61, 255), anchor="la")
    d.rounded_rectangle((92, 500, 242, 508), radius=4, fill=(255, 138, 61, 235))
    d.text((92, 538), "我们做了 Knot 结记：一串身份串就是账号，", font=rv.F(33, "medium"), fill=(224, 233, 246, 255), anchor="la")
    d.text((92, 588), "端到端加密的记事 + 待办工具。", font=rv.F(33, "medium"), fill=(224, 233, 246, 255), anchor="la")

    # feature chips
    chips = ["端到端加密", "多端同步", "离线可用", "多人协作"]
    x = 92
    for ch in chips:
        x0, y0, x1, y1 = rv.pill(base, x, 676, ch, rv.F(26, "bold"), fill=(255, 138, 61, 26),
                                  border=(255, 146, 82, 170), fg=(255, 208, 164, 255), pad_x=20, pad_y=10)
        x = x1 + 14
    d = ImageDraw.Draw(base, "RGBA")
    # bottom badge
    rv.pill(base, 92, 794, "自研项目  ·  90 秒项目讲解", rv.F(28, "bold"), fill=(255, 138, 61, 36),
            border=(255, 146, 82, 220), fg=(255, 236, 220, 255), pad_x=26, pad_y=13, icon_dot=True)
    rv.pill(base, 92, 880, "本地加密  ·  服务端只见密文  ·  macOS / Windows / Linux / Android", rv.F(22, "medium"),
            fill=(10, 18, 31, 220), border=(255, 255, 255, 36), fg=(188, 202, 222, 255), pad_x=18, pad_y=10)

    # right: tilted real screenshot inside a glass browser window
    shot = rv.SHOTS_IMG["01_release_note.png"]
    cw, ch = 820, int(820 * 950 / 1500)  # 820x519
    shot = shot.resize((cw, ch), Image.Resampling.LANCZOS)
    win_w, win_h = cw + 4, ch + 46
    win = Image.new("RGBA", (win_w + 80, win_h + 80), (0, 0, 0, 0))
    wd = ImageDraw.Draw(win)
    # shadow
    wd.rounded_rectangle((48, 56, win_w + 32, win_h + 60), radius=24, fill=(0, 0, 0, 165))
    win = win.filter(ImageFilter.GaussianBlur(18))
    wd = ImageDraw.Draw(win)
    # panel
    wd.rounded_rectangle((40, 40, 40 + win_w, 40 + win_h), radius=24, fill=(12, 21, 36, 250),
                         outline=(255, 255, 255, 48), width=3)
    # title bar dots
    for i, col in enumerate(((255, 95, 86, 235), (255, 189, 46, 235), (39, 201, 99, 235))):
        wd.ellipse((60 + i * 22, 56, 72 + i * 22, 68), fill=col)
    wd.text((150, 62), "Knot 结记 · 真实界面", font=rv.F(17, "regular"), fill=(166, 180, 203, 255), anchor="lm")
    wd.rounded_rectangle((40 + win_w - 144, 50, 40 + win_w - 18, 74), radius=12, fill=(255, 138, 61, 34),
                         outline=(255, 146, 82, 160), width=1)
    wd.text((40 + win_w - 81, 62), "真实截图", font=rv.F(15, "bold"), fill=(255, 190, 132, 255), anchor="mm")
    mask = Image.new("L", (cw, ch), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, cw - 1, ch - 1), radius=18, fill=255)
    win.paste(shot, (42, 84), mask)
    # rotate and composite
    rot = win.rotate(-2.6, resample=Image.Resampling.BICUBIC, expand=True)
    rv._clip_paste(base, rot, 1012, 205)

    # small orange pointer accent
    d = ImageDraw.Draw(base, "RGBA")
    d.rounded_rectangle((1032, 930, 1730, 986), radius=28, fill=(12, 20, 35, 228), outline=(255, 146, 82, 130), width=2)
    d.ellipse((1060, 950, 1076, 966), fill=(255, 154, 86, 255))
    d.text((1094, 958), "不用注册 · 不用邮箱 · 不用密码", font=rv.F(27, "bold"), fill=(255, 236, 220, 255), anchor="lm")

    out = ROOT / "cover.jpg"
    base.convert("RGB").save(out, quality=93, subsampling=0, optimize=True)
    print("wrote", out, out.stat().st_size, "bytes")


if __name__ == "__main__":
    main()
