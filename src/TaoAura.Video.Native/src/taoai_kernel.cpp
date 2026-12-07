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
#include <cstdio>
#include <cstdarg>
#include <string>
#include <vector>

#ifdef __ANDROID__
#include <dlfcn.h> // dladdr 自定位 libtaoai.so 目录（QNN 运行库同目录）
#endif
#include <sys/prctl.h> // 线程名（步进标记前缀；x86 冒烟同为 Linux 亦可）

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

// —— 步进标记（2026-12-05 老板令「每一步都输出日志+单独异常处理」）——
// 内核每走一步刷新；崩溃自捕获落盘时带上，真机崩溃文件直接写明崩在哪一步。
// 全平台定义（安卓/沙箱冒烟共用）；崩溃转储只读，撕裂可接受，精确归因以 PC 回溯为准。
// 定义在 namespace taoai 内（与 taoai_kernel.h 声明同空间，jni/audio/c_api 按限定名引用）。

namespace taoai {

char taoai_step_buf[160] = "boot";
void taoai_mark_step(const char* fmt, ...)
{
    // 线程名前缀（2026-12-05 一次性埋点令）：音视频两线程共用单槽，槽里带线程名防互踩误读
    static thread_local char tname[16] = {0};
    if (!tname[0]) prctl(PR_GET_NAME, tname);
    int n = snprintf(taoai_step_buf, sizeof(taoai_step_buf), "%s|", tname);
    if (n < 0 || n >= (int)sizeof(taoai_step_buf)) return;
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(taoai_step_buf + n, sizeof(taoai_step_buf) - (size_t)n, fmt, ap);
    va_end(ap);
}

// dladdr 锚点（成员函数指针不可转 void*，用库内自由函数定位 libtaoai.so 路径）
static void taoai_anchor() {}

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
    // 2026-12-05 12:3x 全 CPU 止血令：v37 插帧回 CPU 后真机仍崩（老板实锤装的就是 v37），
    // 且 12:34:47 那次崩在超分首帧内核调用内（插帧未跑）——崩点漂移，共同因素只剩 Vulkan。
    // 本批 Vulkan 整个不碰（探测直接置 false），超分走 ncnn CPU/NPU(QNN)；Vulkan 修复另立挂账。
#if NCNN_VULKAN
    if (false) // 止血：禁用 Vulkan 探测，全 CPU/NPU 运行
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

    // NPU(Hexagon) 通路（2026-12-05 老板令必选项）：QNN 量化上下文随包（span2x_qnn.ctx），
    // 运行库随包（libQnnHtp*.so 与 libtaoai.so 同目录，dladdr 自定位）。装载失败回落 ncnn 不劣化。
#ifdef __ANDROID__
    {
        Dl_info info{};
        if (dladdr((void*)&taoai_anchor, &info) && info.dli_fname)
        {
            std::string lib_dir = info.dli_fname;
            auto slash = lib_dir.rfind('/');
            if (slash != std::string::npos) lib_dir = lib_dir.substr(0, slash + 1);
            std::string ctx = _asset_dir + "/span2x_qnn.ctx";
            if (_qnn.init(lib_dir.c_str(), ctx.c_str()))
            {
                // 直接置位（2026-12-05 全接线批）：Npu2x 档已接线（process_frame_unlocked 按真实倍率
                // 出 2x 输出），上下文倍率不符时 Npu2x 档运行时落回 Sd320 行为，不再 init 期卡门禁
                // （旧 ratio==4 门禁致 NPU 从未真正生效，真机日志无 NPU 行同根）。
                _npu = true;
                TAOAI_LOGI("NPU(Hexagon) ready, SR ratio %dx (Npu2x 档走 NPU，倍率不符自动落 Sd320)", _qnn.out_ratio());
            }
            else
            {
                TAOAI_LOGI("NPU unavailable, fallback to ncnn (%s)", _qnn.last_error().c_str());
            }
        }
    }
#endif

