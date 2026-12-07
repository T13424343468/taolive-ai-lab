#!/bin/bash
# TaoAI 原生库重编脚本（整帧直进批 2026-12-04）
# 用法: build_android_so.sh arm64|armv7
# 编译/链接参数逐字取自 build-<abi>/CMakeFiles/taoai_kernel.dir/{flags.make,link.txt}，产物落 lib/ 目录约定位。
set -e
ABI="$1"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
NDK=/root/workspace/.local/ndk-build/android-ndk-r27c/toolchains/llvm/prebuilt/linux-x86_64
CLANGXX="$NDK/bin/clang++"
SRC="$ROOT/src"
BUILD="$ROOT/build-$ABI"

if [ "$ABI" = "arm64" ]; then
  NCNN=/root/workspace/.local/ncnn-build/ncnn-install
  TARGET="--target=aarch64-none-linux-android24"
  LIBLOG_DIR="$NDK/sysroot/usr/lib/aarch64-linux-android/24"
  EXTRA_LINK="-fopenmp -static-openmp -Wl,-wrap,__kmp_affinity_determine_capable -ldl"
  EXTRA_LINK_TAIL="-landroid -ljnigraphics -llog -latomic -lm"
  OUT="$BUILD/libtaoai_kernel.so"
  DESTS="$ROOT/../TaoLive.Phone/lib/arm64-v8a/libtaoai.so $ROOT/../TaoLive.Tv/lib/arm64-v8a/libtaoai.so"
elif [ "$ABI" = "armv7" ]; then
  NCNN=/root/workspace/.local/ncnn-build/ncnn-install-armv7
  TARGET="--target=armv7-none-linux-androideabi24"
  LIBLOG_DIR="$NDK/sysroot/usr/lib/arm-linux-androideabi/24"
  EXTRA_LINK="-fopenmp -static-openmp -Wl,-wrap,__kmp_affinity_determine_capable"
  EXTRA_LINK_TAIL="-landroid -ljnigraphics -llog -latomic -lm"
  OUT="$BUILD/libtaoai_kernel.so"
  DESTS="$ROOT/../TaoLive.Tv/lib/armeabi-v7a/libtaoai.so"
else
  echo "ABI must be arm64 or armv7" >&2; exit 2
fi

COMMON_FLAGS="-g -DANDROID -fdata-sections -ffunction-sections -funwind-tables -fstack-protector-strong -no-canonical-prefixes -D_FORTIFY_SOURCE=2 -Wformat -Werror=format-security -O3 -DNDEBUG -std=gnu++17 -fPIC -O2 -fvisibility=hidden -fno-rtti -fno-exceptions -pthread"
if [ "$ABI" = "armv7" ]; then
  COMMON_FLAGS="$COMMON_FLAGS -march=armv7-a -mthumb"
fi
QNN_FLAGS=""
if [ -n "$TAOAI_QNN_SDK" ] && [ "$ABI" = "arm64" ]; then
  QNN_FLAGS="-DTAOAI_WITH_QNN -I$TAOAI_QNN_SDK/include/QNN"
fi
INCLUDES="-I$SRC -isystem $NCNN/include/ncnn"
LINK_FLAGS="-fPIC -g -DANDROID -fdata-sections -ffunction-sections -funwind-tables -fstack-protector-strong -no-canonical-prefixes -D_FORTIFY_SOURCE=2 -Wformat -Werror=format-security -O3 -DNDEBUG -static-libstdc++ -Wl,--build-id=sha1 -Wl,--no-rosegment -Wl,--no-undefined-version -Wl,--fatal-warnings -Wl,--no-undefined -Qunused-arguments -Wl,-z,max-page-size=16384 -Wl,--gc-sections"

mkdir -p "$BUILD/CMakeFiles/taoai_kernel.dir/src"
OBJS=""
for f in taoai_kernel.cpp taoai_warp.cpp taoai_qnn.cpp taoai_audio.cpp taoai_c_api.cpp taoai_jni.cpp; do
  OBJ="$BUILD/CMakeFiles/taoai_kernel.dir/src/${f}.o"
  echo "[compile] $f"
  "$CLANGXX" $TARGET --sysroot="$NDK/sysroot" $COMMON_FLAGS $QNN_FLAGS $INCLUDES -Dtaoai_kernel_EXPORTS -c "$SRC/$f" -o "$OBJ"
  OBJS="$OBJS $OBJ"
done

echo "[link] $OUT"
if [ "$ABI" = "arm64" ]; then
  GLSLANG_LIBS="$NCNN/lib/libglslang.a $NCNN/lib/libSPIRV.a $NCNN/lib/libMachineIndependent.a $NCNN/lib/libOGLCompiler.a $NCNN/lib/libOSDependent.a $NCNN/lib/libGenericCodeGen.a"
else
  # armv7 ncnn 无 Vulkan 构建，不链 glslang 系（对齐 build-armv7 link.txt）
  GLSLANG_LIBS=""
fi
"$CLANGXX" $TARGET --sysroot="$NDK/sysroot" $LINK_FLAGS -shared -Wl,-soname,libtaoai_kernel.so -o "$OUT" $OBJS \
  "$NCNN/lib/libncnn.a" "$LIBLOG_DIR/liblog.so" $EXTRA_LINK -pthread $GLSLANG_LIBS $EXTRA_LINK_TAIL

for d in $DESTS; do
  mkdir -p "$(dirname "$d")"
  cp "$OUT" "$d"
  echo "[deliver] $d"
done
ls -la $DESTS
