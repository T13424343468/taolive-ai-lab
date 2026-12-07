// JNI 桥（安卓侧）：C# AuraAiEnhancer.INativeAiKernel ↔ taoai::TaoAiKernel
// 语义对齐：ProcessFrame（超分）/ Interpolate（RIFE 插帧）/ ApplyLevel（切档）/ Dispose（释放）
// 能力独立（老板 2026-12-04 令「所有能力独立」）：超分与插帧各自独立导出、独立记账、独立升降档，
// 一项挂了只关那项，另一项照跑。线程约束：单实例串行（内核内部有锁，但调用方应避免并发喂帧）。
#include <jni.h>
#include <android/log.h>
#include <atomic>
#include <string>
#include "taoai_kernel.h"
#include "taoai_audio.h"

// 崩溃自记录（2026-12-05 真机三连崩定位令）：原生崩溃（SIGSEGV/SIGABRT）时把回溯地址与
// libtaoai.so 映射行写到应用 files 目录，下次启动 C# 侧读出打进会话日志随老板日志带回——
// 沙箱无 GPU 无 arm64，真机堆栈是插帧混跑问题的唯一精确定位手段。
#include <unwind.h> // API<33 无 backtrace(3)（NDK 声明 __INTRODUCED_IN(33)），_Unwind_Backtrace 全级别可用
#include <dlfcn.h>
#include <signal.h>
#include <sys/ucontext.h>
#include <sys/prctl.h>
#include <time.h>
#include <fcntl.h>
#include <unistd.h>
#include <cstdlib>
#include <cstring>

#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, "TaoAI", __VA_ARGS__)

static taoai::TaoAiKernel* g_kernel = nullptr;
static taoai::TaoAiAudio* g_audio = nullptr; // 音频站（2026-12-05 音频接线班；独立生命周期，装载失败不影响视频路）
// 档位账（2026-12-04 修：此前 nativeProcessFrame 硬编码 Sd320，C# 侧 ProcessFrame 无档位参数，
// 升降档在安卓端完全失效）。nativeApplyLevel 记账，process_frame 取账透传；初始 Full 对齐 Governor。
static std::atomic<int> g_level{static_cast<int>(taoai::TaoAiKernel::Level::Full)};
static std::string g_crashDir; // 崩溃日志落盘目录（assetDir 父目录=应用 files）

// 崩溃记录用映射表快照（handler 内读好，回溯回调与归属解析共用）
static char g_maps_snap[524288];

// diag4 修快照截断：handler 内单次 read 不保证读完 procfs（真机 diag3 实锤只带出一行 boot.oat），
// 归属误判不可信。改为循环读到 EOF；只保留 r-xp / libtaoai / libncnn 行压缩存储；超长行丢弃防错位。
static void taoai_maps_append_line(const char* line, size_t len)
{
    if (len >= 1024) return; // 超长行丢弃，防跨块断行错位
    size_t used = strlen(g_maps_snap);
    if (used + len + 2 >= sizeof(g_maps_snap)) return; // 快照满，丢弃后续
    memcpy(g_maps_snap + used, line, len);
    g_maps_snap[used + len] = '\n';
    g_maps_snap[used + len + 1] = '\0';
}

static void taoai_load_maps_filtered()
{
    g_maps_snap[0] = '\0';
    int mf = open("/proc/self/maps", O_RDONLY);
    if (mf < 0) return;
    char block[16384];
    char carry[1024];
    size_t carry_len = 0;
    for (;;)
    {
        ssize_t r = read(mf, block, sizeof(block));
        if (r <= 0) break;
        size_t off = 0;
        while (off < (size_t)r)
        {
            char* nl = (char*)memchr(block + off, '\n', (size_t)r - off);
            size_t linelen = nl ? (size_t)(nl - (block + off)) : (size_t)r - off;
            bool complete = (nl != nullptr);
            if (carry_len + linelen < sizeof(carry))
            {
                memcpy(carry + carry_len, block + off, linelen);
                carry_len += linelen;
            }
            else carry_len = sizeof(carry); // 超长标记：本行作废
            if (complete)
            {
                if (carry_len < sizeof(carry))
                {
                    carry[carry_len] = '\0';
                    if (strstr(carry, "r-xp") || strstr(carry, "libtaoai.so") || strstr(carry, "libncnn"))
                        taoai_maps_append_line(carry, carry_len);
                }
                carry_len = 0;
            }
            off += linelen + (complete ? 1 : 0);
            if (!complete) break;
        }
    }
    if (carry_len > 0 && carry_len < sizeof(carry))
    {
        carry[carry_len] = '\0';
        if (strstr(carry, "r-xp") || strstr(carry, "libtaoai.so") || strstr(carry, "libncnn"))
            taoai_maps_append_line(carry, carry_len);
    }
    close(mf);
}

