using System;
using TaoAura.Video;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>AI 优化站接缝测试（Win 端 AI 落地批 2026-12-04 起 net10.0 可测）：
/// 站关帧直通、内核注入开站、模型资产不可用关站、Dispose 幂等——管线铁律「不吞帧不绕引擎」的站级护栏。
/// 能力独立（老板 2026-12-04 令）：双轨独立记账/独立开关/独立升降档/关轨探测回升的轨级护栏。</summary>
public class AuraAiEnhancerTests
{
    /// <summary>假内核：可编程返回，验证站级状态机（不依赖任何原生件）。</summary>
    private sealed class FakeKernel : INativeAiKernel
    {
        public bool ProcessResult { get; set; } = true;
        public int ProcessCalls { get; private set; }
        public bool InterpolateResult { get; set; } = true;
        public int InterpolateCalls { get; private set; }
        public AuraAiGovernor.RunLevel? LastLevel { get; private set; }
        public int DisposeCalls { get; private set; }
        public Exception? ProcessThrow { get; set; }
        public Exception? InterpolateThrow { get; set; }
        public int ProcessDelayMs { get; set; } // 模拟内核耗时（预热/慢帧）

        public bool ProcessFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, int capW, int capH, out int outW, out int outH)
        {
            ProcessCalls++;
            if (ProcessThrow is not null) throw ProcessThrow;
            if (ProcessDelayMs > 0) System.Threading.Thread.Sleep(ProcessDelayMs);
            outW = srcW; outH = srcH;
            return ProcessResult;
        }

        public bool Interpolate(IntPtr rgbaA, IntPtr rgbaB, int w, int h, float t, IntPtr outBuf, int outBytes)
        {
            InterpolateCalls++;
            if (InterpolateThrow is not null) throw InterpolateThrow;
            return InterpolateResult;
        }

        public bool ApplyLevel(AuraAiGovernor.RunLevel level)
        {
            LastLevel = level;
            return true;
        }

