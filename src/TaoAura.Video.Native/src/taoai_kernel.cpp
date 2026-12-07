// TaoAura AI 原生内核（老板 2026-12-03 令：内置模型引擎）
// 2026-12-05 老板令 AI 内核换装：插帧 RIFE→IFRNet（官方 ncnn 端侧包，零转换集成，TaoWarp 自定义层随 RIFE 退位）；
// 超分 int8 款与通用备选款资产清理（定稿：SPAN 2x 就位后接任，fp32 款过渡在班）。
// 推理链正源：aibench/dump_i8fix.cpp（修正口径 int8，MAE 3.91）+ aibench/stab.cpp（RIFE TaoWarp 层，已退位）
// 铁律：归一化输入（/255）→ 推理 → 反归一化（×255）——勿回退旧口径（旧口径输出偏蓝发暗，线上超分一直是坏的）
// 线程约束：TaoAiKernel 非线程安全，单实例串行调用；多路播放各建实例。
// 本文件纯 C++（ncnn 依赖），JNI 桥在 taoai_jni.cpp（安卓侧编译）。

#include "taoai_kernel.h"
#include "taoai_warp.h" // IFRNet 自定义 Warp 层（2026-12-05 闪退修复批：模型含 8 处 ifrnet.Warp，缺层=装载半态→前向段错误）
#include <cmath>
#include <cstring>
#include <string>
#include <vector>

#include "net.h"       // ncnn
#include "gpu.h"       // ncnn（VULKAN=OFF 编译时仅头文件依赖，运行时走 CPU）
#include "platform.h"  // ncnn

// 日志口径（老板 18:44 令「失败必留痕」）：安卓落 logcat，其他平台落 stderr。
#ifdef __ANDROID__
#include <android/log.h>
#define TAOAI_LOGI(...) __android_log_print(ANDROID_LOG_INFO, "TaoAI", __VA_ARGS__)
#define TAOAI_LOGE(...) __android_log_print(ANDROID_LOG_ERROR, "TaoAI", __VA_ARGS__)
#else
#include <cstdio>
#define TAOAI_LOGI(...) do { fprintf(stderr, "[TaoAI] " __VA_ARGS__); fprintf(stderr, "\n"); } while (0)
#define TAOAI_LOGE(...) do { fprintf(stderr, "[TaoAI][E] " __VA_ARGS__); fprintf(stderr, "\n"); } while (0)
#endif

