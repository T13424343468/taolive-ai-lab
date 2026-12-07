using TaoAura.Video;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>
/// 逐像素 A/B 对比账用例（2026-12-08 老板令）：指标计算纯逻辑，全测覆盖。
/// </summary>
public class AuraPixelAbTests
{
    [Fact]
    public void IdenticalBuffers_ZeroDiff_InfinitePsnr()
    {
        byte[] a = { 10, 20, 30, 255, 40, 50, 60, 255 };
        var rep = AuraPixelAb.Compare(a, (byte[])a.Clone());
        Assert.Equal(0, rep.MeanAbsDiff);
        Assert.Equal(0, rep.MaxDiff);
        Assert.Equal(double.PositiveInfinity, rep.Psnr);
        Assert.Equal(0, rep.PctChanged);
    }

    [Fact]
    public void KnownDiff_MetricsCorrect()
    {
        // 两像素：差 (3,0,0) 与 (0,0,10) —— 均值差=(3+0+0+0+0+10)/6=13/6
        byte[] a = { 100, 100, 100, 255, 100, 100, 100, 255 };
        byte[] b = { 103, 100, 100, 255, 100, 100, 110, 255 };
        var rep = AuraPixelAb.Compare(a, b);
        Assert.Equal(13.0 / 6.0, rep.MeanAbsDiff, 6);
        Assert.Equal(10, rep.MaxDiff);
        Assert.Equal(100, rep.PctChanged); // 两像素差均 >2，全计变化
    }

    [Fact]
    public void QuantizationNoise_NotCountedAsChanged()
    {
        byte[] a = { 100, 100, 100, 255 };
        byte[] b = { 102, 100, 100, 255 }; // 差 2=量化噪声，不计变化
        var rep = AuraPixelAb.Compare(a, b);
        Assert.Equal(0, rep.PctChanged);
        Assert.True(rep.MeanAbsDiff > 0);
    }

    [Fact]
    public void MismatchedLength_Throws()
    {
        Assert.Throws<ArgumentException>(() => AuraPixelAb.Compare(new byte[4], new byte[8]));
    }

    [Fact]
    public void TakeArmAndReset_Bookkeeping()
    {
        AuraPixelAb.Reset();
        Assert.False(AuraPixelAb.Take());
        AuraPixelAb.Begin(2);
        Assert.True(AuraPixelAb.Take());
        Assert.True(AuraPixelAb.Take());
        Assert.False(AuraPixelAb.Take()); // 抓满即收摊
        AuraPixelAb.Reset();
        Assert.Equal(0, AuraPixelAb.Remaining);
    }
}
