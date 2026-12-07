#!/bin/bash
# AI 版出包（分树改造 2026-12-05，老板令「两个版本要分树」）：
# AI 版线=vc26-bingyuan（主检出），全量 AI 模块（模型/内核库/JNI/设置页开关）随包；
# 常规版走独立分支独立 worktree（见 build-regular.sh），两目录并行出包互不干扰。
# 用法：./build-ai.sh [phone|tv|both]（缺省 both）
set -u
cd /root/workspace/projects/3222696/stage3/TaoLiveNext
export DOTNET_ROOT=/root/workspace/.local/dotnet10
export PATH=$DOTNET_ROOT:$PATH
export DOTNET_gcServer=0
SDK_ARGS="-p:AndroidSdkDirectory=/root/workspace/.local/android-sdk -p:JavaSdkDirectory=/root/workspace/.local/jdk-21.0.13+9"
TARGET="${1:-both}"

build_tv() {
  echo "=== TV AI BUILD START $(date +%T) ==="
  dotnet build src/TaoLive.Tv/TaoLive.Tv.csproj -c Release -maxcpucount:1 -p:UseSharedCompilation=false $SDK_ARGS > /tmp/build_tv_ai.log 2>&1
  echo "TV EXIT=$?"
  echo "TV errors: $(grep -c ': error' /tmp/build_tv_ai.log)"
  echo "TV warnings: $(grep -c ': warning' /tmp/build_tv_ai.log)"
  ls -la src/TaoLive.Tv/bin/Release/net10.0-android36.0/*-Signed.apk 2>/dev/null
}

build_phone() {
  echo "=== PHONE AI BUILD START $(date +%T) ==="
  dotnet build src/TaoLive.Phone/TaoLive.Phone.csproj -c Release -maxcpucount:1 -p:UseSharedCompilation=false $SDK_ARGS > /tmp/build_phone_ai.log 2>&1
  echo "PHONE EXIT=$?"
  echo "PHONE errors: $(grep -c ': error' /tmp/build_phone_ai.log)"
  echo "PHONE warnings: $(grep -c ': warning' /tmp/build_phone_ai.log)"
  ls -la src/TaoLive.Phone/bin/Release/net10.0-android36.0/*-Signed.apk 2>/dev/null
}

case "$TARGET" in
  tv) build_tv ;;
  phone) build_phone ;;
  both) build_tv; build_phone ;;
  *) echo "用法：./build-ai.sh [phone|tv|both]" ;;
esac
echo "=== DONE $(date +%T) ==="