    // GPU 自检（18:44 令欠账收口）：小帧真跑一遍超分链路，GPU 推理失败即回 CPU 重装，绝不让 AI 带崩播放
    if (_gpu)
    {
        const int tw = 64, th = 64;
        std::vector<unsigned char> test_in((size_t)tw * th * 4, 128);
        std::vector<unsigned char> test_out((size_t)tw * th * 4 * 16, 0);
        int ow = 0, oh = 0;
        bool ok = process_frame_unlocked(test_in.data(), tw * 4, tw, th, test_out.data(),
                                         (tw * 4) * 4, &ow, &oh, Level::Full, 0, 0);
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
    // 2026-12-05 老板令「不要保守」曾令插帧网照超分网同口径走 GPU——真机实锤该口径即崩：
    // vc28 两轮真机日志（12:01:42–12:01:56、12:02:01–12:02:08）均崩在首次 BlendFrames/内核
    // Interpolate 调用（换票后新画面=首次插帧），超分 GPU 前向正常；CPU 路径 ASAN 全绿
    // （x86 冒烟 interpolate ok 320x180 + SMOKE_PASS）。根因=IFRNet 在 Adreno 750 上首次
    // Vulkan 前向即崩，GPU 修复另立挂账。本批止血：插帧网强制回 CPU，超分网保持 GPU 不动；
    // CPU 插帧若慢由调速器爆帧快关兜底（AuraAiEnhancer.TryInterpolate 关轨+周期探测回升）。
#if NCNN_VULKAN
    _fi_net->opt.use_vulkan_compute = false; // 2026-12-05 止血令：插帧网回 CPU，GPU 修复挂账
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

// RGBA 盒式缩样（面积均值，2026-12-05 输出封顶用：NPU 路 2× 输出钳到封顶盒）
static void downscale_rgba(const unsigned char* src, int sw, int sh, unsigned char* dst, int dw, int dh)
{
    for (int y = 0; y < dh; y++)
    {
        int sy0 = (int)((float)y * sh / dh);
        int sy1 = (int)((float)(y + 1) * sh / dh);
        if (sy1 <= sy0) sy1 = sy0 + 1;
        unsigned char* d = dst + (size_t)y * dw * 4;
        for (int x = 0; x < dw; x++)
        {
            int sx0 = (int)((float)x * sw / dw);
            int sx1 = (int)((float)(x + 1) * sw / dw);
            if (sx1 <= sx0) sx1 = sx0 + 1;
            int acc[3] = {0, 0, 0};
            for (int sy = sy0; sy < sy1; sy++)
            {
                const unsigned char* row = src + (size_t)sy * sw * 4;
                for (int sx = sx0; sx < sx1; sx++)
                {
                    acc[0] += row[(size_t)sx * 4];
                    acc[1] += row[(size_t)sx * 4 + 1];
                    acc[2] += row[(size_t)sx * 4 + 2];
                }
            }
            int n = (sx1 - sx0) * (sy1 - sy0);
            d[(size_t)x * 4 + 0] = (unsigned char)(acc[0] / n);
            d[(size_t)x * 4 + 1] = (unsigned char)(acc[1] / n);
            d[(size_t)x * 4 + 2] = (unsigned char)(acc[2] / n);
            d[(size_t)x * 4 + 3] = 255;
        }
    }
}

bool TaoAiKernel::process_frame(const unsigned char* rgba, int stride, int src_w, int src_h,
                                unsigned char* out_rgba, int out_stride, int* out_w, int* out_h, Level level,
                                int cap_w, int cap_h)
{
    std::lock_guard<std::mutex> lk(_mtx);
    taoai_mark_step("sr.enter w=%d h=%d lvl=%d npu=%d gpu=%d", src_w, src_h, (int)level, (int)_npu, (int)_gpu);
    return process_frame_unlocked(rgba, stride, src_w, src_h, out_rgba, out_stride, out_w, out_h, level, cap_w, cap_h);
}

bool TaoAiKernel::process_frame_unlocked(const unsigned char* rgba, int stride, int src_w, int src_h,
                                         unsigned char* out_rgba, int out_stride, int* out_w, int* out_h, Level level,
                                         int cap_w, int cap_h)
{
    if (!_inited || !rgba || !out_rgba || src_w < 1 || src_h < 1) return false;

    // NPU(Hexagon) 路（2026-12-05 全接线批）：仅 Npu2x 档走 QNN——tile 256 输入 → 上下文真实倍率输出
    // （span2x 上下文=2x：ow=src_w*2 / oh=src_h*2），行打包按 ow*4（与 Sd320 档 ncnn 路同模式，
    // 与 C# GlTexImage2D(outW,outH) 顺序读一致）。总字节=源×16 < 4x 输出缓冲（srcW*srcH*64），无越界。
    // NPU 不在班或上下文倍率≠2：Npu2x 落回 Sd320 行为（level 改写后继续走 ncnn），不空转不吞帧。
    // Full/Sd320 恒走 ncnn 4x（管线 4x 口径）。
    if (_npu && level == Level::Npu2x)
    {
        if (_qnn.out_ratio() == 2)
        {
            const int T = 256; // 上下文固定输入边长
            int ow = src_w * 2, oh = src_h * 2;
            std::vector<unsigned char> npu_out((size_t)ow * oh * 4);
            std::vector<unsigned char> tile_in((size_t)T * T * 4, 255);
            std::vector<unsigned char> tile_out((size_t)T * 2 * T * 2 * 4); // 2x 输出 tile
            bool npu_ok = true;
            for (int ty = 0; npu_ok && ty < src_h; ty += T)
                for (int tx = 0; npu_ok && tx < src_w; tx += T)
                {
                    taoai_mark_step("qnn.sr.tile tx=%d ty=%d", tx, ty);
                    int tw = tx + T <= src_w ? T : src_w - tx;
                    int th = ty + T <= src_h ? T : src_h - ty;
                    for (int y = 0; y < T; y++)
                    {
                        int sy = ty + y < src_h ? ty + y : src_h - 1;
                        const unsigned char* srow = rgba + (size_t)sy * stride;
                        for (int x = 0; x < T; x++)
                        {
                            int sx = tx + x < src_w ? tx + x : src_w - 1;
                            memcpy(&tile_in[((size_t)y * T + x) * 4], srow + (size_t)sx * 4, 4);
                        }
                    }
                    if (!_qnn.super_resolution(tile_in.data(), T, T, tile_out.data(), T * 2, T * 2))
                    { npu_ok = false; break; }
                    // 行打包：输出 tile 行宽=T*2 像素，按 ow*4 目标行距落位（边缘块只取有效区）
                    for (int y = 0; y < th * 2; y++)
                        memcpy(npu_out.data() + ((size_t)(ty * 2 + y) * ow + (size_t)tx * 2) * 4,
                               tile_out.data() + (size_t)y * T * 2 * 4, (size_t)tw * 2 * 4);
                }
            if (npu_ok)
            {
                _sr_fail_count = 0;
                // 输出封顶（老板 12-05 令「分辨率=最大+0.5K，源等比」；输入跟源不裁剪，封顶只在输出端成立）
                int tw = ow, th = oh;
                if (cap_w > 0 && cap_h > 0 && (ow > cap_w || oh > cap_h))
                {
                    double s = std::min((double)cap_w / ow, (double)cap_h / oh);
                    tw = std::max(1, (int)lround(ow * s));
                    th = std::max(1, (int)lround(oh * s));
                }
                *out_w = tw; *out_h = th;
                if (tw == ow && th == oh)
                {
                    for (int y = 0; y < oh; y++)
                        memcpy(out_rgba + (size_t)y * ow * 4, npu_out.data() + (size_t)y * ow * 4, (size_t)ow * 4);
                }
                else
                {
                    taoai_mark_step("sr.cap ow=%d oh=%d tw=%d th=%d", ow, oh, tw, th);
                    downscale_rgba(npu_out.data(), ow, oh, out_rgba, tw, th);
                }
                return true;
            }
            // NPU 执行失败：留痕一次，本帧回落 ncnn（不摘 NPU，下一帧重试；连续失败由调速器管）
            TAOAI_LOGE("NPU SR failed once, fallback to ncnn this frame (%s)", _qnn.last_error().c_str());
        }
        else
        {
            // 上下文倍率与 2x 档不符：Npu2x 落回 Sd320 行为（ncnn 缩样 4x），留痕一次
            TAOAI_LOGI("NPU 上下文倍率 %dx 与 Npu2x 档不符，本档落回 Sd320（ncnn）", _qnn.out_ratio());
            level = Level::Sd320;
        }
    }

    // RGBA → planar RGB（0-255 浮点）
    taoai_mark_step("sr.planar w=%d h=%d", src_w, src_h);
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
    // 2026-12-05 老板令「源尺寸输入 不要裁剪输入」：Sd320 输入缩样撤销——全档位输入恒跟源真实分辨率，
    // 降档不再以牺牲输入画质换速度（弱设备成本另寻手段，不动输入）。
    ncnn::Net* net = _sr_fp32_net;
    const ncnn::Mat& src = in; // 源是多少就以多少输入（老板令，全档位一致）
    taoai_mark_step("sr.tile w=%d h=%d gpu=%d", src.w, src.h, (int)_gpu);
    if (sr_once_norm2(*net, src, 256, &out) != 0)
    {
        _sr_fail_count++;
        if (_sr_fail_count == 1 || _sr_fail_count % 100 == 0)
            TAOAI_LOGE("SR tiled failed (count=%u) %dx%d gpu=%d", _sr_fail_count, src_w, src_h, (int)_gpu);
        return false;
    }

    // 输出封顶（老板 12-05 令「分辨率=最大+0.5K，源等比」；输入跟源，封顶只在输出端成立）
    if (cap_w > 0 && cap_h > 0 && (out.w > cap_w || out.h > cap_h))
    {
        double s = std::min((double)cap_w / out.w, (double)cap_h / out.h);
        int tw = std::max(1, (int)lround(out.w * s));
        taoai_mark_step("sr.cap ow=%d oh=%d tw=%d", out.w, out.h, tw);
        out = downscale_planar(out, tw); // 等比盒式缩样（th 由函数按比例算出）
    }

    *out_w = out.w; *out_h = out.h;
    _sr_fail_count = 0; // 真出帧清连续失败账（留痕口径：连续失败才升级告警）
    taoai_mark_step("sr.pack.begin ow=%d oh=%d", out.w, out.h);
    // planar RGB → RGBA（0-255 → 0-255，钳位）。行进按输出宽打包（out.w*4）：
    // 打包行是唯一与 C# GlTexImage2D(outW,outH) 顺序读一致的布局（输出封顶后 out.w<4×源宽同理）。
    for (int y = 0; y < out.h; y++)
    {
        if ((y & 127) == 0) taoai_mark_step("sr.pack.row y=%d oh=%d", y, out.h); // 行级步进（增强诊断令）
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
    taoai_mark_step("sr.pack.done ow=%d oh=%d", out.w, out.h);
    return true;
}

bool TaoAiKernel::interpolate(const unsigned char* rgba_a, int stride_a,
                              const unsigned char* rgba_b, int stride_b,
                              int w, int h, float t,
                              unsigned char* out_rgba, int out_stride)
{
    std::lock_guard<std::mutex> lk(_mtx);
    taoai_mark_step("fi.enter w=%d h=%d t=%.3f gpu=%d", w, h, t, (int)_gpu);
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
    taoai_mark_step("fi.extract wp=%d hp=%d", wp, hp);

    ncnn::Extractor ex = _fi_net->create_extractor();
    ex.input("in0", m0); ex.input("in1", m1); ex.input("in2", mt);
    ncnn::Mat out;
    if (ex.extract("out0", out) != 0) return false;
    taoai_mark_step("fi.pack ow=%d oh=%d", out.w, out.h);

    // 裁边 + 反归一化（官方口径：(v+0.5)*255+0.5）
    taoai_mark_step("fi.pack.begin ow=%d oh=%d", out.w, out.h);
    for (int y = 0; y < h; y++)
    {
        if ((y & 127) == 0) taoai_mark_step("fi.pack.row y=%d oh=%d", y, h); // 行级步进（增强诊断令）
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
    taoai_mark_step("fi.pack.done w=%d h=%d", w, h);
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
    _qnn.dispose(); // NPU 通路随内核释放（2026-12-05 老板令 NPU 必选项）
    _npu = false;
    _inited = false;
}

} // namespace taoai
