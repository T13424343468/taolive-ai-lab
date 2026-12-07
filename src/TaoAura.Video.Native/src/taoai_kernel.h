// TaoAura AI 原生内核 C 接口（供 JNI 桥与沙箱冒烟共用）
// 语义对齐 C# AuraAiEnhancer.INativeAiKernel（ProcessFrame/ApplyLevel/Dispose）
#ifndef TAOAI_KERNEL_H
#define TAOAI_KERNEL_H

#include <mutex>

#include "net.h"
#include "taoai_qnn.h"

namespace taoai {

// 步进标记（2026-12-05 老板令「每一步都输出日志+单独异常处理」）：内核每走一步更新，
// 崩溃自捕获（taoai_jni.cpp 信号处理器）落盘时带上——真机崩溃文件直接写明崩在哪一步。
// 单缓冲无锁写（崩溃转储只读，撕裂可接受；精确归因以 PC 回溯为准）。
extern char taoai_step_buf[160];
void taoai_mark_step(const char* fmt, ...) __attribute__((format(printf, 1, 2)));

class TaoAiKernel
{
public:
    // 运行口径（对齐 AuraAiGovernor.RunLevel 枚举序，JNI/C API 按序号透传）
    // Npu2x=第二档（老板 2026-12-05 令「2x 档=换装 SPAN 2x 模型上下文」）：NPU 2x 超分，输出=源×2；
    // NPU 不在班时本档回落 Sd320 行为（ncnn 缩样 4x），不空转。
    enum class Level { Full, Npu2x, Sd320, Off };

    TaoAiKernel();
    ~TaoAiKernel();

    /// <summary>装载模型资产（asset_dir 含 ifrnet 插帧网 + 超分网）；成功后 inited()=true。</summary>
    bool init(const char* asset_dir, int num_threads);
    bool inited() const;

    /// <summary>GPU 推理在班否（老板 2026-12-04 丙令数据源）：init 自检失败回 CPU 后=false，调用方据此降输入档。</summary>
    bool is_gpu() const { return _gpu; }

    /// <summary>NPU(Hexagon) 在班否（2026-12-05 老板令 NPU 必选项）：QNN 上下文装载成功=true；诊断页读数用。</summary>
    bool is_npu() const { return _npu; }

    /// <summary>超分一帧：RGBA 输入（0-255），修正口径归一化链路；输出 4× RGBA。失败返回 false（不吞帧，调用方直通引擎）。
    /// 2026-12-05 老板令「源尺寸输入」：输入恒跟源真实分辨率，内核不再缩样/裁剪；
    /// 输出封顶（cap_w/cap_h>0 时生效）：输出等比钳在封顶盒内（输出端内存保护账，输入不动）。</summary>
    bool process_frame(const unsigned char* rgba, int stride, int src_w, int src_h,
                       unsigned char* out_rgba, int out_stride, int* out_w, int* out_h, Level level,
                       int cap_w = 0, int cap_h = 0);

    /// <summary>IFRNet 插帧：两帧 [0,1] 归一化输入，t∈[0,1]，输出中间帧 RGBA。</summary>
    bool interpolate(const unsigned char* rgba_a, int stride_a,
                     const unsigned char* rgba_b, int stride_b,
                     int w, int h, float t,
                     unsigned char* out_rgba, int out_stride);

    /// <summary>切换运行口径（记账；2026-12-04 起超分全档 fp32，档位暂不参与选网，保留供恢复分档与诊断）。</summary>
    bool apply_level(Level level);

    void dispose();

private:
    int sr_once_whole(ncnn::Net& net, const ncnn::Mat& in, ncnn::Mat* out_store);
    int sr_once_norm2(ncnn::Net& net, const ncnn::Mat& in, int tile, ncnn::Mat* out_store);
    ncnn::Mat downscale_planar(const ncnn::Mat& in, int target_w); // 盒式缩样（面积均值，≤target_w 宽等比；现用于输出封顶）
    bool load_nets(const std::string& dir, int num_threads); // 网络装载（GPU 自检失败回 CPU 重装复用）
    bool process_frame_unlocked(const unsigned char* rgba, int stride, int src_w, int src_h,
                                unsigned char* out_rgba, int out_stride, int* out_w, int* out_h, Level level,
                                int cap_w, int cap_h);
    void dispose_nets();

    ncnn::Net* _sr_fp32_net = nullptr; // fp32 通用款（全档位超分正选；SPAN 2x 就位后退位）
    ncnn::Net* _fi_net = nullptr;      // IFRNet 插帧（2026-12-05 老板令换装，RIFE 退位）
    TaoAiQnn _qnn;                     // NPU(Hexagon) 后端（2026-12-05 老板令必选项；不可用自动回落 ncnn）
    bool _npu = false;                 // NPU 在班旗（init 时 QNN 装载成功置位）
    Level _level = Level::Full;        // 初始档对齐 AuraAiGovernor（Full），此前 Sd320 与 C# 初始档不一致
    int _threads = 2;
    bool _inited = false;
    bool _gpu = false;                 // GPU 全开（老板 2026-12-04 令「根据设备能力有就都开」）：设备有 Vulkan 就开
    int _gpu_index = -1;               // Vulkan 设备索引（init 时探测，无 GPU 保持 -1 走 CPU）
    unsigned _sr_fail_count = 0;       // 超分连续失败账（老板 18:44 令「失败必留痕」：首失败+每 100 次落日志）
    unsigned _sr_whole_fail = 0;       // 整帧直进失败账（失败回退切块，回退也留痕）
    std::string _asset_dir;
    mutable std::mutex _mtx;
};

} // namespace taoai

#endif // TAOAI_KERNEL_H