namespace taoai {

// IFRNet 插帧网（2026-12-05 换装）：官方 ncnn 端侧包直出中间帧，无需自定义层；
// RIFE 的 TaoWarp 流场后处理层随 RIFE 一并退位（定稿：清理掉备替换的模型）。

TaoAiKernel::TaoAiKernel() = default;
TaoAiKernel::~TaoAiKernel() { dispose(); }

bool TaoAiKernel::init(const char* asset_dir, int num_threads)
{
    std::lock_guard<std::mutex> lk(_mtx);
    if (_inited) return true;
    if (!asset_dir || num_threads < 1) return false;
    _threads = num_threads;
    _asset_dir = asset_dir;

    // GPU 全开（老板 2026-12-04 令「根据设备能力有就都开」）：设备有 Vulkan 就开 GPU 推理，
    // 半精度随 GPU/CPU 支持自动启用。装载后跑 GPU 自检（64x64 小帧直进）：
    // 自检不过（驱动异常/显存不足）自动回 CPU 重装——18:44 令「不支持的自动走 CPU 兜底」落实现。
#if NCNN_VULKAN
    if (ncnn::get_gpu_count() > 0)
    {
        int dev = ncnn::get_default_gpu_index();
        if (dev >= 0)
        {
            _gpu_index = dev;
            _gpu = true;
        }
    }
#endif

    if (!load_nets(_asset_dir, num_threads)) return false;
    _inited = true; // 自检走 process_frame_unlocked 需在位；后续失败回退不回滚此旗（dispose 统一管）

    // GPU 自检（18:44 令欠账收口）：小帧真跑一遍超分链路，GPU 推理失败即回 CPU 重装，绝不让 AI 带崩播放
    if (_gpu)
    {
        const int tw = 64, th = 64;
        std::vector<unsigned char> test_in((size_t)tw * th * 4, 128);
        std::vector<unsigned char> test_out((size_t)tw * th * 4 * 16, 0);
        int ow = 0, oh = 0;
        bool ok = process_frame_unlocked(test_in.data(), tw * 4, tw, th, test_out.data(),
                                         (tw * 4) * 4, &ow, &oh, Level::Full);
        if (!ok)
        {
            TAOAI_LOGE("GPU self-test failed, fallback to CPU (rebuild nets)");
            _inited = false;
            dispose_nets();
            _gpu = false;
            _gpu_index = -1;
            if (!load_nets(_asset_dir, num_threads)) return false;
        }
        else
        {
            TAOAI_LOGI("GPU self-test ok (%dx%d -> %dx%d)", tw, th, ow, oh);
        }
    }

    _inited = true;
    return true;
}

bool TaoAiKernel::load_nets(const std::string& dir, int num_threads)
{
    // 超分网（2026-12-04 老板令修块状瑕疵：实测真源帧 int8 PSNR 25.99dB 低于无AI基线 26.86dB，
    // 字幕/平坦亮区块状瑕疵坐实；全档位切 fp32（27.78dB，高于基线 0.92dB）。
    // 2026-12-05 换装批：int8 款与通用备选款资产已清理（定稿），仅装载 fp32 过渡款；
    // SPAN 2x（切块推理）就位后接任超分正选。）
    _sr_fp32_net = new ncnn::Net();
    _sr_fp32_net->opt.num_threads = num_threads;
    _sr_fp32_net->opt.use_fp16_packed = true;
    _sr_fp32_net->opt.use_fp16_storage = true;
    _sr_fp32_net->opt.use_fp16_arithmetic = true;
#if NCNN_VULKAN
    _sr_fp32_net->opt.use_vulkan_compute = _gpu;
    if (_gpu) _sr_fp32_net->set_vulkan_device(_gpu_index);
#endif
    if (_sr_fp32_net->load_param((dir + "/realesr-animevideov3-x4.param").c_str())) goto fail;
    if (_sr_fp32_net->load_model((dir + "/realesr-animevideov3-x4.bin").c_str())) goto fail;

    // IFRNet 插帧网（2026-12-05 换装：官方 ncnn 端侧包，输入 in0/in1/in2 → 输出 out0，与旧 RIFE 接口同形）。
    // 2026-12-05 闪退修复批（真机实锤+沙箱冒烟复现）：模型含 8 处 ifrnet.Warp 自定义光流扭曲算子，
    // 换装批误删自定义层实现 → 装载半态（ncnn 对缺层只告警不中止）→ 后续前向段错误=真机闪退。
    // 修法：注册官方正源 Warp 层（taoai_warp.cpp，2026-12-05 GPU 全量批：CPU+Vulkan 双前向齐备，
    // 三着色器随层编译，整网驻留 GPU——不再 VkMat↔Mat 混跑搬运，v30 真机三连崩根因即混跑路径）。
    _fi_net = new ncnn::Net();
    _fi_net->opt.num_threads = num_threads;
    _fi_net->opt.use_fp16_packed = true;
    _fi_net->opt.use_fp16_storage = true;
    _fi_net->opt.use_fp16_arithmetic = true;
    // 2026-12-05 闪退修复批冒烟实锤：局部池分配器在提取器析构时仍有产出未归还（FATAL ERROR
    // pool allocator destroyed too early）——改用网级池（随网存活，生命周期覆盖全部提取器用法）。
    _fi_net->opt.use_local_pool_allocator = false;
    // 2026-12-05 老板令「不要保守」：插帧网照超分网同口径走 GPU（设备有 Vulkan 就开），
    // Warp 层官方 Vulkan 前向兜住 GPU 路径；无 Vulkan 设备自动回 CPU 前向（官方同款）。
#if NCNN_VULKAN
    _fi_net->opt.use_vulkan_compute = _gpu;
    if (_gpu) _fi_net->set_vulkan_device(_gpu_index);
#endif
    _fi_net->register_custom_layer("ifrnet.Warp", Warp_layer_creator);
    if (_fi_net->load_param((dir + "/ifrnet.param").c_str())) goto fail;
    if (_fi_net->load_model((dir + "/ifrnet.bin").c_str())) goto fail;

    return true;
fail:
    dispose_nets();
    return false;
}

bool TaoAiKernel::inited() const { return _inited; }

// 整帧直进（老板 2026-12-04 21:34 令「根本不用切」）：全帧一次 extractor，不切块。
// 模型全卷积，任意尺寸直进；失败（GPU 显存不足等）由调用方回退切块，播放永不被挡。
int TaoAiKernel::sr_once_whole(ncnn::Net& net, const ncnn::Mat& in, ncnn::Mat* out_store)
{
    ncnn::Mat out;
    ncnn::Extractor ex = net.create_extractor();
    ex.input("data", in);
    if (ex.extract("output", out) != 0) return -1;
    if (out.w != in.w * 4 || out.h != in.h * 4) return -2; // 尺寸对不上=推理异常，不外溢
    if (out_store) *out_store = out;
    return 0;
}

// 修正口径超分：输入 0-255 → /255 归一化 → 推理 → ×255 反归一化（dump_i8fix.cpp 正源链路）
int TaoAiKernel::sr_once_norm2(ncnn::Net& net, const ncnn::Mat& in, int tile, ncnn::Mat* out_store)
{
    int w = in.w, h = in.h;
    ncnn::Mat acc(w * 4, h * 4, 3);
    for (int oy = 0; oy < h; oy += tile)
        for (int ox = 0; ox < w; ox += tile)
        {
            ncnn::Mat tile_mat;
            tile_mat.create(tile, tile, 3);
            for (int ch = 0; ch < 3; ch++)
                for (int y = 0; y < tile; y++)
                    for (int x = 0; x < tile; x++)
                    {
                        int sx = ox + x < w ? ox + x : w - 1;
                        int sy = oy + y < h ? oy + y : h - 1;
                        tile_mat.channel(ch)[(size_t)y * tile + x] = in.channel(ch)[(size_t)sy * w + sx] / 255.f; // 归一化
                    }
            ncnn::Extractor ex = net.create_extractor();
            ex.input("data", tile_mat);
            ncnn::Mat out;
            if (ex.extract("output", out) != 0) return -1;
            int tw = (ox + tile <= w) ? tile * 4 : (w - ox) * 4;
            int th = (oy + tile <= h) ? tile * 4 : (h - oy) * 4;
            for (int ch = 0; ch < 3; ch++)
                for (int y = 0; y < th; y++)
                {
                    float* dst = (float*)acc.data + (size_t)ch * acc.cstep + (size_t)(oy * 4 + y) * acc.w + ox * 4;
                    const float* src = (float*)out.data + (size_t)ch * out.cstep + (size_t)y * out.w;
                    for (int x = 0; x < tw; x++) dst[x] = src[x] * 255.f; // 反归一化
                }
        }
    if (out_store) *out_store = acc;
    return 0;
}

// Sd320 档输入缩样（2026-12-05 真机实锤：降档此前在内核是空操作，level 被丢弃 → 调速器降到 Sd320
// 成本一点不降，真机全尺寸切块一帧十几秒=出音不出画）。盒式缩样（面积均值）到 ≤320 宽等比，
// 输出=缩样×4（16:9 源=1280x720），切块数从几十块降到 2 块，真机 CPU 也进秒内。
ncnn::Mat TaoAiKernel::downscale_planar(const ncnn::Mat& in, int target_w)
{
    if (in.w <= target_w) return in; // 小源不缩（Sd320≈Full）
    int ow = target_w;
    int oh = (int)((float)in.h * target_w / in.w + 0.5f);
    if (oh < 1) oh = 1;
    ncnn::Mat out(ow, oh, 3);
    for (int ch = 0; ch < 3; ch++)
        for (int y = 0; y < oh; y++)
        {
            int sy0 = (int)((float)y * in.h / oh);
            int sy1 = (int)((float)(y + 1) * in.h / oh);
            if (sy1 <= sy0) sy1 = sy0 + 1;
            float* d = (float*)out.channel(ch) + (size_t)y * ow;
            for (int x = 0; x < ow; x++)
            {
                int sx0 = (int)((float)x * in.w / ow);
                int sx1 = (int)((float)(x + 1) * in.w / ow);
                if (sx1 <= sx0) sx1 = sx0 + 1;
                float acc = 0.f;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    const float* row = (const float*)in.channel(ch) + (size_t)sy * in.w;
                    for (int sx = sx0; sx < sx1; sx++) acc += row[sx];
                }
                d[x] = acc / ((sx1 - sx0) * (sy1 - sy0));
            }
        }
    return out;
}