// 在映射表快照中定位地址所属行（纯内存操作，信号处理器内可用）
static void taoai_locate_in_maps(const char* maps, uintptr_t addr, char* out, size_t outsz)
{
    out[0] = '\0';
    if (!addr) { snprintf(out, outsz, "(null)"); return; }
    const char* line = maps;
    while (line && *line)
    {
        const char* nl = strchr(line, '\n');
        size_t len = nl ? (size_t)(nl - line) : strlen(line);
        char* endp = nullptr;
        uintptr_t start = (uintptr_t)strtoull(line, &endp, 16);
        if (endp && *endp == '-')
        {
            uintptr_t end = (uintptr_t)strtoull(endp + 1, nullptr, 16);
            if (addr >= start && addr < end)
            {
                size_t n = len < outsz - 1 ? len : outsz - 1;
                memcpy(out, line, n); out[n] = '\0';
                return;
            }
        }
        line = nl ? nl + 1 : nullptr;
    }
    snprintf(out, outsz, "(not in any mapping)");
}

// 回溯写盘（信号处理器内尽量少分配：fd/count 走文件级静态，行缓冲栈上）
static int g_unw_fd = -1;
static int g_unw_count = 0;
static _Unwind_Reason_Code taoai_unw_cb(struct _Unwind_Context* ctx, void* /*arg*/)
{
    if (g_unw_count >= 32) return _URC_END_OF_STACK;
    uintptr_t ip = _Unwind_GetIP(ctx);
    char loc[256];
    taoai_locate_in_maps(g_maps_snap, ip, loc, sizeof(loc));
    char line[320];
    int l2 = snprintf(line, sizeof(line), "#%02d pc %p in=[%.200s]\n", g_unw_count, (void*)ip, loc);
    if (l2 > 0) { ssize_t w = write(g_unw_fd, line, (size_t)l2); (void)w; }
    g_unw_count++;
    return _URC_NO_REASON;
}

// 诊断包版本标记（2026-12-05 增强诊断令）：编译时间戳进崩溃记录，防新旧包记录混淆——老板已混淆过一次
#define TAOAI_CRASH_DIAG_VER "diag5-" __DATE__ " " __TIME__

