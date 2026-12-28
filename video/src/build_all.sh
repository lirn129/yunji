#!/usr/bin/env bash
# One-command rebuild of the Yunji 90s project explainer.
# Requirements: ffmpeg/ffprobe, Python 3.11 + Pillow (video venv), Noto Sans CJK SC,
# DejaVu Sans Mono, edge-tts + network (only if narration mp3 files are missing).
set -euo pipefail
cd "$(dirname "$0")/.."
PY="${PY:-$HOME/.venvs/video/bin/python}"
export PY

# 1) narration (keeps existing mp3); 2) original BGM + SFX if missing
"$PY" src/gen_tts.py
if [ ! -f audio/bgm.wav ] || [ ! -f audio/sfx_boom.wav ]; then
  "$PY" src/gen_audio.py
fi

# 3) mix stems, measure/apply +8.2 dB static gain -> -16.3 LUFS, TP -1.4 dBFS
"$PY" src/mix_audio.py
ffmpeg -y -hide_banner -loglevel error -i audio/mix_raw.wav \
  -af "volume=8.2dB,alimiter=limit=0.84:attack=5:release=80:level=false" \
  -ar 48000 -ac 2 audio/mix_final.wav

# 4) render 3 chunks in parallel, concat, write subtitles.srt, mux final.mp4
bash src/render_parallel.sh
