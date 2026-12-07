// IFRNet 自定义 Warp 层（官方 ifrnet-ncnn-vulkan warp.cpp/ifrnet_ops.h 正源移植，2026-12-05 GPU 全量批）
// 2026-12-05 老板令「不要保守」：CPU 直算版退位，整层按官方正源补齐 Vulkan 前向——
// 着色器三件（pack1/pack4/pack8）随层编译（ncnn 运行时 compile_spirv_module，与官方同路），
// 插帧网整网驻留 GPU，不再 VkMat↔Mat 混跑搬运（v30 真机三连崩根因即混跑路径）。
// 语义：bottom[0]=光流(2通道)，bottom[1]=图像(C通道)；输出=按光流反向双线性采样图像。
// x86 冒烟（VULKAN=OFF）只编 CPU 前向，Vulkan 段按 NCNN_VULKAN 守卫（对齐 ncnn 自家 layer.h 口径）。
#ifndef TAOAI_WARP_H
#define TAOAI_WARP_H

#include "layer.h"
#include "pipeline.h"

class Warp : public ncnn::Layer
{
public:
    Warp();
#if NCNN_VULKAN
    virtual int create_pipeline(const ncnn::Option& opt);
    virtual int destroy_pipeline(const ncnn::Option& opt);
#endif
    virtual int forward(const std::vector<ncnn::Mat>& bottom_blobs,
                        std::vector<ncnn::Mat>& top_blobs,
                        const ncnn::Option& opt) const;
#if NCNN_VULKAN
    virtual int forward(const std::vector<ncnn::VkMat>& bottom_blobs,
                        std::vector<ncnn::VkMat>& top_blobs,
                        ncnn::VkCompute& cmd,
                        const ncnn::Option& opt) const;

private:
    ncnn::Pipeline* pipeline_warp;
    ncnn::Pipeline* pipeline_warp_pack4;
    ncnn::Pipeline* pipeline_warp_pack8;
#endif
};

// 层工厂（内核 load_nets 注册用；签名对齐 ncnn layer_creator_func）
::ncnn::Layer* Warp_layer_creator(void* userdata);

#endif // TAOAI_WARP_H