bool TaoAiKernel::process_frame(const unsigned char* rgba, int stride, int src_w, int src_h,
                                unsigned char* out_rgba, int out_stride, int* out_w, int* out_h, Level level)
{
    std::lock_guard<std::mutex> lk(_mtx);
    return process_frame_unlocked(rgba, stride, src_w, src_h, out_rgba, out_stride, out_w, out_h, level);
}

bool TaoAiKernel::process_frame_unlocked(const unsigned char* rgba, int stride, int src_w, int src_h,
                                         unsigned char* out_rgba, int out_stride, int* out_w, int* out_h, Level level)
{
    if (!_inited || !rgba || !out_rgba || src_w < 1 || src_h < 1) return false;

    // RGBA → planar RGB（0-255 浮点）
    ncnn::Mat in(src_w, src_h, 3);
    for (int ch = 0; ch < 3; ch++)
        for (int y = 0; y < src_h; y++)
        {
            const unsigned char* row = rgba + (size_t)y * stride;
            float* dst = (float*)in.channel(ch) + (size_t)y * src_w;
            for (int x = 0; x < src_w; x++) dst[x] = (float)row[(size_t)x * 4 + ch];
        }

    ncnn::Mat out;
    // 2026-12-04 老板令修块状瑕疵：超分全档位统一 fp32（int8 画质低于无AI基线，见 init 注释）。
    // 2026-12-05 换装批定稿（老板拍板「切块推理」）：整帧直进退位——沙箱实测 720P 整帧爆内存（>3.5GB），
    // 与真机黑屏同根，物理性不可行；切块内存有界（tile=256），1080P 源不压源全分辨率。
    // 切块失败（显存不足等）留痕后返回 false，调用方直通引擎，播放永不被挡。
    // 2026-12-05 Sd320 落地（真机实锤降档空操作）：Sd320 档输入盒式缩样到 ≤320 宽再切块，
    // Full 档跟源全尺寸——降档从此真降成本，调速器降档立即见效。
    ncnn::Net* net = _sr_fp32_net;
    ncnn::Mat src;
    if (level == Level::Sd320)
        src = downscale_planar(in, 320);
    else
        src = in; // Full：源是多少就以多少输入（老板 2026-12-04 令）
    if (sr_once_norm2(*net, src, 256, &out) != 0)
    {
        _sr_fail_count++;
        if (_sr_fail_count == 1 || _sr_fail_count % 100 == 0)
            TAOAI_LOGE("SR tiled failed (count=%u) %dx%d gpu=%d", _sr_fail_count, src_w, src_h, (int)_gpu);
        return false;
    }

    *out_w = out.w; *out_h = out.h;
    _sr_fail_count = 0; // 真出帧清连续失败账（留痕口径：连续失败才升级告警）
    // planar RGB → RGBA（0-255 → 0-255，钳位）。行进按输出宽打包（out.w*4）：
    // Full 档 out.w*4 == out_stride（4× 源宽），与旧口径逐字节一致；Sd320 档输出小于源 4×，
    // 打包行是唯一与 C# GlTexImage2D(outW,outH) 顺序读一致的布局。
    for (int y = 0; y < out.h; y++)
    {
        unsigned char* row = out_rgba + (size_t)y * out.w * 4;
        for (int x = 0; x < out.w; x++)
        {
            for (int ch = 0; ch < 3; ch++)
            {
                float v = out.channel(ch)[(size_t)y * out.w + x];
                row[(size_t)x * 4 + ch] = (unsigned char)(v < 0.f ? 0 : v > 255.f ? 255 : v);
            }
            row[(size_t)x * 4 + 3] = 255;
        }
    }
    return true;
}

