using System;
using AndroidX.Media3.Common.Audio;

namespace TaoAi;

/// <summary>
/// 音频站接线（2026-12-05 音频接线班，老板令「全部落完」）：
/// DFN3 三件 ctx 装载 + 音频处理器工厂，宿主（Phone/TV AI 版 AuraWiring.Ai.cs）一行接入。
/// 装载失败只关音频增强（直通留痕），不挡视频 AI 站、不挡播放（稳定性红线同口径）。
/// </summary>
public static class TaoAiAudioWire
{
    /// <summary>音频站在班否（AudioInit 结论；诊断读数，装载失败=false=直通）。</summary>
    public static bool Ready { get; private set; }

    /// <summary>装载 DFN3 三件上下文（幂等）：ctxDir=三件 ctx 所在目录（FilesDir/taoai_models），
    /// auxPath=辅助矩阵路径（不在位=内核自生成口径：Vorbis 窗+ERB 三角带通，真机复验以文件为准），
    /// nativeDir=QNN 运行库目录。失败=false（音频直通），异常只落日志不外抛。</summary>
    public static void TryInit(string ctxDir, string auxPath, string nativeDir)
    {
        if (Ready) return;
        try
        {
            Ready = TaoAiKernelJni.AudioInit(ctxDir, auxPath, nativeDir);
            if (Ready)
                Android.Util.Log.Info("TaoAiAudio", "[Aura] 音频站装载完成（DFN3 三件 ctx，48kHz 流式）");
            else
                Android.Util.Log.Warn("TaoAiAudio", "[Aura] 音频站装载失败（音频直通，不影响视频 AI 站）");
        }
        catch (Exception ex)
        {
            Ready = false;
            Android.Util.Log.Warn("TaoAiAudio", $"[Aura] 音频站装载异常（音频直通）：{ex.Message}");
        }
    }

    /// <summary>音频处理器工厂：开关开且站在班才非空；关/不在班=null（不注入=零开销直通，C2 口径）。
    /// 工厂每次调用产新实例（主实例/预装载实例各一；同一时刻只有一个在播，内核单例串行口径成立）。</summary>
    public static Func<IAudioProcessor>? ProcessorFactory(bool enabled) =>
        enabled && Ready ? new Func<IAudioProcessor>(() => new TaoAiAudioProcessor()) : null;
}