// SA_SIGINFO 处理器：抓原始崩点 PC/LR/SP + 故障地址（栈坏时唯一可靠定位）+ 线程名 + 时间戳
static void taoai_crash_handler(int sig, siginfo_t* si, void* uctx)
{
    if (g_crashDir.empty()) { signal(sig, SIG_DFL); raise(sig); return; }
    int fd = open((g_crashDir + "/taoai_crash.txt").c_str(), O_CREAT | O_WRONLY | O_APPEND, 0644);
    if (fd >= 0)
    {
        char tname[32] = {0};
        prctl(PR_GET_NAME, tname);
        struct timespec ts = {0, 0};
        clock_gettime(CLOCK_REALTIME, &ts);
        // 步进标记（2026-12-05 老板令「每一步都输出日志」）：崩在哪一步直接写明
        char head[384];
        int len = snprintf(head, sizeof(head),
                           "\n---- taoai signal %d diag=%s thread=%s epoch=%lld.%03ld ----\n"
                           "last_step=[%s]\n",
                           sig, TAOAI_CRASH_DIAG_VER, tname,
                           (long long)ts.tv_sec, (long)(ts.tv_nsec / 1000000),
                           taoai::taoai_step_buf);
        if (len > 0) { ssize_t w = write(fd, head, (size_t)len); (void)w; }
        // 原始崩点寄存器（信号上下文）：_Unwind 栈坏时这是唯一可靠定位
        uintptr_t pc = 0, lr = 0, sp = 0;
        if (uctx)
        {
            ucontext_t* uc = (ucontext_t*)uctx;
#if defined(__aarch64__)
            pc = uc->uc_mcontext.pc;
            lr = uc->uc_mcontext.regs[30];
            sp = uc->uc_mcontext.sp;
#elif defined(__arm__)
            pc = uc->uc_mcontext.arm_pc;
            lr = uc->uc_mcontext.arm_lr;
            sp = uc->uc_mcontext.arm_sp;
#endif
        }
        char fline[256];
        int fl = snprintf(fline, sizeof(fline), "fault pc=%p lr=%p sp=%p si_addr=%p si_code=%d\n",
                          (void*)pc, (void*)lr, (void*)sp,
                          si ? si->si_addr : nullptr, si ? si->si_code : 0);
        if (fl > 0) { ssize_t w = write(fd, fline, (size_t)fl); (void)w; }
        // 映射表快照（diag4）：循环读到 EOF + 过滤压缩，pc/lr/si_addr 归属与回溯帧归属都从这里解析
        taoai_load_maps_filtered();
        // diag5：映射行先落盘（真机 diag4 实锤：回溯可能中途死，映射行后置会跟着丢）——
        // 快照内即 r-xp/libtaoai/libncnn 行，直接写出
        if (g_maps_snap[0])
        {
            const char* line = g_maps_snap;
            while (line && *line)
            {
                const char* nl = strchr(line, '\n');
                size_t len = nl ? (size_t)(nl - line) : strlen(line);
                if (len > 0)
                {
                    ssize_t w = write(fd, line, len);
                    ssize_t w2 = write(fd, "\n", 1);
                    (void)w; (void)w2;
                }
                line = nl ? nl + 1 : nullptr;
            }
        }
        // 崩点归属直接写明（diag3 令：记录自解析，不依赖老板带回完整 maps）
        char pc_in[512], lr_in[512], si_in[512];
        taoai_locate_in_maps(g_maps_snap, pc, pc_in, sizeof(pc_in));
        taoai_locate_in_maps(g_maps_snap, lr, lr_in, sizeof(lr_in));
        taoai_locate_in_maps(g_maps_snap, si ? (uintptr_t)si->si_addr : 0, si_in, sizeof(si_in));
        char loc[1600];
        int ll = snprintf(loc, sizeof(loc), "pc_in=[%.500s]\nlr_in=[%.500s]\nsi_addr_in=[%.500s]\n",
                          pc_in, lr_in, si_in);
        if (ll > 0) { ssize_t w = write(fd, loc, (size_t)ll); (void)w; }
        // _Unwind_Backtrace 取 pc 链（全 API 级别可用，信号处理器内可跑；每帧带映射归属）
        g_unw_fd = fd;
        g_unw_count = 0;
        _Unwind_Backtrace(taoai_unw_cb, nullptr);
        // diag5：回溯完成标记（真机 diag4 实锤记录在 si_addr_in 后截断=回溯中途死）——
        // 有此行=回溯走完；无此行=死在回溯里，栈帧 unwind 信息不可信
        {
            char uline[64];
            int ul = snprintf(uline, sizeof(uline), "unw.done=%d\n", g_unw_count);
            if (ul > 0) { ssize_t w = write(fd, uline, (size_t)ul); (void)w; }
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
        // SA_SIGINFO：处理器拿得到 siginfo（si_addr）与 ucontext（原始崩点 PC）
        struct sigaction sa;
        memset(&sa, 0, sizeof(sa));
        sa.sa_sigaction = taoai_crash_handler;
        sa.sa_flags = SA_SIGINFO;
        sigaction(SIGSEGV, &sa, nullptr);
        sigaction(SIGABRT, &sa, nullptr);
        sigaction(SIGBUS, &sa, nullptr);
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
    jobject inputBuf, jint srcW, jint srcH, jobject outputBuf, jint outBytes,
    jint capW, jint capH, jintArray outDims)
{
    if (!g_kernel || !g_kernel->inited()) return JNI_FALSE;
    if (srcW < 1 || srcH < 1) return JNI_FALSE;
    auto* in = static_cast<unsigned char*>(env->GetDirectBufferAddress(inputBuf));
    auto* out = static_cast<unsigned char*>(env->GetDirectBufferAddress(outputBuf));
    if (!in || !out) return JNI_FALSE;
    // 输出封顶（老板 12-05 令「分辨率=最大+0.5K，源等比」；2026-12-05「源尺寸输入」令：输入恒跟源，
    // 封顶只在输出端成立——capW/capH=封顶盒（0=不封顶），输出缓冲按封顶盒预算，内核把输出等比钳进盒内）
    if (capW < 0 || capH < 0) return JNI_FALSE;
    if (capW > 0 && capH > 0)
    {
        if (outBytes < (long)capW * capH * 4) return JNI_FALSE;
    }
    else
    {
        // 未封顶：输出缓冲越界校验=内核实写 srcW*16 字节/行 × srcH*4 行（4× RGBA）；long 防大源溢出
        if (outBytes < (long)srcW * srcH * 64) return JNI_FALSE;
    }
    jint dims[2] = {srcW, srcH};
    // stride=宽×4（RGBA）；档位取 apply_level 记账值；输出封顶盒透传内核
    taoai::taoai_mark_step("jni.pf.enter %dx%d cap=%dx%d", srcW, srcH, capW, capH); // 一次性埋点令
    bool ok = g_kernel->process_frame(in, srcW * 4, srcW, srcH,
                                      out, (srcW * 4) * 4, &dims[0], &dims[1],
                                      static_cast<taoai::TaoAiKernel::Level>(g_level.load()),
                                      capW, capH);
    if (ok && outDims) env->SetIntArrayRegion(outDims, 0, 2, dims);
    taoai::taoai_mark_step("jni.pf.%s %dx%d", ok ? "ok" : "fail", dims[0], dims[1]); // 一次性埋点令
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
    taoai::taoai_mark_step("jni.fi.enter %dx%d", w, h); // 一次性埋点令
    bool ok = g_kernel->interpolate(a, w * 4, b, w * 4, w, h, t, out, w * 4);
    taoai::taoai_mark_step("jni.fi.%s %dx%d", ok ? "ok" : "fail", w, h); // 一次性埋点令
    return ok ? JNI_TRUE : JNI_FALSE;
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
    if (g_audio) { g_audio->dispose(); delete g_audio; g_audio = nullptr; }
}

// —— 音频站（2026-12-05 音频接线班，老板令「全部落完」）——
// nativeAudioInit(ctxDir, auxPath)：装载 DFN3 三件上下文；失败=false（音频直通，不影响视频路）。
// nativeAudioProcess(short[] in, int n, int ch, short[] out)：降噪一帧；铁闸=进出样本数严格一致。
// nativeAudioReady()：音频站在班否（诊断读数）。
extern "C" JNIEXPORT jboolean JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeAudioInit(JNIEnv* env, jclass, jstring ctxDir, jstring auxPath, jstring nativeDir)
{
    if (g_audio) return JNI_TRUE; // 幂等
    if (!g_kernel) return JNI_FALSE; // 视频内核未装载=QNN 链未建（音频依赖同链）
    const char* dir = env->GetStringUTFChars(ctxDir, nullptr);
    const char* aux = env->GetStringUTFChars(auxPath, nullptr);
    const char* nd = env->GetStringUTFChars(nativeDir, nullptr);
    g_audio = new taoai::TaoAiAudio();
    bool ok = g_audio->init(nd, dir, aux);
    env->ReleaseStringUTFChars(ctxDir, dir);
    env->ReleaseStringUTFChars(auxPath, aux);
    env->ReleaseStringUTFChars(nativeDir, nd);
    if (!ok) { delete g_audio; g_audio = nullptr; return JNI_FALSE; }
    LOGI("TaoAI audio init ok");
    return JNI_TRUE;
}

extern "C" JNIEXPORT jboolean JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeAudioProcess(JNIEnv* env, jclass,
    jshortArray inPcm, jint n, jint ch, jshortArray outPcm)
{
    if (!g_audio || !g_audio->ready()) return JNI_FALSE;
    if (n < 1 || ch < 1) return JNI_FALSE;
    jsize in_len = env->GetArrayLength(inPcm);
    jsize out_len = env->GetArrayLength(outPcm);
    // 铁闸（老板令）：进出样本数严格一致；数组长度也须一致（防越界）
    if (in_len != out_len || in_len < n * ch) return JNI_FALSE;
    auto* in = env->GetShortArrayElements(inPcm, nullptr);
    auto* out = env->GetShortArrayElements(outPcm, nullptr);
    if (!in || !out) { if (in) env->ReleaseShortArrayElements(inPcm, in, JNI_ABORT); return JNI_FALSE; }
    taoai::taoai_mark_step("jni.au.enter n=%d ch=%d", n, ch); // 一次性埋点令
    bool ok = g_audio->process(in, n, ch, out);
    env->ReleaseShortArrayElements(inPcm, in, JNI_ABORT);
    env->ReleaseShortArrayElements(outPcm, out, 0);
    taoai::taoai_mark_step("jni.au.%s n=%d", ok ? "ok" : "fail", n); // 一次性埋点令
    return ok ? JNI_TRUE : JNI_FALSE;
}

extern "C" JNIEXPORT jboolean JNICALL
Java_com_taolive_kernel_TaoAiJni_nativeAudioReady(JNIEnv*, jclass)
{
    return (g_audio && g_audio->ready()) ? JNI_TRUE : JNI_FALSE;
}

// —— P/Invoke 直通口（2026-12-05 diag4 真机实锤后落码）——
// diag4 记录：崩点固定落 libart.so（pc_in 实锤），last_step 恒=jni.pf.ok，si_addr 在 0x0/0x3c7fe200 间变——
// 崩在 JNI 原生→托管回转跳板，非 GPU 驱动非内核。修法=逐帧热路全部改 P/Invoke 直通（Mono 自有过渡，
// 不经 ART 跳板）；JNI 只保留装载/初始化/释放（System.load 须经 Java 类加载器解析归属）。
// 注意：构建带 -fvisibility=hidden，导出须显式 default 可见性。
#define TAOAI_API extern "C" __attribute__((visibility("default")))

TAOAI_API jboolean taoai_pinvoke_process_frame(
    const unsigned char* in, jint inStride, jint w, jint h,
    unsigned char* out, jint outStride, jint outBytes, jint* dims,
    jint capW, jint capH)
{
    if (!g_kernel || !g_kernel->inited()) return JNI_FALSE;
    if (!in || !out || !dims) return JNI_FALSE;
    if (w < 1 || h < 1) return JNI_FALSE;
    if (capW < 0 || capH < 0) return JNI_FALSE;
    if (capW > 0 && capH > 0)
    {
        if (outBytes < (long)capW * capH * 4) return JNI_FALSE;
    }
    else
    {
        if (outBytes < (long)w * h * 64) return JNI_FALSE;
    }
    taoai::taoai_mark_step("pi.pf.enter %dx%d cap=%dx%d", w, h, capW, capH);
    bool ok = g_kernel->process_frame(in, inStride, w, h, out, outStride,
                                      &dims[0], &dims[1],
                                      static_cast<taoai::TaoAiKernel::Level>(g_level.load()),
                                      capW, capH);
    taoai::taoai_mark_step("pi.pf.%s %dx%d", ok ? "ok" : "fail", dims[0], dims[1]);
    return ok ? JNI_TRUE : JNI_FALSE;
}

TAOAI_API jboolean taoai_pinvoke_interpolate(
    const unsigned char* a, jint aStride, const unsigned char* b, jint bStride,
    jint w, jint h, jfloat t, unsigned char* out, jint outStride, jint outBytes)
{
    if (!g_kernel || !g_kernel->inited()) return JNI_FALSE;
    if (!a || !b || !out) return JNI_FALSE;
    if (w < 1 || h < 1) return JNI_FALSE;
    if (outBytes < w * h * 4) return JNI_FALSE;
    taoai::taoai_mark_step("pi.fi.enter %dx%d", w, h);
    bool ok = g_kernel->interpolate(a, aStride, b, bStride, w, h, t, out, outStride);
    taoai::taoai_mark_step("pi.fi.%s %dx%d", ok ? "ok" : "fail", w, h);
    return ok ? JNI_TRUE : JNI_FALSE;
}

TAOAI_API jboolean taoai_pinvoke_apply_level(jint level)
{
    if (!g_kernel) return JNI_FALSE;
    auto lv = static_cast<taoai::TaoAiKernel::Level>(level);
    if (!g_kernel->apply_level(lv)) return JNI_FALSE;
    g_level.store(level);
    return JNI_TRUE;
}

TAOAI_API jboolean taoai_pinvoke_is_gpu()
{
    if (!g_kernel) return JNI_FALSE;
    return g_kernel->is_gpu() ? JNI_TRUE : JNI_FALSE;
}

TAOAI_API jboolean taoai_pinvoke_audio_process(const short* in, jint n, jint ch, short* out, jint outBytes)
{
    if (!g_audio || !g_audio->ready()) return JNI_FALSE;
    if (!in || !out) return JNI_FALSE;
    if (n < 1 || ch < 1) return JNI_FALSE;
    if (outBytes < n * ch * (jint)sizeof(short)) return JNI_FALSE;
    taoai::taoai_mark_step("pi.au.enter n=%d ch=%d", n, ch);
    bool ok = g_audio->process(in, n, ch, out);
    taoai::taoai_mark_step("pi.au.%s n=%d", ok ? "ok" : "fail", n);
    return ok ? JNI_TRUE : JNI_FALSE;
}

TAOAI_API jboolean taoai_pinvoke_audio_ready()
{
    return (g_audio && g_audio->ready()) ? JNI_TRUE : JNI_FALSE;
}