bool TaoAiKernel::interpolate(const unsigned char* rgba_a, int stride_a,
                              const unsigned char* rgba_b, int stride_b,
                              int w, int h, float t,
                              unsigned char* out_rgba, int out_stride)
{
    std::lock_guard<std::mutex> lk(_mtx);
    if (!_inited || !rgba_a || !rgba_b || !out_rgba || w < 1 || h < 1) return false;

    // 2026-12-05 闪退修复批：按官方 ifrnet-ncnn-vulkan process_cpu 正源逐条对齐（此前三处错口径，
    // 沙箱 ASan 实锤 Concat 写越界=真机闪退同根）：
    // ① 输入补边到 32 的倍数（模型 5 级降采样，非 32n 内部尺寸不齐→Concat 撑爆）；
    // ② 归一化 = /255 再 -0.5（模型输入域 [-0.5,0.5]，此前只除 255 → 画面发白）；
    // ③ 时间图分辨率 = 补边后宽高各 /16（此前错喂全分辨率，尺寸错 16 倍=越界元凶）；
    // ④ 输出裁边回 w×h，反归一化 = (v+0.5)*255+0.5。
    const int wp = (w + 31) / 32 * 32;
    const int hp = (h + 31) / 32 * 32;

    auto to_planar_pad = [&](const unsigned char* src, int stride, ncnn::Mat& dst) {
        dst.create(wp, hp, 3);
        for (int ch = 0; ch < 3; ch++)
            for (int y = 0; y < hp; y++)
            {
                float* d = (float*)dst.channel(ch) + (size_t)y * wp;
                if (y >= h) { for (int x = 0; x < wp; x++) d[x] = 0.f; continue; } // 补边区填 0（官方同款）
                const unsigned char* row = src + (size_t)y * stride;
                int x = 0;
                for (; x < w; x++) d[x] = (float)row[(size_t)x * 4 + ch] / 255.f - 0.5f; // 官方归一化口径
                for (; x < wp; x++) d[x] = 0.f; // 补边区填 0
            }
    };
    ncnn::Mat m0, m1;
    to_planar_pad(rgba_a, stride_a, m0);
    to_planar_pad(rgba_b, stride_b, m1);
    ncnn::Mat mt(wp / 16, hp / 16, 1); // 官方口径：时间图=补边尺寸各 /16
    mt.fill(t);

    ncnn::Extractor ex = _fi_net->create_extractor();
    ex.input("in0", m0); ex.input("in1", m1); ex.input("in2", mt);
    ncnn::Mat out;
    if (ex.extract("out0", out) != 0) return false;

    // 裁边 + 反归一化（官方口径：(v+0.5)*255+0.5）
    for (int y = 0; y < h; y++)
    {
        unsigned char* row = out_rgba + (size_t)y * out_stride;
        for (int x = 0; x < w; x++)
        {
            for (int ch = 0; ch < 3; ch++)
            {
                float v = (out.channel(ch)[(size_t)y * wp + x] + 0.5f) * 255.f + 0.5f;
                row[(size_t)x * 4 + ch] = (unsigned char)(v < 0.f ? 0 : v > 255.f ? 255 : v);
            }
            row[(size_t)x * 4 + 3] = 255;
        }
    }
    return true;
}

bool TaoAiKernel::apply_level(Level level)
{
    std::lock_guard<std::mutex> lk(_mtx);
    if (!_inited) return false;
    _level = level; // 记账（超分全档 fp32 后暂不参与选网；保留账目供恢复分档或诊断读数）
    return true;
}

void TaoAiKernel::dispose_nets()
{
    if (_sr_fp32_net) { delete _sr_fp32_net; _sr_fp32_net = nullptr; }
    if (_fi_net) { delete _fi_net; _fi_net = nullptr; }
}

void TaoAiKernel::dispose()
{
    std::lock_guard<std::mutex> lk(_mtx);
    dispose_nets();
    _inited = false;
}

} // namespace taoai
