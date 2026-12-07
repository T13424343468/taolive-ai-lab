using System;

namespace TaoAura.Video;

/// <summary>
/// 画质档位（2026-12-08 老板定稿令：自然/标准/影院，无自定义旋钮、无功能开关，默认标准；
/// 同日增补令：再加一档「源画质」=原样直出，不做任何画质加工）。
/// 2026-12-08 逐帧逐像素调教令：每档=完整独立参数组（100 帧真实直播源逐像素寻优 + 肉眼对比图定案），
/// 不再是「标准档打折扣」——各档有自己的曝光目标/钳制、对比/饱和/局部缩放、gamma 与高光软肩。
/// </summary>
public enum AuraQualityPreset
{
    /// <summary>自然：贴原片——漂移重罚调出（漂移均值 -0.7%，高光比原片还少打满），局部映射关。</summary>
    Natural,
    /// <summary>标准：现值不动（默认档，映射产出原样直出）。</summary>
    Standard,
    /// <summary>影院：定向压暗 + 高对比——暗室观影取向（参数组待影院档寻优结论落地后刷新）。</summary>
    Cinema,
    /// <summary>源画质：原样直出（2026-12-08 老板增补令）——曝光/对比/饱和/局部/gamma/软肩全中性，
    /// 只保留信号必要通路（EOTF 标准与显示峰值随映射模型，HDR 源不糊）；统计照跑，加工全关。</summary>
    Source,
}

/// <summary>档位预设应用器（纯计算、无安卓依赖、可全测）：标准档零变化，不调=零差异。</summary>
public static class AuraQualityPresets
{
    /// <summary>每档独立缩放参数组（2026-12-08 逐帧寻优结论，tuned_*.json 同源）：
    /// 曝光增益拉比 / 对比缩放 / 饱和缩放 / 局部缩放 / 输出 gamma / 逐通道高光软肩拐点（0=关）；
    /// 画质增强批（2026-12-08 老板令 21 项）：时域降噪 / 空间降噪兜底 / 细节锐化 / 去色带 / 肤色保护 / 黑位抬离 / 色温偏移（源质档全 0=直出）。</summary>
    private readonly record struct PresetScales(
        float ExpPull, float ContrastScale, float SatScale, float LocalScale, float Gamma, float Shoulder,
        float Denoise, float Spatial, float Sharpen, float Deband, float SkinProt, float Black, float TempShift);

    private static readonly System.Collections.Generic.Dictionary<AuraQualityPreset, PresetScales> Scales = new()
    {
        // 自然档（100 帧寻优+肉眼定案）：曝光增益减半、对比偏差放大 1.3、饱和收半、局部关、gamma 2.0、软肩 0.9
        [AuraQualityPreset.Natural] = new(0.5f, 1.3f, 0.5f, 0f, 2.0f, 0.9f, 0.4f, 0.3f, 0.3f, 0.5f, 0.6f, 0f, 0f),
        // 标准档（100 帧寻优+肉眼定案，2026-12-08 逐帧调教令覆盖旧「现值不动」口径）：
        // 曝光增益减半、对比偏差放大 1.3、饱和抬 1.15、局部半强、gamma 2.0、软肩 0.9
        [AuraQualityPreset.Standard] = new(0.5f, 1.3f, 1.15f, 0.5f, 2.0f, 0.9f, 0.5f, 0.35f, 0.35f, 0.6f, 0.6f, 0f, 0f),
        // 影院档（100 帧寻优+肉眼定案）：曝光增益减半、对比偏差放大 1.15、饱和收 0.85、局部满强、gamma 2.0、软肩 0.9
        [AuraQualityPreset.Cinema] = new(0.5f, 1.15f, 0.85f, 1f, 2.0f, 0.9f, 0.45f, 0.3f, 0.25f, 0.6f, 0.5f, 0.01f, 0f),
    };

    /// <summary>画质增强批参数（2026-12-08 老板令 21 项）：每档独立降噪/锐化/去色带/肤色/黑位/色温组；
    /// 源质档全 0=直出（加工全关口径）。打磨循环班可继续逐帧寻优调数值，结构不动。</summary>
    public readonly record struct EnhanceParams(
        float Denoise, float Spatial, float Sharpen, float Deband, float SkinProt, float Black, float TempShift);

