using TaoAura.Video;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>
/// 画质三档预设用例（2026-12-08 老板定稿令：自然/标准/影院，默认标准）。
/// 2026-12-08 逐帧逐像素调教令：每档=完整独立参数组（100 帧真实直播源寻优 + 肉眼对比图定案）。
/// </summary>
public class AuraQualityPresetTests
{
    private static readonly AuraHdrUniforms Base = new(1.2f, 1.15f, 1.1f, 1000f, 0.6f, 0f, 2.2f);

    [Fact]
    public void Standard_IndependentParameterGroup()
    {
        // 标准档独立参数组（100 帧寻优+肉眼定案，逐帧调教令覆盖旧「现值不动」口径）：
        // 曝光增益减半、对比偏差放大 1.3、饱和抬 1.15、局部半强、gamma 2.0、软肩 0.9
        var u = AuraQualityPresets.Apply(Base, AuraQualityPreset.Standard);
        Assert.Equal(1f + (1.2f - 1f) * 0.5f, u.Exposure);
        Assert.Equal(1f + (1.15f - 1f) * 1.3f, u.Contrast);
        Assert.Equal(1f + (1.1f - 1f) * 1.15f, u.Saturation);
        Assert.Equal(0.3f, u.LocalStrength);              // 0.6×0.5
        Assert.Equal(2.0f, u.Gamma);
        Assert.Equal(0.9f, u.Shoulder);
        Assert.Equal(Base.PeakNits, u.PeakNits);
    }

    [Fact]
    public void Natural_IndependentParameterGroup()
    {
        // 自然档独立参数组（100 帧寻优+肉眼定案）：曝光增益减半、对比偏差放大 1.3、饱和收半、局部关、gamma 2.0、软肩 0.9
        var u = AuraQualityPresets.Apply(Base, AuraQualityPreset.Natural);
        Assert.Equal(1f + (1.2f - 1f) * 0.5f, u.Exposure);    // 曝光增益减半（寻优结论 exp_pull=0.5）
        Assert.Equal(1f + (1.15f - 1f) * 1.3f, u.Contrast);   // 对比偏差放大（contrast_scale=1.3）
        Assert.Equal(1f + (1.1f - 1f) * 0.5f, u.Saturation);  // 饱和收半（sat_scale=0.5）
        Assert.Equal(0f, u.LocalStrength);                    // 局部映射关（local_scale=0）
        Assert.Equal(2.0f, u.Gamma);                          // gamma 2.0（寻优结论）
        Assert.Equal(0.9f, u.Shoulder);                       // 逐通道高光软肩 0.9（蓝底打平实锤后的修法）
        Assert.Equal(Base.PeakNits, u.PeakNits);              // 峰值不动
    }

    [Fact]
    public void Natural_NearNeutral_StaysPutExceptGammaShoulder()
    {
        var neutral = new AuraHdrUniforms(1f, 1f, 1f, 0f, 0f, 0f, 2.2f);
        var u = AuraQualityPresets.Apply(neutral, AuraQualityPreset.Natural);
        Assert.Equal(1f, u.Exposure);        // 1.0 附近不动（方向不变只收幅度）
        Assert.Equal(1f, u.Contrast);
        Assert.Equal(1f, u.Saturation);
        Assert.Equal(0f, u.LocalStrength);
        Assert.Equal(2.0f, u.Gamma);         // 档位 gamma 独立
        Assert.Equal(0.9f, u.Shoulder);      // 档位软肩独立
    }

    [Fact]
    public void Cinema_IndependentParameterGroup()
    {
        // 影院档独立参数组（100 帧寻优+肉眼定案）：曝光增益减半、对比偏差放大 1.15、饱和收 0.85、局部满强、gamma 2.0、软肩 0.9
        var u = AuraQualityPresets.Apply(Base, AuraQualityPreset.Cinema);
        Assert.Equal(1f + (1.2f - 1f) * 0.5f, u.Exposure);
        Assert.Equal(1f + (1.15f - 1f) * 1.15f, u.Contrast);
        Assert.Equal(1f + (1.1f - 1f) * 0.85f, u.Saturation);
        Assert.Equal(Base.LocalStrength, u.LocalStrength);   // 局部满强（local_scale=1.0）
        Assert.Equal(2.0f, u.Gamma);
        Assert.Equal(0.9f, u.Shoulder);
        Assert.Equal(Base.PeakNits, u.PeakNits);
    }

    [Fact]
    public void Cinema_GammaFixed()
    {
        var high = new AuraHdrUniforms(1f, 1f, 1f, 0f, 0f, 0f, 2.55f);
        var u = AuraQualityPresets.Apply(high, AuraQualityPreset.Cinema);
        Assert.Equal(2.0f, u.Gamma); // 档位 gamma 定值，不随输入漂
    }

    [Fact]
    public void Source_FullNeutral_KeepsSignalPath()
    {
        // 源质档（2026-12-08 老板令「关，直出音画」）：加工全关——曝光/对比/饱和/局部/gamma/软肩全中性；
        // 只保留信号必要通路（EOTF 标准、显示峰值随模型，HDR 源不糊）。
        var u = AuraQualityPresets.Apply(Base, AuraQualityPreset.Source);
        Assert.Equal(1f, u.Exposure);
        Assert.Equal(1f, u.Contrast);
        Assert.Equal(1f, u.Saturation);
        Assert.Equal(0f, u.LocalStrength);
        Assert.Equal(1f, u.Gamma);
        Assert.Equal(0f, u.Shoulder);
        Assert.Equal(Base.PeakNits, u.PeakNits);   // 显示峰值保留（信号通路）
        Assert.Equal(Base.Standard, u.Standard);   // EOTF 标准保留（信号通路）
    }

