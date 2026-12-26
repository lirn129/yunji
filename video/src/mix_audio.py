#!/usr/bin/env python3
"""Mix narration (TTS), original BGM and SFX into a 90s stereo WAV.

Usage: python src/mix_audio.py
Then mux with ffmpeg (see README): audio from audio/mix_raw.wav is normalised
by the render script using measured gain.
"""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
AUDIO = ROOT / "audio"

WHOOSH = [4.99, 14.99, 24.99, 34.99, 44.99, 53.16, 62.74, 70.09, 84.87]
CLICKS = [11.05, 18.95, 28.95, 31.00]
PINGS = [5.25, 11.40, 19.15, 31.30, 42.45, 50.20, 57.15, 64.30, 70.95, 77.00]
BOOMS = [0.30, 46.00, 70.50]


def main() -> None:
    segs = json.loads((ROOT / "src" / "narration_timed.json").read_text(encoding="utf-8"))
    inputs: list[str] = ["-i", str(AUDIO / "bgm.wav")]
    chains: list[str] = []
    labels: list[str] = []

    chains.append("[0:a]volume=0.55[bgm0]")
    labels.append("[bgm0]")

    idx = 1
    for s in segs:
        inputs += ["-i", str(AUDIO / f"{s['id']}.mp3")]
        ms = int(round(s["start"] * 1000))
        chains.append(
            f"[{idx}:a]aresample=48000,aformat=channel_layouts=stereo,adelay={ms}|{ms},volume=1.0[n{idx}]"
        )
        labels.append(f"[n{idx}]")
        idx += 1

    sfx_groups = [
        ("sfx_click.wav", CLICKS, 0.42, "click"),
        ("sfx_whoosh.wav", WHOOSH, 0.32, "whoosh"),
        ("sfx_ping.wav", PINGS, 0.36, "ping"),
        ("sfx_boom.wav", BOOMS, 0.42, "boom"),
    ]
    for fname, times, vol, tag in sfx_groups:
        inputs += ["-i", str(AUDIO / fname)]
        for j, t in enumerate(times):
            ms = int(round(t * 1000))
            out = f"x{tag}{j}"
            chains.append(
                f"[{idx}:a]aresample=48000,aformat=channel_layouts=stereo,adelay={ms}|{ms},volume={vol}[{out}]"
            )
            labels.append(f"[{out}]")
        idx += 1

    mix = "".join(labels) + f"amix=inputs={len(labels)}:duration=longest:normalize=0,atrim=0:90,asetpts=PTS-STARTPTS,alimiter=limit=0.97[out]"
    chains.append(mix)
    filter_complex = ";".join(chains)
    (ROOT / "build").mkdir(exist_ok=True)
    fc_path = ROOT / "build" / "audio_filter.txt"
    fc_path.write_text(filter_complex, encoding="utf-8")
    out = AUDIO / "mix_raw.wav"
    cmd = ["ffmpeg", "-y", "-hide_banner", "-loglevel", "error"] + inputs + [
        "-filter_complex_script", str(fc_path), "-map", "[out]", "-t", "90", "-ar", "48000", "-ac", "2", str(out)
    ]
    subprocess.run(cmd, check=True)
    print("wrote", out)


if __name__ == "__main__":
    main()
