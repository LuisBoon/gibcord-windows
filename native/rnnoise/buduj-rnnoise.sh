#!/bin/bash
# GibCord 6.8 — librnnoise.so do testów rdzenia na Linuksie (ta sama wersja RNNoise i ten sam model co rnnoise.dll z CI).
# Wynik: native/out/linux-x64/librnnoise.so — projekt testów kopiuje ją sam, gdy jest.
# Na serwerze z produkcją uruchamiać z niskim priorytetem:  nice -n 19 ionice -c3 native/rnnoise/buduj-rnnoise.sh
set -euo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
NATIVE=$(dirname "$HERE")
# wersje bierzemy z buduj-rnnoise.ps1, żeby obie biblioteki zawsze były z tego samego commitu i modelu
COMMIT=$(grep -oP "^\\\$Commit = '\K[0-9a-f]{40}" "$HERE/buduj-rnnoise.ps1")
MODEL=$(grep -oP "^\\\$ModelSha = '\K[0-9a-f]{64}" "$HERE/buduj-rnnoise.ps1")
SRC=$NATIVE/rnnoise-src OUT=$NATIVE/out/linux-x64 OBJ=$NATIVE/obj-linux-x64
[ -f "$OUT/librnnoise.so" ] && [ "${1:-}" != "--force" ] && { echo "librnnoise.so już jest"; exit 0; }
if [ ! -d "$SRC/.git" ]; then mkdir -p "$SRC"; git -C "$SRC" init -q; git -C "$SRC" remote add origin https://github.com/xiph/rnnoise.git; fi
git -C "$SRC" fetch -q --depth 1 origin "$COMMIT"
git -C "$SRC" checkout -q --force FETCH_HEAD
[ "$(git -C "$SRC" rev-parse HEAD)" = "$COMMIT" ] || { echo "inny commit RNNoise"; exit 1; }
[ "$(tr -d '[:space:]' < "$SRC/model_version")" = "$MODEL" ] || { echo "model_version inny niż przypięty"; exit 1; }
TGZ=rnnoise_data-$MODEL.tar.gz
cd "$NATIVE"
if [ ! -f "$TGZ" ] || [ "$(sha256sum "$TGZ" | cut -d' ' -f1)" != "$MODEL" ]; then curl -fsSL --retry 3 -o "$TGZ" "https://media.xiph.org/rnnoise/models/$TGZ"; fi
[ "$(sha256sum "$TGZ" | cut -d' ' -f1)" = "$MODEL" ] || { rm -f "$TGZ"; echo "zła suma SHA-256 modelu"; exit 1; }
tar -xzf "$TGZ" -C rnnoise-src src/rnnoise_data.h src/rnnoise_data_little.c
rm -rf "$OBJ"; mkdir -p "$OBJ" "$OUT"
S=$SRC/src
CF=(-O2 -fPIC -fvisibility=hidden -w -DRNNOISE_BUILD -DDISABLE_DEBUG_FLOAT=1 -DRNN_ENABLE_X86_RTCD -DCPU_INFO_BY_ASM -I"$SRC/include" -I"$S")
for f in denoise rnn pitch kiss_fft celt_lpc nnet nnet_default parse_lpcnet_weights rnnoise_tables rnnoise_data_little x86/x86cpu x86/x86_dnn_map; do
  gcc "${CF[@]}" -c "$S/$f.c" -o "$OBJ/$(basename $f).o"
done
gcc "${CF[@]}" -msse4.1 -c "$S/x86/nnet_sse4_1.c" -o "$OBJ/nnet_sse4_1.o"
gcc "${CF[@]}" -mavx -mfma -mavx2 -c "$S/x86/nnet_avx2.c" -o "$OBJ/nnet_avx2.o"
gcc -shared -o "$OUT/librnnoise.so" "$OBJ"/*.o -lm
cp "$SRC/COPYING" "$OUT/rnnoise-COPYING.txt"
rm -rf "$OBJ"
ls -la "$OUT/librnnoise.so"
