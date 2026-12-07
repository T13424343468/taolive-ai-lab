using System.Runtime.InteropServices;

namespace TaoLive.Win;

/// <summary>
/// AI 原生内核 C ABI 包装（Win 端，2026-12-04 老板令「去找」Win 原生件批）：
/// taoai.dll（x64，mingw 交叉编译，ncnn 静态链入）↔ TaoAura.Video.Native/src/taoai_c_api.h。
/// 实现 AuraAiEnhancer.INativeAiKernel 接缝；任何异常向上抛由 AI 站关站兜底（帧直通引擎）。
/// 线程约束（JNI_BRIDGE.md 同口径）：单实例串行喂帧，与引擎渲染线程对齐。
/// </summary>
internal sealed class TaoAiKernelNative : TaoAura.Video.INativeAiKernel
{
    private const string Lib = "taoai";

    // level 映射：0=Full 1=Npu2x 2=Sd320 3=Off（对齐 AuraAiGovernor.RunLevel 枚举序，见 taoai_c_api.h）
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr taoai_create();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern bool taoai_init(IntPtr kernel, string assetDir, int numThreads);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern bool taoai_inited(IntPtr kernel);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern bool taoai_process_frame(IntPtr kernel, IntPtr rgba, int stride, int srcW, int srcH,
        IntPtr outRgba, int outStride, out int outW, out int outH, int level);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern bool taoai_interpolate(IntPtr kernel, IntPtr rgbaA, int strideA, IntPtr rgbaB, int strideB,
        int w, int h, float t, IntPtr outRgba, int outStride);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern bool taoai_apply_level(IntPtr kernel, int level);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void taoai_dispose(IntPtr kernel);

    private IntPtr _kernel;
    private int _level = 0; // 初始口径 Full（对齐 AuraAiGovernor 初始档与内核默认档，2026-12-04 对齐批）

    /// <summary>装载模型资产（主线程一次；幂等）。失败返回 false=AI 站关。
    /// 线程自适应偏激进（老板 2026-12-04 令「默认可以跑到6成以上，只要不会卡设备」，三端同口径）：
    /// 线程数由宿主能力账传入（核数六成向上取整，2~6 封顶）；扛不住由调速器降档兜底。</summary>
    public bool Init(string assetDir, int numThreads)
    {
        _kernel = taoai_create();
        if (_kernel == IntPtr.Zero) return false;
        return taoai_init(_kernel, assetDir, Math.Clamp(numThreads, 1, 6));
    }

    /// <summary>超分一帧；返回 false=本帧放弃 AI（帧仍交引擎，不吞）。
    /// 零拷贝：调用方缓冲指针直传（渲染线程单实例串行喂帧，与手机/电视端 DirectBuffer 同口径）。
    /// capW/capH：Win 端 C ABI 暂无封顶参数，传 0,0 不封顶（Win 不出包，仅编译对齐接口）。</summary>
    public bool ProcessFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, int capW, int capH, out int outW, out int outH)
    {
        outW = srcW;
        outH = srcH;
        if (_kernel == IntPtr.Zero) return false;
        // 输出缓冲按 4× 预算；stride=宽×4（RGBA，JNI_BRIDGE.md 缓冲区约定）
        return taoai_process_frame(_kernel, frameBuf, srcW * 4, srcW, srcH,
            outBuf, srcW * 16, out outW, out outH, _level);
    }

    /// <summary>RIFE 插帧：两帧 RGBA 输入，t∈[0,1]，输出中间帧 RGBA。</summary>
    public bool Interpolate(IntPtr rgbaA, IntPtr rgbaB, int w, int h, float t, IntPtr outRgba, int outStride)
    {
        if (_kernel == IntPtr.Zero) return false;
        return taoai_interpolate(_kernel, rgbaA, w * 4, rgbaB, w * 4, w, h, t, outRgba, outStride);
    }

    /// <summary>切换运行口径（升降档时调用；切档失败返回 false=保持原口径）。
    /// 记账后随下一帧 ProcessFrame 生效（2026-12-04 起超分全档 fp32，档位暂不参与选网，记账口径三端一致保留）。</summary>
    public bool ApplyLevel(TaoAura.Video.AuraAiGovernor.RunLevel level)
    {
        _level = (int)level;
        if (_kernel == IntPtr.Zero) return false;
        return taoai_apply_level(_kernel, _level);
    }

    public void Dispose()
    {
        if (_kernel == IntPtr.Zero) return;
        try { taoai_dispose(_kernel); }
        catch { /* 库已卸载等边界：释放自身即可 */ }
        _kernel = IntPtr.Zero;
    }
}
