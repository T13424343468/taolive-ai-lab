#!/bin/bash
# 双端AI版重出包（老板令 2026-12-04 13:0x）：预置库同步+双64/双32 ABI 口径
# 电视双32（arm+x86）→ 手机双64（arm64+x64），串行构建（源码树单构建铁律）
set -u
cd /root/workspace/projects/3222696/stage3/TaoLiveNext
export DOTNET_ROOT=/root/workspace/.local/dotnet10
export PATH=$DOTNET_ROOT:$PATH
export DOTNET_gcServer=0
SDK_ARGS="-p:AndroidSdkDirectory=/root/workspace/.local/android-sdk -p:JavaSdkDirectory=/root/workspace/.local/jdk-21.0.13+9"

echo "=== TV BUILD START $(date +%T) ==="
dotnet build src/TaoLive.Tv/TaoLive.Tv.csproj -c Release -maxcpucount:1 -p:UseSharedCompilation=false $SDK_ARGS > /tmp/build_tv.log 2>&1
echo "TV EXIT=$?"
echo "TV errors: $(grep -c ': error' /tmp/build_tv.log)"
echo "TV warnings: $(grep -c ': warning' /tmp/build_tv.log)"
ls -la src/TaoLive.Tv/bin/Release/net10.0-android36.0/*-Signed.apk 2>/dev/null

echo "=== PHONE BUILD START $(date +%T) ==="
dotnet build src/TaoLive.Phone/TaoLive.Phone.csproj -c Release -maxcpucount:1 -p:UseSharedCompilation=false $SDK_ARGS > /tmp/build_phone.log 2>&1
echo "PHONE EXIT=$?"
echo "PHONE errors: $(grep -c ': error' /tmp/build_phone.log)"
echo "PHONE warnings: $(grep -c ': warning' /tmp/build_phone.log)"
ls -la src/TaoLive.Phone/bin/Release/net10.0-android36.0/*-Signed.apk 2>/dev/null
echo "=== ALL DONE $(date +%T) ==="