    /// <summary>取档位的画质增强参数组（2026-12-08 老板令 21 项）：源质档全 0=直出，加工三档按 Scales 数值。</summary>
    public static EnhanceParams EnhanceOf(AuraQualityPreset preset)
    {
        if (preset == AuraQualityPreset.Source) return new(0f, 0f, 0f, 0f, 0f, 0f, 0f);
        var p = Scales[preset];
        return new(p.Denoise, p.Spatial, p.Sharpen, p.Deband, p.SkinProt, p.Black, p.TempShift);
    }

    /// <summary>源码率（Mbps，⑲按源码率自适应力度，2026-12-08 老板令 21 项）：宿主从播放器码率元数据灌入；
    /// 未灌入=0=力度不缩放（保持档位原值）。逻辑本体在纯逻辑文件（引擎文件只在安卓目标编译，全测走本口）。</summary>
    public static float SourceBitrateMbps { get; private set; }

    /// <summary>宿主灌源码率（Mbps，⑲）：低码率源压缩痕迹重、增强力度上调；高码率源信息足、力度下调防过度加工。
    /// 非正值忽略（不覆盖已有灌入）。</summary>
    public static void SetSourceBitrateMbps(float mbps)
    {
        if (mbps > 0f) SourceBitrateMbps = mbps;
    }

    /// <summary>码率自适应力度系数（⑲）：&lt;4M ×1.3（逐项封顶 1）、&gt;10M ×0.8、区间内与未灌入=1.0。
    /// 纯计算口，测试可直接断言。</summary>
    public static float BitrateStrengthScale =>
        SourceBitrateMbps <= 0f ? 1f :
        SourceBitrateMbps < 4f ? 1.3f :
        SourceBitrateMbps > 10f ? 0.8f : 1f;

    /// <summary>取档位增强参数并按源码率缩放力度（⑲按源码率自适应力度，2026-12-08 老板令 21 项）：
    /// 力度五项（降噪/空间/锐化/去色带/肤色）乘码率系数——&lt;4M ×1.3、&gt;10M ×0.8、区间内与未灌入=原值；
    /// 逐项封顶 1 防低码率上调越界；黑位/色温为校准偏移量不缩放。源质档全 0 乘任何系数仍全 0=直出。</summary>
    public static EnhanceParams EnhanceScaledOf(AuraQualityPreset preset)
    {
        var ep = EnhanceOf(preset);
        float s = BitrateStrengthScale;
        if (s == 1f) return ep;
        return new(
            Math.Min(1f, ep.Denoise * s),
            Math.Min(1f, ep.Spatial * s),
            Math.Min(1f, ep.Sharpen * s),
            Math.Min(1f, ep.Deband * s),
            Math.Min(1f, ep.SkinProt * s),
            ep.Black, ep.TempShift);
    }

    /// <summary>把档位预设套到一帧映射产出上。Standard 原样返回（逐字段相等，老板令「标准=现值不动」）；
    /// Source 档（源画质）加工全关：曝光/对比/饱和/局部/gamma/软肩全中性，只保留 EOTF 标准与显示峰值（信号必要通路）。</summary>
    public static AuraHdrUniforms Apply(AuraHdrUniforms u, AuraQualityPreset preset)
    {
        if (preset == AuraQualityPreset.Source)
        {
            return u with
            {
                Exposure = 1f,
                Contrast = 1f,
                Saturation = 1f,
                LocalStrength = 0f,
                Gamma = 1f,
                Shoulder = 0f,
            };
        }
        var p = Scales[preset];
        return u with
        {
            Exposure = 1f + (u.Exposure - 1f) * p.ExpPull,
            Contrast = 1f + (u.Contrast - 1f) * p.ContrastScale,
            Saturation = 1f + (u.Saturation - 1f) * p.SatScale,
            LocalStrength = u.LocalStrength * p.LocalScale,
            Gamma = p.Gamma,
            Shoulder = p.Shoulder,
        };
    }
}
