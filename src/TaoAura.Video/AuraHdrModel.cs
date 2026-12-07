using System;

namespace TaoAura.Video;

/// <summary>HDR 传输标准（方案 07-1：映射曲线支持 HLG 与 PQ 两种，按设备能力自动选）。</summary>
public enum AuraHdrStandard
{
    /// <summary>HLG 传输标准（广播/流媒体常用）。</summary>
    Hlg,
    /// <summary>PQ 传输标准（HDR10/流媒体常用）。</summary>
    Pq,
}

/// <summary>帧亮度统计（Aura 层从降采样亮度纹理统计后喂入）。</summary>
public readonly record struct AuraFrameStats(float AvgLuma, float MaxLuma, float P95Luma);

/// <summary>
/// HDR 映射参数模型（方案 07 纯逻辑半边）：全局映射打底 + 局部映射叠加，
/// 按档位与帧统计算着色器 uniform。纯计算、无安卓依赖、可全测。
/// </summary>
public static class AuraHdrModel
{
    /// <summary>算一帧的着色器参数。tier=DirectOut 时返回 null（旁路直出，零计算零上屏开销）。</summary>
    public static AuraHdrUniforms? Compute(AuraTier tier, AuraHdrStandard std, AuraFrameStats stats)
    {
        switch (tier)
        {
            case AuraTier.DirectOut: return null;
            case AuraTier.SdrEnhance: return EnhanceOnly(stats);
            default: return FullMapping(tier, std, stats);
        }
    }

    /// <summary>SDR 屏画质增强档：对比度/动态色彩拉伸，不叫 HDR（方案 07-2 诚实边界）。</summary>
    private static AuraHdrUniforms EnhanceOnly(AuraFrameStats s)
    {
        // 低平均亮度画面抬对比（暗场景不发灰），高亮画面收
        float contrast = 1.0f + Math.Clamp(0.5f - s.AvgLuma, 0f, 0.3f);
        return new AuraHdrUniforms(
            Exposure: 1f,
            Contrast: contrast,
            Saturation: 1.08f,
            PeakNits: 0f,          // SDR 屏无 HDR 峰值
            LocalStrength: 0f,     // 增强档不做局部映射（功耗预算）
            Standard: 0f,
            Gamma: 1f);
    }

    /// <summary>HDR 档：全局映射打底（稳定省电），HdrFull 档叠加局部映射（天空不过曝、人脸不发灰）。</summary>
    private static AuraHdrUniforms FullMapping(AuraTier tier, AuraHdrStandard std, AuraFrameStats s)
    {
        // 曝光：按画面平均亮度往中灰推，钳制防跳
        float exposure = Math.Clamp(0.45f / MathF.Max(s.AvgLuma, 0.03f), 0.7f, 1.6f);
        // 亮度分布越窄对比越抬（发灰画面救回来）
        float spread = Math.Clamp(s.P95Luma - s.AvgLuma, 0.05f, 1f);
        float contrast = Math.Clamp(1.35f - spread, 1.0f, 1.3f);
        // 广色域重映射：饱和度小幅抬升（过饱和由风险条对策管：映射参数按片源分预设，真机回归集定标）
        float saturation = 1.12f;
        // 峰值亮度：HLG 1000nit / PQ 4000nit 量级（按标准选，真机定标）
        float peak = std == AuraHdrStandard.Hlg ? 1000f : 4000f;
        bool local = tier == AuraTier.HdrFull;
        return new AuraHdrUniforms(
            Exposure: exposure,
            Contrast: contrast,
            Saturation: saturation,
            PeakNits: peak,
            LocalStrength: local ? 0.6f : 0f, // 局部映射强度（仅 HdrFull）
            Standard: std == AuraHdrStandard.Hlg ? 0f : 1f,
            Gamma: 2.2f);
    }
}

/// <summary>着色器 uniform 包（Aura 层逐帧喂 GPU）。</summary>
public readonly record struct AuraHdrUniforms(
    float Exposure,
    float Contrast,
    float Saturation,
    float PeakNits,
    float LocalStrength,
    float Standard,
    float Gamma);
