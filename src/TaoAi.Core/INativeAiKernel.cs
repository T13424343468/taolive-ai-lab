namespace TaoAura.Video;

/// <summary>
/// 原生 AI 内核接缝（原嵌于 AuraAiEnhancer，分树改造 2026-12-05 独立成文件）：
/// libtaoai 落地后由 JNI 实现注入（安卓 TaoAiKernelJni / Win TaoAiKernelNative）；
/// 沙箱/未装载=null=站关，帧直通引擎。实现方自行保证幂等与异常吞。
/// </summary>
public interface INativeAiKernel
{
    /// <summary>超分一帧；返回 false=本帧放弃 AI（帧仍交引擎，不吞）。
    /// capW/capH=输出封顶盒（0,0=不封顶，输出跟源）；封顶时输出等比缩进盒。</summary>
    bool ProcessFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, int capW, int capH, out int outW, out int outH);

    /// <summary>IFRNet 插帧：两帧 RGBA 输入，t∈[0,1]，输出中间帧 RGBA（同尺寸）；返回 false=本帧放弃插帧。</summary>
    bool Interpolate(IntPtr rgbaA, IntPtr rgbaB, int w, int h, float t, IntPtr outBuf, int outBytes);

    /// <summary>切换超分运行口径（超分轨升降档时调用；切档失败返回 false=保持原口径）。</summary>
    bool ApplyLevel(AuraAiGovernor.RunLevel level);

    /// <summary>释放原生内核（站关后随站释放；实现方自行保证幂等与异常吞）。</summary>
    void Dispose();
}
