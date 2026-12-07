using System;
using TaoAura.Video;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>AI 档位查表与运行时升降档状态机测试（AI增强内置方案 04/05，2026-12-03 实测锚）。</summary>
public class AuraAiTierTests
{
    // —— 三层识别：芯片查表 ——

    [Theory]
    [InlineData("Snapdragon 8 Elite Gen 5")]   // 一加 15T 级旗舰
    [InlineData("Snapdragon 8 Gen 3")]
    [InlineData("MediaTek Dimensity 9400")]
    public void Decide_FlagshipChip_ReturnsS(string soc) =>
        Assert.Equal(AuraAiTier.S, AuraAiTierPolicy.Decide(soc, null, 16L * 1024 * 1024 * 1024, 8));

    [Theory]
    [InlineData("Snapdragon 7 Gen 3")]
    [InlineData("Dimensity 8300")]
    public void Decide_MidrangeChip_ReturnsA(string soc) =>
        Assert.Equal(AuraAiTier.A, AuraAiTierPolicy.Decide(soc, null, 8L * 1024 * 1024 * 1024, 8));

    [Theory]
    [InlineData("MT8168")]   // TCL 50V8G 魅丽珑 T1 级：芯片名认不出，GPU 串兜底
    public void Decide_EntryGpu_ReturnsB(string soc) =>
        Assert.Equal(AuraAiTier.B, AuraAiTierPolicy.Decide(soc, "Mali-G52 MP2", 3L * 1024 * 1024 * 1024, 4));

    // —— 三层识别：GPU 家族归档（芯片名拿不全时） ——

    [Theory]
    [InlineData("Adreno (TM) 750")]
    [InlineData("Immortalis-G925")]
    public void Decide_HighTierGpu_ReturnsS(string gpu) =>
        Assert.Equal(AuraAiTier.S, AuraAiTierPolicy.Decide("unknown-soc", gpu, 12L * 1024 * 1024 * 1024, 8));

    [Fact]
    public void Decide_MidTierGpu_ReturnsA() =>
        Assert.Equal(AuraAiTier.A, AuraAiTierPolicy.Decide("unknown-soc", "Adreno (TM) 640", 8L * 1024 * 1024 * 1024, 8));

    // —— 三层识别：兜底保守档 ——

    [Fact]
    public void Decide_RichFallback_ReturnsA() =>
        Assert.Equal(AuraAiTier.A, AuraAiTierPolicy.Decide(null, null, 8L * 1024 * 1024 * 1024, 8));

    [Fact]
    public void Decide_PoorFallback_ReturnsC() =>
        Assert.Equal(AuraAiTier.C, AuraAiTierPolicy.Decide(null, null, 2L * 1024 * 1024 * 1024, 4));

    [Fact]
    public void Decide_Nothing_ReturnsC() =>
        Assert.Equal(AuraAiTier.C, AuraAiTierPolicy.Decide(null, null, 0, 0));

    // —— 运行时升降档状态机 ——

    [Fact]
    public void Governor_SustainedOverBudget_DowngradesToOff()
    {
        var g = new AuraAiGovernor(budgetMs: 33, window: 8);
        bool changed = false;
        for (int i = 0; i < 8 * AuraAiGovernor.OverStreakToDowngrade; i++)
            changed |= g.RecordFrame(200); // 均值 200ms，远超 33×2
        Assert.True(changed);
        Assert.Equal(AuraAiGovernor.RunLevel.Off, g.Level);
    }

    [Fact]
    public void Governor_SingleSpike_DoesNotDowngrade()
    {
        var g = new AuraAiGovernor(budgetMs: 33, window: 60);
        for (int i = 0; i < 60; i++) g.RecordFrame(10);
        g.RecordFrame(500); // 单帧抖动：均值仍远低于 33×2
        Assert.Equal(AuraAiGovernor.RunLevel.Full, g.Level);
    }

    [Fact]
    public void Governor_Recovery_UpgradesStepwise()
    {
        var g = new AuraAiGovernor(budgetMs: 33, window: 8);
        for (int i = 0; i < 8 * AuraAiGovernor.OverStreakToDowngrade; i++) g.RecordFrame(200);
        Assert.Equal(AuraAiGovernor.RunLevel.Off, g.Level);

        // 窗口先冲干净（8 帧达标，均值回落），再置满连续达标账，一帧即升档（Off→Sd320）
        for (int i = 0; i < 8; i++) g.RecordFrame(5);
        g.SeedOkStreak(AuraAiGovernor.OkStreakToUpgrade - 1);
        bool changed = g.RecordFrame(5);
        Assert.True(changed, $"level={g.Level} mean={g.MeanMs}");
        Assert.Equal(AuraAiGovernor.RunLevel.Sd320, g.Level);
    }

    [Fact]
    public void Governor_DowngradeSteps_AreFullNpu2xSd320Off()
    {
        var g = new AuraAiGovernor(budgetMs: 33, window: 8);
        Assert.True(g.Downgrade());
        Assert.Equal(AuraAiGovernor.RunLevel.Npu2x, g.Level); // 第二档=NPU 2x（2026-12-05 老板令）
        Assert.True(g.Downgrade());
        Assert.Equal(AuraAiGovernor.RunLevel.Sd320, g.Level);
        Assert.True(g.Downgrade());
        Assert.Equal(AuraAiGovernor.RunLevel.Off, g.Level);
        Assert.False(g.Downgrade()); // 已在 Off，原地不动
        Assert.Equal(AuraAiGovernor.RunLevel.Off, g.Level);
    }

    [Fact]
    public void Governor_UpgradeSteps_AreOffSd320Npu2xFull()
    {
        var g = new AuraAiGovernor(budgetMs: 33, window: 8);
        g.Downgrade(); g.Downgrade(); g.Downgrade(); // Full 降到 Off（Level 只读，降到位再验升档）
        Assert.Equal(AuraAiGovernor.RunLevel.Off, g.Level);
        // 从 Off 逐档升：Off→Sd320→Npu2x→Full（与降档链严格互逆）
        Assert.True(g.Upgrade());
        Assert.Equal(AuraAiGovernor.RunLevel.Sd320, g.Level);
        Assert.True(g.Upgrade());
        Assert.Equal(AuraAiGovernor.RunLevel.Npu2x, g.Level);
        Assert.True(g.Upgrade());
        Assert.Equal(AuraAiGovernor.RunLevel.Full, g.Level);
        Assert.False(g.Upgrade()); // 已在 Full，原地不动
    }
}
