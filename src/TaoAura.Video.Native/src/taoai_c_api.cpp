// TaoAiKernel C ABI 实现（Win 端 P/Invoke 接缝）：薄封装，不持状态、不加锁（内核类内部已有互斥）。
#include "taoai_c_api.h"

#include "taoai_kernel.h"

static taoai::TaoAiKernel::Level to_level(int level)
{
    switch (level)
    {
        case 0: return taoai::TaoAiKernel::Level::Full;
        case 2: return taoai::TaoAiKernel::Level::Off;
        default: return taoai::TaoAiKernel::Level::Sd320;
    }
}

void* taoai_create(void)
{
    return new (std::nothrow) taoai::TaoAiKernel();
}

int taoai_init(void* kernel, const char* asset_dir, int num_threads)
{
    if (!kernel) return 0;
    return static_cast<taoai::TaoAiKernel*>(kernel)->init(asset_dir, num_threads) ? 1 : 0;
}

int taoai_inited(void* kernel)
{
    if (!kernel) return 0;
    return static_cast<taoai::TaoAiKernel*>(kernel)->inited() ? 1 : 0;
}

int taoai_is_gpu(void* kernel)
{
    if (!kernel) return 0;
    return static_cast<taoai::TaoAiKernel*>(kernel)->is_gpu() ? 1 : 0;
}

int taoai_process_frame(void* kernel,
                        const unsigned char* rgba, int stride, int src_w, int src_h,
                        unsigned char* out_rgba, int out_stride, int* out_w, int* out_h,
                        int level)
{
    if (!kernel) return 0;
    int w = 0, h = 0;
    bool ok = static_cast<taoai::TaoAiKernel*>(kernel)->process_frame(
        rgba, stride, src_w, src_h, out_rgba, out_stride, &w, &h, to_level(level));
    if (out_w) *out_w = w;
    if (out_h) *out_h = h;
    return ok ? 1 : 0;
}

int taoai_interpolate(void* kernel,
                      const unsigned char* rgba_a, int stride_a,
                      const unsigned char* rgba_b, int stride_b,
                      int w, int h, float t,
                      unsigned char* out_rgba, int out_stride)
{
    if (!kernel) return 0;
    return static_cast<taoai::TaoAiKernel*>(kernel)->interpolate(
        rgba_a, stride_a, rgba_b, stride_b, w, h, t, out_rgba, out_stride) ? 1 : 0;
}

int taoai_apply_level(void* kernel, int level)
{
    if (!kernel) return 0;
    return static_cast<taoai::TaoAiKernel*>(kernel)->apply_level(to_level(level)) ? 1 : 0;
}

void taoai_dispose(void* kernel)
{
    if (!kernel) return;
    delete static_cast<taoai::TaoAiKernel*>(kernel);
}
