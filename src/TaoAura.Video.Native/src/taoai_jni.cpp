// JNI 桥（安卓侧）：C# AuraAiEnhancer.INativeAiKernel ↔ taoai::TaoAiKernel
// 语义对齐：ProcessFrame（超分）/ Interpolate（RIFE 插帧）/ ApplyLevel（切档）/ Dispose（释放）
// 能力独立（老板 2026-12-04 令「所有能力独立」）：超分与插帧各自独立导出、独立记账、独立升降档，
// 一项挂了只关那项，另一项照跑。线程约束：单实例串行（内核内部有锁，但调用方应避免并发喂帧）。
#include <jni.h>
#include <android/log.h>
#include <atomic>
#include <string>
#include "taoai_kernel.h"

// 崩溃自记录（2026-12-05 真机三连崩定位令）：原生崩溃（SIGSEGV/SIGABRT）时把回溯地址与
// libtaoai.so 映射行写到应用 files 目录，下次启动 C# 侧读出打进会话日志随老板日志带回——
// 沙箱无 GPU 无 arm64，真机堆栈是插帧混跑问题的唯一精确定位手段。
#include <unwind.h> // API<33 无 backtrace(3)（NDK 声明 __INTRODUCED_IN(33)），_Unwind_Backtrace 全级别可用
#include <dlfcn.h>
#include <signal.h>
#include <fcntl.h>
#include <unistd.h>
#include <cstring>

#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, "TaoAI", __VA_ARGS__)

static taoai::TaoAiKernel* g_kernel = nullptr;
// 档位账（2026-12-04 修：此前 nativeProcessFrame 硬编码 Sd320，C# 侧 ProcessFrame 无档位参数，
// 升降档在安卓端完全失效）。nativeApplyLevel 记账，process_frame 取账透传；初始 Full 对齐 Governor。
static std::atomic<int> g_level{static_cast<int>(taoai::TaoAiKernel::Level::Full)};
static std::string g_crashDir; // 崩溃日志落盘目录（assetDir 父目录=应用 files）

// 回溯写盘（信号处理器内尽量少分配：fd/count 走文件级静态，行缓冲栈上）
static int g_unw_fd = -1;
static int g_unw_count = 0;
static _Unwind_Reason_Code taoai_unw_cb(struct _Unwind_Context* ctx, void* /*arg*/)
{
    if (g_unw_count >= 32) return _URC_END_OF_STACK;
    uintptr_t ip = _Unwind_GetIP(ctx);
    char line[64];
    int l2 = snprintf(line, sizeof(line), "#%02d pc %p\n", g_unw_count, (void*)ip);
    if (l2 > 0) { ssize_t w = write(g_unw_fd, line, (size_t)l2); (void)w; }
    g_unw_count++;
    return _URC_NO_REASON;
}

static void taoai_crash_handler(int sig)
{
    if (g_crashDir.empty()) { signal(sig, SIG_DFL); raise(sig); return; }
    int fd = open((g_crashDir + "/taoai_crash.txt").c_str(), O_CREAT | O_WRONLY | O_APPEND, 0644);
    if (fd >= 0)
    {
        char head[96];
        int len = snprintf(head, sizeof(head), "\n---- taoai signal %d ----\n", sig);
        if (len > 0) { ssize_t w = write(fd, head, (size_t)len); (void)w; }
        // _Unwind_Backtrace 取 pc 链（全 API 级别可用，信号处理器内可跑）
        g_unw_fd = fd;
        g_unw_count = 0;
        _Unwind_Backtrace(taoai_unw_cb, nullptr);
        // 记 so 映射行（addr2line 解析用）：只取 libtaoai.so 与 libncnn 相关行
        int mf = open("/proc/self/maps", O_RDONLY);
        if (mf >= 0)
        {
            char buf[512];
            ssize_t r;
            while ((r = read(mf, buf, sizeof(buf) - 1)) > 0)
            {
                buf[r] = '\0';
                if (strstr(buf, "libtaoai.so") || strstr(buf, "libncnn"))
                {
                    ssize_t w = write(fd, buf, (size_t)r); (void)w;
                }
            }
            close(mf);
        }
        close(fd);
    }
    signal(sig, SIG_DFL);
    raise(sig); // 落盘后交还系统默认处理（系统崩溃记录照常保留）
}

