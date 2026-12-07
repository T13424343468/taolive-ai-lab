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
        Assert.Equal(0f, u!.Value.LocalStrength); // 中端 GPU 只开全局映射，控功耗
        Assert.True(u.Value.PeakNits > 0f);
        Assert.Equal(1f, u.Value.Standard);       // PQ 标记位
    }

    [Fact]
    public void Exposure_ClampedForExtremeScenes()
    {
        // 极暗/极亮画面曝光不越钳制界（防跳变）
        var dark = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, new AuraFrameStats(0.01f, 0.1f, 0.05f));
        var bright = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, new AuraFrameStats(0.95f, 1f, 0.98f));
        Assert.NotNull(dark);
        Assert.NotNull(bright);
        Assert.InRange(dark!.Value.Exposure, 0.7f, 1.6f);
        Assert.InRange(bright!.Value.Exposure, 0.7f, 1.6f);
    }

    [Fact]
    public void StandardFlag_FollowsRequestedStandard()
    {
        var hlg = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Hlg, NormalScene)!;
        var pq = AuraHdrModel.Compute(AuraTier.HdrFull, AuraHdrStandard.Pq, NormalScene)!;
        Assert.Equal(0f, hlg.Value.Standard);
        Assert.Equal(1f, pq.Value.Standard); // HLG 与 PQ 两种标准按设备能力自动选
    }
}