        public void Dispose() => DisposeCalls++;
    }

    [Fact]
    public void Initialize_NullKernel_StationOffAndFramePassthrough()
    {
        using var enhancer = new AuraAiEnhancer();
        enhancer.Initialize(null, null, 0, 4, nativeKernel: null);
        Assert.False(enhancer.Active); // 内核未装载=站关（既有设计：帧直通引擎）
        var ok = enhancer.TryProcessFrame(IntPtr.Zero, 0, 1920, 1080, IntPtr.Zero, 0, 0, 0, out var w, out var h);
        Assert.False(ok);              // 站关=本帧未加工，帧照常交引擎（不吞）
        Assert.Equal(1920, w);         // 出参回原尺寸=直通语义
        Assert.Equal(1080, h);
    }

    [Fact]
    public void Initialize_WithKernel_TierS_StationActiveAndProcesses()
    {
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel();
        enhancer.Initialize("Snapdragon 8 Elite", null, 0, 0, kernel); // 芯片查表=S 档
        Assert.True(enhancer.Active);
        Assert.Equal(AuraAiTier.S, enhancer.Tier);
        var ok = enhancer.TryProcessFrame(IntPtr.Zero, 0, 1280, 720, IntPtr.Zero, 0, 0, 0, out var w, out var h);
        Assert.True(ok);
        Assert.Equal(1280, w);
        Assert.Equal(1, kernel.ProcessCalls);
    }

    [Fact]
    public void KernelRejectsFrame_NoTimeoutAccounting_FrameStillPasses()
    {
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel { ProcessResult = false }; // 内核主动放弃（如首帧预热）
        enhancer.Initialize("Snapdragon 8 Elite", null, 0, 0, kernel);
        var ok = enhancer.TryProcessFrame(IntPtr.Zero, 0, 640, 360, IntPtr.Zero, 0, 0, 0, out _, out _);
        Assert.False(ok);  // 不吞帧：返回 false=本帧未加工，帧照常交引擎
        Assert.True(enhancer.Active); // 内核放弃不计超时账，站不因单帧放弃关站
    }

    [Fact]
    public void OnModelAssetsReady_False_StationOff()
    {
        using var enhancer = new AuraAiEnhancer();
        enhancer.Initialize("Snapdragon 8 Elite", null, 0, 0, new FakeKernel());
        Assert.True(enhancer.Active);
        enhancer.OnModelAssetsReady(ok: false);
        Assert.False(enhancer.Active); // 模型资产不可用=站关，播放不受影响
    }

    [Fact]
    public void Dispose_IdempotentAndReleasesKernel()
    {
        var kernel = new FakeKernel();
        var enhancer = new AuraAiEnhancer();
        enhancer.Initialize("Snapdragon 8 Elite", null, 0, 0, kernel);
        enhancer.Dispose();
        enhancer.Dispose(); // 幂等：二次 Dispose 不抛
        Assert.Equal(1, kernel.DisposeCalls); // 内核只释放一次
        Assert.False(enhancer.Active);
    }

    // —— 能力独立（老板 2026-12-04 令）：双轨护栏 ——

    [Fact]
    public void TierB_BothTracksOn_SrStartsSd320()
    {
        // 六条拍板令（2026-12-04「全档全开」）：B 档不再硬关超分——双轨全开，档位只定超分起步档（Sd320），
        // 起步后各轨按实际帧耗时独立升降（调速器管上下）
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel();
        enhancer.Initialize("TCL 50V8G", "Mali-G52 MP2", 0, 0, kernel); // 实测锚：B 档
        Assert.Equal(AuraAiTier.B, enhancer.Tier);
        Assert.True(enhancer.SrActive);  // 全档全开：超分轨开
        Assert.True(enhancer.FiActive);  // 插帧轨开
        Assert.Equal("Sd320", enhancer.SrLevelText); // 非 S 档超分从 320 档起步（档位只定起步档）
        var sr = enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _);
        Assert.True(sr);   // 喂帧加工照常
        Assert.Equal(1, kernel.ProcessCalls);
        // 插帧轨独立照跑
        var fi = enhancer.TryInterpolate(IntPtr.Zero, IntPtr.Zero, 320, 180, IntPtr.Zero, 0);
        Assert.True(fi);
        Assert.Equal(1, kernel.InterpolateCalls);
    }

    [Fact]
    public void TierC_BothTracksOn_SrStartsSd320()
    {
        // 六条拍板令（2026-12-04「全档全开」）：C 档不再硬关双轨——兜底保守档同样双轨全开，
        // 起步档 Sd320，实际吃不吃得动由调速器按帧耗时独立升降
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel();
        enhancer.Initialize(null, null, 1024L * 1024 * 1024, 2, kernel); // 兜底保守档=C
        Assert.Equal(AuraAiTier.C, enhancer.Tier);
        Assert.True(enhancer.SrActive);
        Assert.True(enhancer.FiActive);
        Assert.Equal("Sd320", enhancer.SrLevelText); // C 档起步档同为 Sd320
        Assert.True(enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _));
        Assert.Equal(1, kernel.ProcessCalls);
        Assert.True(enhancer.TryInterpolate(IntPtr.Zero, IntPtr.Zero, 320, 180, IntPtr.Zero, 0));
        Assert.Equal(1, kernel.InterpolateCalls);
    }

    [Fact]
    public void TierA_SrStartsAtSd320_FiOn()
    {
        using var enhancer = new AuraAiEnhancer();
        enhancer.Initialize("Snapdragon 7 Gen 3", null, 0, 0, new FakeKernel()); // A 档
        Assert.Equal(AuraAiTier.A, enhancer.Tier);
        Assert.True(enhancer.SrActive); // 全吃但超分从 320 档起步
        Assert.True(enhancer.FiActive);
    }

    [Fact]
    public void SrException_KillsSrOnly_FiSurvives()
    {
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel { ProcessThrow = new InvalidOperationException("超分炸了") };
        enhancer.Initialize("Snapdragon 8 Elite", null, 0, 0, kernel); // S 档双轨开
        Assert.True(enhancer.SrActive);
        enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _);
        Assert.False(enhancer.SrActive);  // 超分轨独立关闭
        Assert.True(enhancer.FiActive);   // 插帧轨不陪葬
        Assert.True(enhancer.TryInterpolate(IntPtr.Zero, IntPtr.Zero, 320, 180, IntPtr.Zero, 0));
        Assert.Equal(1, kernel.InterpolateCalls);
    }

    [Fact]
    public void FiException_KillsFiOnly_SrSurvives()
    {
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel { InterpolateThrow = new InvalidOperationException("插帧炸了") };
        enhancer.Initialize("Snapdragon 8 Elite", null, 0, 0, kernel);
        Assert.True(enhancer.FiActive);
        enhancer.TryInterpolate(IntPtr.Zero, IntPtr.Zero, 320, 180, IntPtr.Zero, 0);
        Assert.False(enhancer.FiActive);  // 插帧轨独立关闭
        Assert.True(enhancer.SrActive);   // 超分轨不牵连
        Assert.True(enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _));
        Assert.Equal(1, kernel.ProcessCalls);
    }

    [Fact]
    public void OffTrack_ProbesAfterInterval_AndRecoversAfterStreak()
    {
        // 关轨探测回升护栏（六条拍板令后仍现役）：轨被异常/超预算关掉后，到点探测、
        // 连续达标 ProbeOkStreakToUpgrade 次即回升——兜底不是终态（老板 2026-12-04 拍板口径）。
        // 全档全开后起步无关轨，本用例用异常杀超分轨构造 Off 态。
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel { ProcessThrow = new InvalidOperationException("超分炸了") };
        enhancer.Initialize("TCL 50V8G", "Mali-G52 MP2", 0, 0, kernel); // B 档双轨开
        Assert.False(enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _)); // 异常帧不吞：返回 false 帧直通
        Assert.False(enhancer.SrActive); // 异常杀轨：超分关（插帧不陪葬，见 SrException 用例）
        kernel.ProcessThrow = null;      // 内核缓过来：探测帧可加工
        // 模拟到点：探测间隔常量 5 秒，测试用反射拨 _srLastProbeMs 到过去
        var field = typeof(AuraAiEnhancer).GetField("_srLastProbeMs",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        // 连续 3 次到点探测达标 → 超分轨回升
        for (int i = 0; i < AuraAiEnhancer.ProbeOkStreakToUpgrade; i++)
        {
            field.SetValue(enhancer, Environment.TickCount64 - AuraAiEnhancer.ProbeIntervalMs - 1);
            Assert.True(enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _));
        }
        Assert.True(enhancer.SrActive); // 从 Off 探测回升（老板令「可自动升档」）
        Assert.True(enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _));
        Assert.Equal(AuraAiEnhancer.ProbeOkStreakToUpgrade + 2, kernel.ProcessCalls); // 杀轨 1 + 探测 3 + 回升后 1
    }

    [Fact]
    public void WarmupFirstFrame_Slow_DoesNotFastDowngrade_SteadyStateStillDoes()
    {
        // 预热豁免（老板 2026-12-05 令「闪退与超分无关，保护不得误杀」）：新尺寸首帧=预热账
        // （真机 1080p 首帧 5.7s 实锤），不喂调速器——不触发爆帧快降；稳态慢帧照常降档。
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel { ProcessDelayMs = 700 }; // >20 倍预算线 660ms
        enhancer.Initialize("TCL 50V8G", "Mali-G52 MP2", 0, 0, kernel); // B 档起步 Sd320
        Assert.True(enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _));
        Assert.Equal("Sd320", enhancer.SrLevelText); // 预热首帧再慢也不杀轨
        Assert.True(enhancer.TryProcessFrame(IntPtr.Zero, 0, 320, 180, IntPtr.Zero, 0, 0, 0, out _, out _));
        Assert.Equal("Off", enhancer.SrLevelText);   // 稳态帧仍超 20 倍线=真跟不上，照常降档
        Assert.False(enhancer.SrActive);
        Assert.True(enhancer.FiActive);              // 插帧轨不陪葬
    }

    [Fact]
    public void FiMeanOverBudget_NeverDisables_FiOnly()
    {
        using var enhancer = new AuraAiEnhancer();
        var kernel = new FakeKernel();
        enhancer.Initialize("Snapdragon 8 Elite", null, 0, 0, kernel); // S 档
        Assert.True(enhancer.FiActive);
        // 老板 2026-12-05 令「3 秒内出画的选择下 能插多少是多少」：均值超预算不再关插帧轨，
        // 快内核（均值达标）连续记账 40 帧后双轨仍开——不误降也不误关。
        for (int i = 0; i < 40; i++)
            Assert.True(enhancer.TryInterpolate(IntPtr.Zero, IntPtr.Zero, 320, 180, IntPtr.Zero, 0));
        Assert.True(enhancer.FiActive); // 均值超账已不关轨：能插多少插多少
        Assert.True(enhancer.SrActive);
    }
}
