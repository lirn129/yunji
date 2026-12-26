#!/usr/bin/env python3
"""Synthesize narration with Edge TTS (zh-CN-YunxiNeural) and write timing JSON.

Existing mp3 files are kept unless --force is passed. You need network access
to Microsoft's Edge TTS endpoint; the rest of the pipeline works offline.
"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
AUDIO = ROOT / "audio"
EDGE_TTS = os.environ.get("EDGE_TTS", os.path.expanduser("~/.venvs/video/bin/edge-tts"))
VOICE = "zh-CN-YunxiNeural"


def probe_duration(path: Path) -> float:
    out = subprocess.check_output(
        ["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", str(path)],
        text=True,
    ).strip()
    return float(out)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--force", action="store_true")
    args = ap.parse_args()
    segs = json.loads((ROOT / "src" / "narration_segments.json").read_text(encoding="utf-8"))
    for i, s in enumerate(segs):
        mp3 = AUDIO / f"{s['id']}.mp3"
        rate = "+14%" if i >= 8 else "+8%"
        if args.force or not mp3.exists():
            print(f"TTS {s['id']} ({rate}) ...")
            subprocess.run([EDGE_TTS, "--voice", VOICE, f"--rate={rate}", "--text", s["text"], "--write-media", str(mp3)], check=True)
        s["duration"] = probe_duration(mp3)
        s["rate"] = rate
        print(f"  {s['id']}: start={s['start']:.2f}s duration={s['duration']:.2f}s end={s['start']+s['duration']:.2f}s")
    (ROOT / "src" / "narration_timed.json").write_text(json.dumps(segs, ensure_ascii=False, indent=2), encoding="utf-8")
    print("wrote src/narration_timed.json")


if __name__ == "__main__":
    main()
