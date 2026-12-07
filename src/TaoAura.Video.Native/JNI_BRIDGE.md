# TaoAura AI 原生内核 — JNI 桥接说明（一页）

## 接缝对齐

C# 侧：`src/TaoAura.Video/AuraAiEnhancer.cs` 的 `AuraAiEnhancer.INativeAiKernel`。
原生侧：`src/TaoAura.Video.Native/src/taoai_kernel.cpp`（`taoai::TaoAiKernel`）+ `src/taoai_jni.cpp`（JNI 桥）。

| C# INativeAiKernel | JNI（Java_com_taolive_kernel_TaoAiJni） | 语义 |
|---|---|---|
| `ProcessFrame(...)` | `nativeProcessFrame` | 超分一帧；返回 false=本帧放弃 AI（帧仍交引擎，不吞）。档位取 `nativeApplyLevel` 记账值（2026-12-04 修：此前硬编码 Sd320 致安卓端升降档失效）；`outBytes < srcW×srcH×64` 直接拒绝（防越界） |
| `ApplyLevel(level)` | `nativeApplyLevel` | 切运行口径（记账成功才更新档位账；失败返回 false=保持原口径）。2026-12-04 起超分全档 fp32，档位暂不参与选网 |
| `Dispose()` | `nativeDispose` | 释放全部 ncnn 网络与缓冲 |

另有 `nativeInit(assetDir, numThreads)`：装载模型资产（对应 `init`），幂等。

## 缓冲区约定

- 像素格式：RGBA8888，行主序，stride=宽×4 字节。
- 输入缓冲：DirectBuffer（`GetDirectBufferAddress`），大小=srcW×srcH×4。
- 输出缓冲：DirectBuffer，按 4× 上预分配（srcW×4 × srcH×4 ×4 字节）；`outDims` 回写实际输出宽高。
- 数值口径：输入 0-255；内核内部归一化 [0,1] → 推理 → ×255 反归一化（修正口径，勿回退）。

## 线程约束

- 单实例串行：内核内部有互斥锁，但调用方应单线程喂帧（与 AuraVideoPipeline 渲染线程对齐）。
- 多路播放各建实例（每实例独立 ncnn::Net，内存约 13MB 模型 + 推理工作区）。
- `nativeInit` 主线程调用一次；`ProcessFrame` 渲染线程；`Dispose` 生命周期尾（主线程或渲染线程均可，内部加锁）。

## 模型资产

见 `assets/MODELS.md`（一页素材账）。资产目录随 APK 打包或按需下载（方案口径：约 12MB 按需，C/B 档不下载）。

## 沙箱冒烟（x86，无 JNI）

```
g++ -O2 -std=c++17 \
  -I <aibench>/ncnn/src -I <aibench>/ncnn/build/src \
  -I src tools/smoke_x86.cpp src/taoai_kernel.cpp <aibench>/ncnn/build/src/libncnn.a \
  -o smoke_x86 -lpthread
./smoke_x86 assets <aibench>/realframes/sr_320x180.ppm smoke_out.ppm
# 预期：SMOKE_PASS 1280x720（2026-12-04 起内核全档 fp32，输出与 sr_test fp32 正源逐字节一致）
```
