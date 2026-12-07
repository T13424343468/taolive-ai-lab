// TaoAiKernel C ABI 封装（Win 端 P/Invoke 接缝，2026-12-04 老板令「去找」Win 原生件批）：
// 语义与 taoai_kernel.h 的 TaoAiKernel 一一对应；JNI 桥（安卓）与 C ABI（Win）各自包同一内核类。
// 约定：句柄非空；返回 int 1=成功 0=失败（与 JNI boolean 口径一致）。
// level 映射：0=Full 1=Npu2x 2=Sd320 3=Off（对齐 AuraAiGovernor.RunLevel 枚举序）。
#ifndef TAOAI_C_API_H
#define TAOAI_C_API_H

#ifdef _WIN32
  #ifdef TAOAI_BUILD_DLL
    #define TAOAI_API __declspec(dllexport)
  #else
    #define TAOAI_API __declspec(dllimport)
  #endif
#else
  #define TAOAI_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

TAOAI_API void* taoai_create(void);
TAOAI_API int   taoai_init(void* kernel, const char* asset_dir, int num_threads);
TAOAI_API int   taoai_inited(void* kernel);
TAOAI_API int   taoai_is_gpu(void* kernel); // GPU 推理在班否（老板 2026-12-04 丙令：CPU 回退机调用方降输入档）
TAOAI_API int   taoai_process_frame(void* kernel,
                                    const unsigned char* rgba, int stride, int src_w, int src_h,
                                    unsigned char* out_rgba, int out_stride, int* out_w, int* out_h,
                                    int level);
TAOAI_API int   taoai_interpolate(void* kernel,
                                  const unsigned char* rgba_a, int stride_a,
                                  const unsigned char* rgba_b, int stride_b,
                                  int w, int h, float t,
                                  unsigned char* out_rgba, int out_stride);
TAOAI_API int   taoai_apply_level(void* kernel, int level);
TAOAI_API void  taoai_dispose(void* kernel);

// 步进标记镜像口（2026-12-05 老板令「播放内核从进水到出画每一步都输出日志」）：
// 托管渲染线程把最近一步镜像进内核 taoai_step_buf，原生崩溃转储 last_step 即含托管步进，
// 崩在托管调内核的哪一步一发可见。s 为 NUL 结尾字符串；s=NULL 为无操作。
TAOAI_API void  taoai_mark_step_c(const char* s);

#ifdef __cplusplus
}
#endif

#endif // TAOAI_C_API_H
