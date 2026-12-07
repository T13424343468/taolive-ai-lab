using System;
using System.Runtime.InteropServices;
using Android.Runtime;

namespace TaoAi;

/// <summary>
/// AI 原生内核接缝（引擎接入班 2026-12-03；2026-12-05 diag4 实锤后热路改 P/Invoke 直通）：
/// com.taolive.kernel.TaoAiJni（Java 源随包装包）↔ libtaoai.so（NDK 产物，随包或按需）。
/// 实现 AuraAiEnhancer.INativeAiKernel 接缝；任何异常向上抛由 AI 站关站兜底（帧直通引擎）。
/// 线程约束（JNI_BRIDGE.md）：单实例串行喂帧，与引擎渲染线程对齐。
///
/// 2026-12-05 diag4 真机实锤：逐帧 JNI 调用的崩点固定落 libart.so（pc_in 实锤，si_addr 在
/// 0x0/0x3c7fe200 间变）——崩在 JNI 原生→托管回转跳板，非 GPU 驱动非内核。修法=逐帧热路
/// （超分/插帧/切档/音频）全部改 P/Invoke 直通（Mono 自有过渡，不经 ART 跳板、零本地引用）；
/// JNI 只保留装载/初始化/释放（System.load 须经 Java 类加载器解析归属，修法 B 12-04 实锤）。
/// </summary>
public sealed class TaoAiKernelJni : TaoAura.Video.INativeAiKernel
{
    private const string ClassDescriptor = "com/taolive/kernel/TaoAiJni";
    private const string LibName = "libtaoai.so";

    // 类引用进程级一次（单实例内核，类引用随进程生命周期，不随实例删——删错引用语义风险大于一个类引用）
    private static IntPtr _class;
    private static IntPtr _midInit, _midLoadNative, _midLoadLibrary, _midDispose;
    private static IntPtr _midAudioInit;
    private static readonly object ClassInitLock = new();

    // —— P/Invoke 直通口（libtaoai.so 导出，符号 taoai_pinvoke_*；装载后可解析）——
    // dims[0]=srcW dims[1]=srcH 入，实际输出尺寸出（与内核 process_frame 出参同口径）。
    [DllImport(LibName, EntryPoint = "taoai_pinvoke_process_frame")]
    private static extern bool PinvokeProcessFrame(IntPtr input, int inStride, int w, int h,
        IntPtr output, int outStride, int outBytes, int[] dims, int capW, int capH);

    [DllImport(LibName, EntryPoint = "taoai_pinvoke_interpolate")]
    private static extern bool PinvokeInterpolate(IntPtr rgbaA, int strideA, IntPtr rgbaB, int strideB,
        int w, int h, float t, IntPtr outRgba, int outStride, int outBytes);

    [DllImport(LibName, EntryPoint = "taoai_pinvoke_apply_level")]
    private static extern bool PinvokeApplyLevel(int level);

    [DllImport(LibName, EntryPoint = "taoai_pinvoke_is_gpu")]
    private static extern bool PinvokeIsGpu();

    [DllImport(LibName, EntryPoint = "taoai_pinvoke_audio_process")]
    private static extern bool PinvokeAudioProcess(short[] inPcm, int n, int ch, short[] outPcm, int outBytes);

    [DllImport(LibName, EntryPoint = "taoai_pinvoke_audio_ready")]
    private static extern bool PinvokeAudioReady();

    private static void EnsureClass()
    {
        lock (ClassInitLock)
        {
            if (_class != IntPtr.Zero) return;
            _class = JNIEnv.FindClass(ClassDescriptor);
            _midInit = JNIEnv.GetStaticMethodID(_class, "nativeInit", "(Ljava/lang/String;I)Z");
            _midLoadNative = JNIEnv.GetStaticMethodID(_class, "loadNative", "(Ljava/lang/String;)V");
            _midLoadLibrary = JNIEnv.GetStaticMethodID(_class, "loadLibrary", "(Ljava/lang/String;)V");
            _midDispose = JNIEnv.GetStaticMethodID(_class, "nativeDispose", "()V");
            _midAudioInit = JNIEnv.GetStaticMethodID(_class, "nativeAudioInit",
                "(Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;)Z");
        }
    }

    /// <summary>装载原生库（装载修法 B，2026-12-04 真机实锤）：System.load 挪进随包 Java 类
    /// com.taolive.kernel.TaoAiJni 内执行——Java 栈最近帧是 TaoAiJni 自身（PathClassLoader 加载），
    /// ART 解析库归属类加载器不再依赖调用线程的 Java 帧；纯托管后台线程直调 JavaSystem.Load
    /// 会因 VMStack.getStackClass1() 拿不到调用帧返回 null 类而 NPE（真机 getClassLoader null 实锤）。</summary>
    public static void LoadNative(string libPath)
    {
        EnsureClass();
        using var jstr = new Java.Lang.String(libPath);
        JNIEnv.CallStaticVoidMethod(_class, _midLoadNative, new JValue(jstr));
    }

