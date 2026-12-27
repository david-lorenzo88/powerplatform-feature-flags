#!/usr/bin/env bash
# Rebuilds the demo video and its music in out/. See README.md for what it needs.
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p out/plates out/seg
cd out

python3 ../plates.py
python3 ../render.py 0 & even=$!
python3 ../render.py 1 & odd=$!
wait "$even"; wait "$odd"
for f in seg/??.mp4; do echo "file '$f'"; done > list.txt
ffmpeg -v error -y -f concat -safe 0 -i list.txt -c copy silent.mp4

python3 ../music.py
# Lift the quiet start by 5 dB, falling to 0 at 55 s, and keep the peaks under -1.9 dBFS.
limit="alimiter=limit=0.8:level=false"
ffmpeg -v error -y -i music.wav -ar 48000 -c:a pcm_s16le \
  -af "volume=-1.7dB,$limit:attack=3:release=80,volume='pow(10,max(0,5*(1-t/55))/20)':eval=frame,$limit" mixed.wav
ffmpeg -v error -y -i mixed.wav -c:a libmp3lame -b:a 256k ship-it-dark-music.mp3
ffmpeg -v error -y -i silent.mp4 -i mixed.wav -map 0:v:0 -map 1:a -c:v copy -c:a aac -b:a 256k \
  -movflags +faststart ship-it-dark-demo.mp4
