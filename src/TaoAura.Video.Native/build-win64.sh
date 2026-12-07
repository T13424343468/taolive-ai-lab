#!/usr/bin/env bash
# taoai.dll (Win x64) 交叉编译脚本（2026-12-04「去找」Win 原生件批）
# 依赖：mingw-w64（x86_64-w64-mingw32-g++）+ ncnn win64 静态库（build-win64，见文末口径）
# 用法：在 src/TaoAura.Video.Native 下执行 ./build-win64.sh <ncnn-win64-build-dir>
# 产物：build-win64/taoai/taoai.dll → 落 src/TaoLive.Win/native/taoai.dll 随包
set -euo pipefail

NCNN_BUILD="${1:-/root/workspace/.local/ncnn-build/build-win64}"
SRC_DIR="$(cd "$(dirname "$0")/src" && pwd)"
OUT_DIR="$(dirname "$0")/build-win64/taoai"
mkdir -p "$OUT_DIR"

x86_64-w64-mingw32-g++ -O2 -std=c++17 -shared -static \
  -DTAOAI_BUILD_DLL \
  -I "$SRC_DIR" \
  -I "$NCNN_BUILD/../ncnn-src/src" \
  -I "$NCNN_BUILD/src" \
  "$SRC_DIR/taoai_kernel.cpp" "$SRC_DIR/taoai_c_api.cpp" \
  "$NCNN_BUILD/src/libncnn.a" \
  -o "$OUT_DIR/taoai.dll" \
  -static-libgcc -static-libstdc++ \
  -lpthread -lws2_32
echo "OK: $OUT_DIR/taoai.dll"
x86_64-w64-mingw32-objdump -f "$OUT_DIR/taoai.dll" | grep architecture || true
