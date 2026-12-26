#!/usr/bin/env bash
# Render the 90s film in 3 parallel chunks, concat, and mux with audio.
# Run from anywhere: bash src/render_parallel.sh
set -euo pipefail
cd "$(dirname "$0")/.."
PY="${PY:-$HOME/.venvs/video/bin/python}"
mkdir -p build/chunks

RANGES=("0 900" "900 1800" "1800 2700")
pids=()
i=0
for r in "${RANGES[@]}"; do
  read -r s e <<< "$r"
  echo "[chunk $i] frames $s..$e"
  "$PY" src/render_video.py --start "$s" --end "$e" --pipe-out "build/chunks/part_$i.mp4" --preset fast --crf 18 > "build/chunks/part_$i.log" 2>&1 &
  pids+=($!)
  i=$((i+1))
done

fail=0
for pid in "${pids[@]}"; do
  if ! wait "$pid"; then fail=1; fi
done
if [ "$fail" -ne 0 ]; then
  echo "a render chunk failed; see build/chunks/part_*.log" >&2
  exit 1
fi

: > build/chunks/list.txt
for i in 0 1 2; do
  echo "file 'part_$i.mp4'" >> build/chunks/list.txt
done
ffmpeg -y -hide_banner -loglevel error -f concat -safe 0 -i build/chunks/list.txt -c copy build/video_silent.mp4

"$PY" src/subtitles.py
if [ -f audio/mix_final.wav ]; then
  ffmpeg -y -hide_banner -loglevel error \
    -i build/video_silent.mp4 -i audio/mix_final.wav \
    -map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 192k -ar 48000 \
    -t 90.000 -movflags +faststart \
    -metadata "title=Knot 结记 · 项目讲解（团队自研）" final.mp4
  echo "wrote final.mp4"
else
  echo "audio/mix_final.wav missing; run src/mix_audio.py and gain step first" >&2
  exit 1
fi