extern "C" JNIEXPORT jboolean JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeInit(JNIEnv* env, jclass, jstring assetDir, jint numThreads)
{
    if (g_kernel) return JNI_TRUE; // 幂等
    const char* dir = env->GetStringUTFChars(assetDir, nullptr);
    // 崩溃自记录：assetDir=files/taoai_models，父目录=应用 files；信号 handler 只装一次
    {
        std::string d(dir);
        std::string::size_type slash = d.rfind('/');
        g_crashDir = (slash == std::string::npos) ? d : d.substr(0, slash);
        signal(SIGSEGV, taoai_crash_handler);
        signal(SIGABRT, taoai_crash_handler);
    }
    g_kernel = new taoai::TaoAiKernel();
    bool ok = g_kernel->init(dir, numThreads > 0 ? numThreads : 2);
    env->ReleaseStringUTFChars(assetDir, dir);
    if (!ok) { delete g_kernel; g_kernel = nullptr; return JNI_FALSE; }
    LOGI("TaoAI kernel init ok");
    return JNI_TRUE;
}

extern "C" JNIEXPORT jboolean JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeProcessFrame(JNIEnv* env, jclass,
    jobject inputBuf, jint srcW, jint srcH, jobject outputBuf, jint outBytes, jintArray outDims)
{
    if (!g_kernel || !g_kernel->inited()) return JNI_FALSE;
    if (srcW < 1 || srcH < 1) return JNI_FALSE;
    auto* in = static_cast<unsigned char*>(env->GetDirectBufferAddress(inputBuf));
    auto* out = static_cast<unsigned char*>(env->GetDirectBufferAddress(outputBuf));
    if (!in || !out) return JNI_FALSE;
    // 输出缓冲越界校验：内核实写 srcW*16 字节/行 × srcH*4 行 = srcW*srcH*64 字节（4× RGBA）
    if (outBytes < srcW * srcH * 64) return JNI_FALSE;
    jint dims[2] = {srcW, srcH};
    // 超分 4×：输出缓冲按 4× 预算；stride=宽×4（RGBA）；档位取 apply_level 记账值
    bool ok = g_kernel->process_frame(in, srcW * 4, srcW, srcH,
                                      out, (srcW * 4) * 4, &dims[0], &dims[1],
                                      static_cast<taoai::TaoAiKernel::Level>(g_level.load()));
    if (ok && outDims) env->SetIntArrayRegion(outDims, 0, 2, dims);
    return ok ? JNI_TRUE : JNI_FALSE;
}

// RIFE 插帧：两帧 RGBA（0-255，内核内部归一化），t∈[0,1]，输出中间帧 RGBA（同尺寸）。
// 输出缓冲越界校验：w*h*4 字节（RGBA，同尺寸无放大）。
extern "C" JNIEXPORT jboolean JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeInterpolate(JNIEnv* env, jclass,
    jobject bufA, jobject bufB, jint w, jint h, jfloat t, jobject outBuf, jint outBytes)
{
    if (!g_kernel || !g_kernel->inited()) return JNI_FALSE;
    if (w < 1 || h < 1) return JNI_FALSE;
    auto* a = static_cast<unsigned char*>(env->GetDirectBufferAddress(bufA));
    auto* b = static_cast<unsigned char*>(env->GetDirectBufferAddress(bufB));
    auto* out = static_cast<unsigned char*>(env->GetDirectBufferAddress(outBuf));
    if (!a || !b || !out) return JNI_FALSE;
    if (outBytes < w * h * 4) return JNI_FALSE;
    // stride=宽×4（RGBA）；内核内部归一化，与 Win 端 taoai_interpolate 同口径
    return g_kernel->interpolate(a, w * 4, b, w * 4, w, h, t, out, w * 4) ? JNI_TRUE : JNI_FALSE;
}

extern "C" JNIEXPORT jboolean JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeIsGpu(JNIEnv*, jclass)
{
    // GPU 推理在班否（老板 2026-12-04 丙令）：init 自检失败回 CPU 后=false，C# 侧据此降输入档
    if (!g_kernel) return JNI_FALSE;
    return g_kernel->is_gpu() ? JNI_TRUE : JNI_FALSE;
}

extern "C" JNIEXPORT jboolean JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeApplyLevel(JNIEnv*, jclass, jint level)
{
    if (!g_kernel) return JNI_FALSE;
    auto lv = static_cast<taoai::TaoAiKernel::Level>(level);
    if (!g_kernel->apply_level(lv)) return JNI_FALSE;
    g_level.store(level); // 记账成功才更新，供后续 process_frame 透传
    return JNI_TRUE;
}

extern "C" JNIEXPORT void JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeDispose(JNIEnv*, jclass)
{
    if (g_kernel) { g_kernel->dispose(); delete g_kernel; g_kernel = nullptr; }
}
