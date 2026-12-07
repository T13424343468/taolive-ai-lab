using TaoAura.Video;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>
/// TaoAura HDR 映射参数模型用例（方案 07-1/07-2 可测部分：档位行为、降级口径、参数钳制）。
/// </summary>
public class AuraHdrModelTests
{
    private static readonly AuraFrameStats NormalScene = new(0.4f, 0.9f, 0.7f);

    [Fact]
    public void DirectOut_ReturnsNull_ZeroCost()
    {
        Assert.Null(AuraHdrModel.Compute(AuraTier.DirectOut, AuraHdrStandard.Hlg, NormalScene)); // 直出档零计算
    }

    [Fact]
    public void SdrEnhance_NoHdrClaiming()
    {
        var u = AuraHdrModel.Compute(AuraTier.SdrEnhance, AuraHdrStandard.Hlg, NormalScene);
        Assert.NotNull(u);
        Assert.Equal(0f, u!.Value.PeakNits);      // SDR 屏无 HDR 峰值（诚实边界）
        Assert.Equal(0f, u.Value.LocalStrength);  // 增强档不做局部映射（功耗预算）
        Assert.True(u.Value.Contrast > 1f);       // 画质增强：对比有抬
    }

    [Fact]
    public void HdrFull_HasLocalMapping()
    {
        var u = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, NormalScene);
        Assert.NotNull(u);
        Assert.True(u!.Value.LocalStrength > 0f); // 局部映射叠加（天空不过曝、人脸不发灰）
        Assert.True(u.Value.PeakNits > 0f);
    }

    [Fact]
    public void HdrGlobal_GlobalOnly()
    {
        var u = AuraHdrModel.Compute(AuraTier.HdrGlobal, AuraHdrStandard.Pq, NormalScene);
        Assert.NotNull(u);
        Assert.True(u!.Value.LocalStrength > 0f); // 全局档局部强度半档（0.5x→0.3），不归零
        Assert.True(u.Value.PeakNits > 0f);
        Assert.Equal(1f, u.Value.Standard);       // PQ 标记位
    }

    [Fact]
    public void Exposure_ClampedForExtremeScenes()
    {
        // 极暗/极亮画面曝光不越钳制界（防跳变）；2026-12-08 沙箱调教令：只救暗不压亮（0.9–1.35，暗场景放宽 1.5）
        var dark = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, new AuraFrameStats(0.01f, 0.1f, 0.05f));
        var bright = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, new AuraFrameStats(0.95f, 1f, 0.98f));
        Assert.NotNull(dark);
        Assert.NotNull(bright);
        Assert.InRange(dark!.Value.Exposure, 0.9f, 1.5f);
        Assert.InRange(bright!.Value.Exposure, 0.9f, 1.35f);
    }

    // —— 场景分预设（短板补齐批 2026-12-07）：暗场景/发灰/高亮/正常四档参数组 ——

    [Fact]
    public void BrightScene_ExposurePulledDown_AntiBlowout()
    {
        // 高亮场景（P95>0.85）：曝光收到 0.95 以下防过曝（调教令：不低于 0.95 防整体压暗），局部强度给足压亮
        var u = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, new AuraFrameStats(0.7f, 1f, 0.95f))!.Value;
        Assert.True(u.Exposure <= 0.95f);
        Assert.True(u.LocalStrength >= 0.8f);
    }

    [Fact]
    public void FlatScene_BoostsContrastAndSaturation()
    {
        // 发灰场景（分布窄 spread<0.15）：对比重抬、饱和重抬
        var u = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, new AuraFrameStats(0.4f, 0.55f, 0.48f))!.Value;
        Assert.True(u.Contrast >= 1.3f);
        Assert.True(u.Saturation >= 1.15f);
    }

    [Fact]
    public void DarkScene_LiftsExposure_TamesSaturation()
    {
        // 暗场景（AvgLuma<0.18）：曝光放宽救细节（调教令上限 1.5），饱和收（暗部饱和过头发脏）
        var u = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, new AuraFrameStats(0.08f, 0.5f, 0.3f))!.Value;
        Assert.True(u.Exposure > 1.35f); // 超出常规 1.35 上限=暗场景放宽生效
        Assert.True(u.Saturation <= 1.1f);
    }

    [Fact]
    public void NormalScene_UsesBaselineGroup()
    {
        // 正常场景：基准参数组（对比 1.0-1.3、饱和 1.12、局部 0.6）
        var u = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, new AuraFrameStats(0.4f, 0.9f, 0.7f))!.Value;
        Assert.InRange(u.Contrast, 1.0f, 1.3f);
        Assert.Equal(1.12f, u.Saturation);
        Assert.Equal(0.6f, u.LocalStrength);
    }

    [Fact]
    public void StandardFlag_FollowsRequestedStandard()
    {
        var hlg = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, NormalScene)!;
        var pq = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Pq, NormalScene)!;
        Assert.Equal(0f, hlg.Value.Standard);
        Assert.Equal(1f, pq.Value.Standard); // HLG 与 PQ 两种标准按设备能力自动选
    }

    // —— 档位独立曝光参数组（2026-12-08 逐帧逐像素调教令：每档完整独立，tuned_*.json 同源）——

    [Fact]
    public void NaturalPreset_ExposureGroup_Independent()
    {
        // 自然档：目标 0.54、上钳 1.2、高亮不另压（bright_cap=1.0）——与标准档钳制不同
        var dark = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg,
            new AuraFrameStats(0.01f, 0.1f, 0.05f), AuraQualityPreset.Natural)!.Value;
        Assert.InRange(dark.Exposure, 0.9f, 1.5f);          // 暗场放宽仍在界内
        var bright = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg,
            new AuraFrameStats(0.55f, 1f, 0.98f), AuraQualityPreset.Natural)!.Value;
        Assert.InRange(bright.Exposure, 0.9f, 1.2f);        // 自然档上钳 1.2
        var brightStd = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg,
            new AuraFrameStats(0.55f, 1f, 0.98f))!.Value;
        Assert.True(brightStd.Exposure <= 0.95f);           // 标准档高亮收 0.95（档位差异实锤）
        Assert.True(bright.Exposure > brightStd.Exposure);  // 自然档高亮不另压（0.98 vs 0.909）
    }

    [Fact]
    public void DefaultPreset_IsStandard_NoBehaviorChange()
    {
        // 缺省档位=标准：与显式传 Standard 逐字段一致（不调=零差异）
        var implicitU = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, NormalScene)!;
        var explicitU = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, NormalScene, AuraQualityPreset.Standard)!;
        Assert.Equal(explicitU.Value, implicitU.Value);
    }
}