    [Fact]
    public void Source_EnhanceAllZero_DirectOut()
    {
        // 源质档画质增强批（2026-12-08 老板令 21 项）：降噪/锐化/去色带/肤色/黑位/色温全 0=直出。
        var e = AuraQualityPresets.EnhanceOf(AuraQualityPreset.Source);
        Assert.Equal(0f, e.Denoise);
        Assert.Equal(0f, e.Spatial);
        Assert.Equal(0f, e.Sharpen);
        Assert.Equal(0f, e.Deband);
        Assert.Equal(0f, e.SkinProt);
        Assert.Equal(0f, e.Black);
        Assert.Equal(0f, e.TempShift);
    }

    [Fact]
    public void ProcessingPresets_EnhanceActive()
    {
        // 加工三档（自然/标准/影院）：降噪/锐化/去色带在班（>0），黑位与色温不越界。
        foreach (var preset in new[] { AuraQualityPreset.Natural, AuraQualityPreset.Standard, AuraQualityPreset.Cinema })
        {
            var e = AuraQualityPresets.EnhanceOf(preset);
            Assert.True(e.Denoise > 0f, $"{preset} 时域降噪应在班");
            Assert.True(e.Spatial > 0f, $"{preset} 空间降噪应在班");
            Assert.True(e.Sharpen > 0f, $"{preset} 锐化应在班");
            Assert.True(e.Deband > 0f, $"{preset} 去色带应在班");
            Assert.True(e.SkinProt > 0f && e.SkinProt <= 1f, $"{preset} 肤色保护应 in (0,1]");
            Assert.True(e.Black >= 0f && e.Black < 0.1f, $"{preset} 黑位抬离应温和");
            Assert.True(Math.Abs(e.TempShift) < 0.1f, $"{preset} 色温偏移应温和");
        }
    }

    [Fact]
    public void BitrateScale_NoInput_IsOne()
    {
        // ⑲按源码率自适应力度：未灌入=0=系数 1（档位原值），灌入区间内（4~10M）=系数 1。
        Assert.Equal(1f, AuraQualityPresets.BitrateStrengthScale);
        AuraQualityPresets.SetSourceBitrateMbps(6f);
        Assert.Equal(1f, AuraQualityPresets.BitrateStrengthScale);
        AuraQualityPresets.SetSourceBitrateMbps(0f);   // 非正值忽略
        Assert.Equal(6f, AuraQualityPresets.SourceBitrateMbps);
        AuraQualityPresets.SetSourceBitrateMbps(-1f);
        Assert.Equal(6f, AuraQualityPresets.SourceBitrateMbps);
    }

    [Fact]
    public void BitrateScale_LowBitrate_BoostCapped()
    {
        // ⑲：<4M 低码率源压缩痕迹重，力度五项 ×1.3 且逐项封顶 1；黑位/色温为校准偏移量不缩放。
        try
        {
            AuraQualityPresets.SetSourceBitrateMbps(3f);
            Assert.Equal(1.3f, AuraQualityPresets.BitrateStrengthScale);
            var e = AuraQualityPresets.EnhanceScaledOf(AuraQualityPreset.Standard);
            Assert.Equal(0.5f * 1.3f, e.Denoise);
            Assert.Equal(0.35f * 1.3f, e.Spatial);
            Assert.Equal(0.35f * 1.3f, e.Sharpen);
            Assert.Equal(0.6f * 1.3f, e.Deband);
            Assert.Equal(0.6f * 1.3f, e.SkinProt);
            Assert.Equal(0f, e.Black);
            Assert.Equal(0f, e.TempShift);
            // 封顶：任意档位任意力度项 ≤1
            foreach (var preset in new[] { AuraQualityPreset.Natural, AuraQualityPreset.Standard, AuraQualityPreset.Cinema })
            {
                var p = AuraQualityPresets.EnhanceScaledOf(preset);
                Assert.True(p.Denoise <= 1f && p.Spatial <= 1f && p.Sharpen <= 1f && p.Deband <= 1f && p.SkinProt <= 1f, $"{preset} 低码率上调后应封顶 ≤1");
            }
        }
        finally { AuraQualityPresets.SetSourceBitrateMbps(0f); }
    }

    [Fact]
    public void BitrateScale_HighBitrate_Ease()
    {
        // ⑲：>10M 高码率源信息足，力度五项 ×0.8 防过度加工；源质档全 0 乘任何系数仍全 0=直出。
        try
        {
            AuraQualityPresets.SetSourceBitrateMbps(20f);
            Assert.Equal(0.8f, AuraQualityPresets.BitrateStrengthScale);
            var e = AuraQualityPresets.EnhanceScaledOf(AuraQualityPreset.Standard);
            Assert.Equal(0.5f * 0.8f, e.Denoise);
            Assert.Equal(0.35f * 0.8f, e.Spatial);
            Assert.Equal(0.35f * 0.8f, e.Sharpen);
            Assert.Equal(0.6f * 0.8f, e.Deband);
            Assert.Equal(0.6f * 0.8f, e.SkinProt);
            var src = AuraQualityPresets.EnhanceScaledOf(AuraQualityPreset.Source);
            Assert.Equal(0f, src.Denoise);
            Assert.Equal(0f, src.Spatial);
            Assert.Equal(0f, src.Sharpen);
        }
        finally { AuraQualityPresets.SetSourceBitrateMbps(0f); }
    }
}
