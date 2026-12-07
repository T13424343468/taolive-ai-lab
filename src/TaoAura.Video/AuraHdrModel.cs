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

/// <summary>显示峰值亮度覆盖（短板补齐批六刀 2026-12-07，nit）：宿主探到真机 HDR 峰值即灌入
/// （AuraWiring 读 aura_peak_nits 偏好或系统探针），0=未探到用标准值（HLG 1000 / PQ 4000）。
/// 映射展开与软滚降按真机峰值缩放——显示峰值自适应。
/// 放在模型层而非引擎：引擎文件含 Android API 只进安卓目标，模型须双目标（含测试）可编译。</summary>
public static class AuraDisplayProfile
{
    /// <summary>真机显示峰值（nit），0=未定标用标准值。</summary>
    public static float PeakNitsOverride { get; set; }
}

/// <summary>
/// HDR 映射参数模型（短板补齐批 2026-12-07，老板令「短板全部补齐并实际超越」）：
/// 全局映射打底 + 局部映射叠加 + 场景分预设——按帧统计算着色器 uniform。
/// 场景判型四档：暗场景（AvgLuma&lt;0.18）/ 发灰（分布窄 spread&lt;0.15）/ 高亮（P95&gt;0.85）/ 正常，
/// 各走独立参数组（暗救细节、灰提对比、亮防过曝）。纯计算、无安卓依赖、可全测。
/// </summary>
public static class AuraHdrModel
{
    /// <summary>算一帧的着色器参数。tier=DirectOut 时返回 null（旁路直出，零计算零上屏开销）。
    /// preset 进模型：曝光目标/钳制按档位独立（2026-12-08 逐帧寻优结论，tuned_*.json 同源）。</summary>
    public static AuraHdrUniforms? Compute(AuraTier tier, AuraHdrStandard std, AuraFrameStats stats,
        AuraQualityPreset preset = AuraQualityPreset.Standard)
    {
        switch (tier)
        {
            case AuraTier.DirectOut: return null;
            case AuraTier.SdrEnhance: return EnhanceOnly(stats);
            default: return FullMapping(tier, std, stats, preset);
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

    /// <summary>每档独立曝光参数组（2026-12-08 逐帧寻优结论）：目标中灰/下钳/上钳/暗场增益/暗场上限/高亮上限。</summary>
    private readonly record struct ExposureParams(float Target, float Floor, float Cap, float DarkBoost, float DarkCap, float BrightCap);

    private static ExposureParams ExposureOf(AuraQualityPreset preset) => preset switch
    {
        // 自然档（100 帧寻优+肉眼定案）：目标 0.54、上钳收 1.2、高亮不另压（bright_cap 1.0）
        AuraQualityPreset.Natural => new(0.54f, 0.9f, 1.2f, 1.12f, 1.5f, 1.0f),
        // 标准档（100 帧寻优+肉眼定案）：目标 0.46、0.9–1.35、暗场放宽 1.5、高亮不另压（bright_cap 1.0）
        AuraQualityPreset.Standard => new(0.46f, 0.9f, 1.35f, 1.12f, 1.5f, 1.0f),
        // 影院档（100 帧寻优+肉眼定案）：目标 0.5、下钳放 0.85、上钳收 1.2、高亮不另压（bright_cap 1.0）
        AuraQualityPreset.Cinema => new(0.5f, 0.85f, 1.2f, 1.12f, 1.5f, 1.0f),
        _ => new(0.5f, 0.9f, 1.35f, 1.12f, 1.5f, 0.95f),
    };

    /// <summary>场景判型（短板补齐批）：暗场景/发灰/高亮/正常四档，各走独立参数组；曝光钳制按档位独立。</summary>
    internal static AuraHdrUniforms FullMapping(AuraTier tier, AuraHdrStandard std, AuraFrameStats s,
        AuraQualityPreset preset = AuraQualityPreset.Standard)
    {
        float spread = Math.Clamp(s.P95Luma - s.AvgLuma, 0.05f, 1f);
        var ep = ExposureOf(preset);

        // 曝光（2026-12-08 沙箱调教令：只救暗不压亮）：目标中灰按档位、钳制按档位——
        // 旧口径（0.45 目标、0.7–1.6）把亮场景压暗最多三成（真机「整体很暗」实锤根因）
        float exposure = Math.Clamp(ep.Target / MathF.Max(s.AvgLuma, 0.03f), ep.Floor, ep.Cap);

        // 场景分预设（短板补齐批 2026-12-07）：四档参数组
        float contrast, saturation, localStrength;
        if (s.P95Luma > 0.85f)
        {
            // 高亮场景：天空/灯光过曝防线——曝光收（档位上限）、对比收、饱和收
            exposure = MathF.Min(exposure, ep.BrightCap);
            contrast = 1.05f;
            saturation = 1.08f;
            localStrength = 0.8f; // 高亮场景局部压亮最吃劲，强度给足
        }
        else if (spread < 0.15f)
        {
            // 发灰场景：亮度分布窄——对比重抬、饱和重抬（救回层次）
            contrast = 1.3f;
            saturation = 1.15f;
            localStrength = 0.7f;
        }
        else if (s.AvgLuma < 0.18f)
        {
            // 暗场景：救暗部细节——曝光上限放宽、饱和收（暗部饱和过头发脏）
            exposure = Math.Min(exposure * ep.DarkBoost, ep.DarkCap);
            contrast = 1.15f;
            saturation = 1.06f;
            localStrength = 0.7f;
        }
        else
        {
            // 正常场景：基准参数组
            contrast = Math.Clamp(1.35f - spread, 1.0f, 1.3f);
            saturation = 1.12f;
            localStrength = 0.6f;
        }

        // 峰值亮度：HLG 参考白 203nit×4.93≈1000nit / PQ 4000nit 量级（按标准选，真机定标）；
        // 宿主探到真机峰值（DisplayPeakNitsOverride>0）即覆盖——显示峰值自适应（短板补齐批六刀）
        float peak = AuraDisplayProfile.PeakNitsOverride > 0
            ? AuraDisplayProfile.PeakNitsOverride
            : (std == AuraHdrStandard.Hlg ? 1000f : 4000f);

        // 局部映射强度按档位自适应（短板补齐批六刀）：高端满强度、中端半强度（也吃局部红利，控功耗）、低端关
        float tierLocalScale = tier == AuraTier.HdrFull ? 1f : (tier == AuraTier.HdrGlobal ? 0.5f : 0f);
        return new AuraHdrUniforms(
            Exposure: exposure,
            Contrast: contrast,
            Saturation: saturation,
            PeakNits: peak,
            LocalStrength: localStrength * tierLocalScale,
            Standard: std == AuraHdrStandard.Hlg ? 0f : 1f,
            Gamma: 2.2f);
    }
}

/// <summary>着色器 uniform 包（Aura 层逐帧喂 GPU）。Shoulder=逐通道高光软肩拐点（0=关，
/// 2026-12-08 肉眼调教令：蓝底图表单通道顶格打平实锤，软肩把超拐点通道平滑压回 1）。</summary>
public readonly record struct AuraHdrUniforms(
    float Exposure,
    float Contrast,
    float Saturation,
    float PeakNits,
    float LocalStrength,
    float Standard,
    float Gamma,
    float Shoulder = 0f);
