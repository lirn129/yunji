#!/usr/bin/env python3
"""Subtitle data + SRT writer for the Knot project video.

Times are in seconds. Burned-in subtitles use the same cues and times;
keyword highlighting is applied in render_video.py.
"""
from __future__ import annotations

import json
from pathlib import Path

CUES = [
    (0.55, 2.05, "你有没有试过："),
    (2.05, 4.85, "待办记在电脑上，出门就忘了？"),
    (5.40, 8.05, "我们做了 Knot 结记，"),
    (8.05, 11.20, "一个跨端协作的加密记事和待办工具。"),
    (11.20, 14.20, "不用邮箱密码，一串身份串就是账号。"),
    (15.60, 17.20, "场景一，随手记。"),
    (17.20, 19.75, "开会要点丢进笔记，打个标签，"),
    (19.75, 22.70, "本地搜索马上找到。"),
    (25.50, 27.40, "场景二，团队共享。"),
    (27.40, 30.50, "建个组织，把发布清单和待办放进去，"),
    (30.50, 34.00, "谁改了哪条，历史里都查得到。"),
    (35.50, 37.30, "场景三，到点提醒。"),
    (37.30, 40.65, "待办设好截止时间，重复待办勾完自动顺延，"),
    (40.65, 44.55, "到期后提醒中心统一处理。"),
    (45.70, 47.35, "先看加密。"),
    (47.35, 49.90, "标题、正文和附件先在本地加密，"),
    (50.25, 52.75, "服务端只拿到密文。"),
    (53.60, 55.70, "再看同步。"),
    (55.70, 58.15, "电脑和手机增量同步；"),
    (58.15, 60.55, "没网先写本地库，联网自动补传；"),
    (60.55, 62.80, "两边同时改，留冲突副本。"),
    (62.90, 64.70, "最后是提醒。"),
    (64.70, 67.50, "各组织的待办聚在一处，"),
    (67.50, 70.70, "逾期、以后、没定日期，分得清清楚楚。"),
    (70.70, 73.25, "从界面到服务端都是我们自己写的："),
    (73.25, 76.55, "Vue 3、Tauri 2 加 Rust，服务端 .NET 10。"),
    (76.55, 80.00, "macOS、Windows、Linux、Android 四个平台"),
    (80.00, 83.15, "也都出了安装包。"),
    (84.50, 86.35, "本项目为团队自研，"),
    (86.35, 89.95, "安装包和文档都在仓库，欢迎交流。"),
]


def _fmt(ts: float) -> str:
    if ts < 0:
        ts = 0.0
    ms = int(round(ts * 1000))
    h, ms = divmod(ms, 3600_000)
    m, ms = divmod(ms, 60_000)
    s, ms = divmod(ms, 1000)
    return f"{h:02d}:{m:02d}:{s:02d},{ms:03d}"


def write_srt(path: str | Path) -> None:
    lines = []
    for i, (start, end, text) in enumerate(CUES, 1):
        lines.append(str(i))
        lines.append(f"{_fmt(start)} --> {_fmt(end)}")
        lines.append(text)
        lines.append("")
    Path(path).write_text("\n".join(lines), encoding="utf-8")


def active_cue(t: float):
    for start, end, text in CUES:
        if start <= t < end:
            return start, end, text
    return None


if __name__ == "__main__":
    out = Path(__file__).resolve().parent.parent / "subtitles.srt"
    write_srt(out)
    print(f"wrote {out} ({len(CUES)} cues)")