    /// <summary>按库名装载（同修法 B）：LoadLibrary 走本类帧解析，目录异常兜底路径同样确定性。</summary>
    public static void LoadLibrary(string name)
    {
        EnsureClass();
        using var jstr = new Java.Lang.String(name);
        JNIEnv.CallStaticVoidMethod(_class, _midLoadLibrary, new JValue(jstr));
    }

    /// <summary>装载模型资产（nativeInit，主线程一次；幂等）。失败返回 false=AI 站关。
    /// 线程自适应偏激进（老板 2026-12-04 令「默认可以跑到6成以上，只要不会卡设备」）：
    /// 线程数由宿主传入（分树 2026-12-05：能力表归宿主，模块不反向依赖）；扛不住由调速器降档兜底。</summary>
    public bool Init(string assetDir, int aiThreads)
    {
        EnsureClass();
        using var jstr = new Java.Lang.String(assetDir);
        return JNIEnv.CallStaticBooleanMethod(_class, _midInit, new JValue(jstr), new JValue(aiThreads));
    }

    /// <summary>超分一帧；返回 false=本帧放弃 AI（帧仍交引擎，不吞）。
    /// P/Invoke 直通（diag4 实锤后）：调用方内存指针直进内核，零 JNI 零本地引用零包装。</summary>
    public bool ProcessFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, int capW, int capH, out int outW, out int outH)
    {
        outW = srcW;
        outH = srcH;
        int[] dims = { srcW, srcH };
        // stride=宽×4（RGBA）；输出 stride=宽×16（4× RGBA）；档位由原生侧记账透传
        if (!PinvokeProcessFrame(frameBuf, srcW * 4, srcW, srcH,
                outBuf, srcW * 16, outBytes, dims, capW, capH))
            return false;
        outW = dims[0];
        outH = dims[1];
        return true;
    }

    /// <summary>RIFE 插帧：两帧 RGBA 输入，t∈[0,1]，输出中间帧 RGBA（同尺寸）。
    /// P/Invoke 直通同超分口径；返回 false=本帧放弃插帧（帧仍交引擎，不吞）。</summary>
    public bool Interpolate(IntPtr rgbaA, IntPtr rgbaB, int w, int h, float t, IntPtr outBuf, int outBytes)
    {
        return PinvokeInterpolate(rgbaA, w * 4, rgbaB, w * 4, w, h, t, outBuf, w * 4, outBytes);
    }

    /// <summary>切换运行口径（升降档时调用；切档失败返回 false=保持原口径）。P/Invoke 直通。</summary>
    public bool ApplyLevel(TaoAura.Video.AuraAiGovernor.RunLevel level)
    {
        return PinvokeApplyLevel((int)level);
    }

    /// <summary>GPU 推理在班否（老板 2026-12-04 丙令）：init 自检失败回 CPU 后=false，调用方据此降输入档。
    /// 查询失败按 CPU 口径返回 false（降档保守侧，宁可慢帧不爆帧）。P/Invoke 直通。</summary>
    public bool IsGpu
    {
        get
        {
            try { return PinvokeIsGpu(); }
            catch { return false; }
        }
    }

    // —— 音频站（2026-12-05 音频接线班，老板令「全部落完」；热路 P/Invoke 直通）——

    /// <summary>装载 DFN3 三件上下文（ctxDir=上下文目录，auxPath=辅助矩阵，nativeDir=QNN 运行库目录）。
    /// 失败=false（音频直通，不影响视频路）。幂等。</summary>
    public static bool AudioInit(string ctxDir, string auxPath, string nativeDir)
    {
        EnsureClass();
        using var jctx = new Java.Lang.String(ctxDir);
        using var jaux = new Java.Lang.String(auxPath);
        using var jnd = new Java.Lang.String(nativeDir);
        return JNIEnv.CallStaticBooleanMethod(_class, _midAudioInit,
            new JValue(jctx), new JValue(jaux), new JValue(jnd));
    }

    /// <summary>降噪一帧：16bit PCM 进出，n=每通道样本数，ch=通道数。
    /// 铁闸（老板令）：进出样本数严格一致——数组长度与 n×ch 不符直接 false（防越界+防漂移）。
    /// P/Invoke 直通（diag4 实锤后）：short[] 由 Mono 固定（pin）直传指针，零 JNI 数组过桥。</summary>
    public static bool AudioProcess(short[] inPcm, int n, int ch, short[] outPcm)
    {
        if (inPcm.Length != outPcm.Length || inPcm.Length < n * ch) return false;
        return PinvokeAudioProcess(inPcm, n, ch, outPcm, outPcm.Length * sizeof(short));
    }

    /// <summary>音频站在班否（诊断读数；装载失败=false）。查询失败按不在班口径（直通保守侧）。P/Invoke 直通。</summary>
    public static bool AudioReady
    {
        get
        {
            try { return PinvokeAudioReady(); }
            catch { return false; }
        }
    }

    public void Dispose()
    {
        try
        {
            EnsureClass();
            JNIEnv.CallStaticVoidMethod(_class, _midDispose);
        }
        catch { /* 库已卸载等边界：释放自身即可 */ }
    }
}
