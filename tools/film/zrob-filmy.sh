#!/bin/bash
# 6.10: małe filmy próbne do zrzutów odtwarzacza w CI (tryb pokazowy, --film-dir tools/film).
# Pionowy 9:16 (jak rolka z telefonu) i poziomy 16:9, po 13 s, z licznikiem sekund — na zrzucie widać, że film naprawdę gra.
# Czcionka Sora (OFL) z aplikacji. Wynik: pion.mp4, poziom.mp4 i klatki podglądu pion.jpg, poziom.jpg (jak „poster” z serwera).
set -e
cd "$(dirname "$0")"
font=../../src/GibCord.App/Assets/Fonts/Sora.ttf
zrob() { # nazwa rozmiar tytuł rozmiar-tytułu rozmiar-licznika kolory
  local n=$1 s=$2 t=$3 ft=$4 fc=$5 c=$6
  nice -n 19 ffmpeg -hide_banner -loglevel error -y \
    -f lavfi -i "gradients=s=$s:$c:n=4:speed=0.015:d=13:r=24" -f lavfi -i "anullsrc=r=22050:cl=mono" -t 13 \
    -vf "drawtext=fontfile=$font:text='$t':fontsize=$ft:fontcolor=white:shadowcolor=0x00000080:shadowy=2:x=(w-tw)/2:y=h*0.34,drawtext=fontfile=$font:text='%{eif\:t\:d} s':fontsize=$fc:fontcolor=0xffb98f:shadowcolor=0x00000080:shadowy=2:x=(w-tw)/2:y=h*0.34+$ft*1.6" \
    -c:v libx264 -profile:v main -pix_fmt yuv420p -crf 32 -preset veryslow -g 48 -movflags +faststart -c:a aac -b:a 12k -shortest "$n.mp4"
  nice -n 19 ffmpeg -hide_banner -loglevel error -y -i "$n.mp4" -frames:v 1 -q:v 5 "$n.jpg"
}
zrob pion 360x640 'Film pionowy' 30 76 'c0=0x2b6f78:c1=0x2a1b4a:c2=0xc6653f:c3=0x170f2c'
zrob poziom 640x360 'Film poziomy' 30 64 'c0=0x7c5cd6:c1=0x0f2a3c:c2=0x3a1838:c3=0x1b1430'
ls -la pion.* poziom.*
