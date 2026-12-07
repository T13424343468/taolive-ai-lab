using System;
using TaoAi.Core;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>
/// 音频流式核心断言（2026-12-05 音频接线班，断言清单 A2/A3/A5/A6 + B3 内核桩口径）：
/// 内核以桩注入（回声/拒收可控），验证块对齐、样本数守卫、开关直通、失败降级——
/// A1（STFT/iSTFT 往返）与 A4（ERB 归一化状态机）为原生 DSP 项（taoai_audio.cpp），
/// C# 无原生库不可测，x86 冒烟已过（CONVERT_LOG.md），真机云测对表。
/// </summary>
public class TaoAiAudioStreamCoreTests
{
    private static bool Echo(short[] pcmIn, int n, int ch, short[] pcmOut)
    {
        Array.Copy(pcmIn, pcmOut, n * ch); // 回声桩：原样透传（进出严格等样本）
        return true;
    }

    [Fact]
    public void A2_样本数守卫_内核拒收即整块直通并永久降级()
    {
        var core = new TaoAiAudioStreamCore((inPcm, n, ch, outPcm) => false); // 内核恒拒
        core.Configure(48000, 1);
        var input = new short[480 * 3];
        for (int i = 0; i < input.Length; i++) input[i] = (short)(i % 251);
        var dst = new short[input.Length + 480];
        int written = core.Push(input, dst);
        // 拒收不吞帧：输入原样吐出；失败账 +1；永久直通
        Assert.Equal(input.Length, written);
        Assert.Equal(input, dst.AsSpan(0, written).ToArray());
        Assert.True(core.EverFailed);
        Assert.True(core.Bypass);
        Assert.Equal(1, core.FailCount);
        // 后续喂入不再进内核（KernelCalls 不再增长）
        long callsBefore = core.KernelCalls;
        core.Push(new short[480], new short[480]);
        Assert.Equal(callsBefore, core.KernelCalls);
    }

    [Fact]
    public void A3_固定延迟补偿_回声桩下输出与输入逐样本对齐()
    {
        // 内核 process() 进出样本对齐（输出[off] 对应输入[off]），核心分块不得引入额外偏移；
        // AlgoDelayFrames=1440 为 A/V 同步常数（一次性校准，不随时钟漂移）
        var core = new TaoAiAudioStreamCore(Echo);
        core.Configure(48000, 1);
        Assert.Equal(1440, TaoAiAudioStreamCore.AlgoDelayFrames);
        var rnd = new Random(20261205);
        var all = new short[480 * 10 + 137]; // 任意块长（含不足一块尾帧）
        for (int i = 0; i < all.Length; i++) all[i] = (short)rnd.Next(-32768, 32767);
        var emitted = new System.Collections.Generic.List<short>();
        int off = 0;
        while (off < all.Length)
        {
            int len = Math.Min(512, all.Length - off); // 非对齐块长（ExoPlayer 实况口径）
            var dst = new short[len + 960];
            int w = core.Push(all.AsSpan(off, len).ToArray(), dst);
            emitted.AddRange(dst.AsSpan(0, w).ToArray());
            off += len;
        }
        // 已吐出部分必须与输入逐样本对齐（无偏移无重排）
        for (int i = 0; i < emitted.Count; i++)
            Assert.Equal(all[i], emitted[i]);
        // Flush 补齐尾帧后总量守恒（进出样本数严格一致铁闸）
        var tail = new short[all.Length - emitted.Count + 480];
        core.Flush();
        int rest = core.Emit(tail);
        emitted.AddRange(tail.AsSpan(0, rest).ToArray());
        Assert.Equal(all.Length, emitted.Count);
        for (int i = 0; i < emitted.Count; i++)
            Assert.Equal(all[i], emitted[i]);
    }

    [Fact]
    public void A5_开关直通_直通态内核零调用()
    {
        int calls = 0;
        var core = new TaoAiAudioStreamCore((inPcm, n, ch, outPcm) => { calls++; return Echo(inPcm, n, ch, outPcm); });
        core.Configure(44100, 2); // 非 48k：直通（C3 守卫）
        var input = new short[2048];
        var dst = new short[4096];
        int written = core.Push(input, dst);
        Assert.Equal(input.Length, written);
        Assert.Equal(input, dst.AsSpan(0, written).ToArray());
        Assert.Equal(0, calls); // 直通路径内核零调用（零开销口径）
        Assert.Equal(input.Length / 2, core.BypassedFrames);
        // 内核不在班（null）同样直通
        var core2 = new TaoAiAudioStreamCore(null);
        core2.Configure(48000, 1);
        int w2 = core2.Push(input, dst);
        Assert.Equal(input.Length, w2);
    }

    [Fact]
    public void A6_失败留痕_异常与拒收都记账且不外抛()
    {
        var core = new TaoAiAudioStreamCore((inPcm, n, ch, outPcm) => throw new InvalidOperationException("桩异常"));
        core.Configure(48000, 1);
        var input = new short[480];
        var dst = new short[960];
        int written = core.Push(input, dst); // 异常按拒收口径，不外抛不吞帧
        Assert.Equal(480, written);
        Assert.Equal(input, dst.AsSpan(0, 480).ToArray());
        Assert.Equal(1, core.FailCount);
        Assert.True(core.EverFailed);
        Assert.True(core.Bypass);
    }

    [Fact]
    public void B3_块对齐_不足一块的输入留在缓冲不进内核()
    {
        var core = new TaoAiAudioStreamCore(Echo);
        core.Configure(48000, 1);
        var dst = new short[4096];
        int w = core.Push(new short[479], dst); // 不足一块：不进内核，无可吐出
        Assert.Equal(0, w);
        Assert.Equal(0, core.KernelCalls);
        w = core.Push(new short[1], dst); // 补满 480：整块进内核
        Assert.Equal(480, w);
        Assert.Equal(1, core.KernelCalls);
    }

    [Fact]
    public void 重配置清空缓冲_防旧流样本串新流()
    {
        var core = new TaoAiAudioStreamCore(Echo);
        core.Configure(48000, 1);
        core.Push(new short[100], new short[1000]); // 留 100 帧在缓冲
        core.Configure(48000, 1); // 重配置（换流）
        Assert.Equal(0, core.PendingOutput);
    }

    [Fact]
    public void C1_立体声对齐块_总样本数不再当帧数_不再越界()
    {
        // 2026-12-07 真机 11:04 循环崩回归：立体声 _inLen=960 时旧算法把总样本当帧数，
        // 算出 samples=1920 > 实际缓冲 960，AsSpan 越界抛 ArgumentOutOfRange——异常沿
        // QueueInput 冲上 ExoPlayer 播放线程被包成 ERROR_CODE_FAILED_RUNTIME_CHECK，
        // 会话判死重建=真机 250ms 一轮挂点循环崩。修复后同输入必须正常进出。
        var core = new TaoAiAudioStreamCore(Echo);
        core.Configure(48000, 2);
        var dst = new short[8192];
        int w = core.Push(new short[960], dst); // 恰好一个立体声对齐块（480 帧×2 道）
        Assert.Equal(960, w);  // 回声桩：进出严格等样本
        Assert.Equal(1, core.KernelCalls);
        // 连续多块+零碎块混合（ExoPlayer 实况口径）不再抛
        var dst2 = new short[8192];
        w = core.Push(new short[512], dst2);  // 不足一块：留缓冲
        Assert.Equal(0, w);
        w = core.Push(new short[1408], dst2); // 凑满 3 块（1920 样本）
        Assert.Equal(1920, w);
    }

    [Fact]
    public void C2_立体声降单进内核_产出复制回双道_总量守恒()
    {
        int seenN = 0, seenCh = 0;
        var core = new TaoAiAudioStreamCore((inPcm, n, ch, outPcm) =>
        {
            seenN = n; seenCh = ch;
            Array.Copy(inPcm, outPcm, n * ch); // 回声口径
            return true;
        });
        core.Configure(48000, 2);
        var input = new short[960 * 3]; // 3 块立体声
        for (int i = 0; i < input.Length; i++) input[i] = (short)((i * 7) % 1000);
        var dst = new short[input.Length + 960];
        int written = core.Push(input, dst);
        Assert.Equal(1, seenCh);            // 内核恒收单声道（taoai_audio.cpp 单声道契约）
        Assert.Equal(1440, seenN);          // 每通道帧数（一次喂入全部整块帧口径），非总样本数 2880
        Assert.Equal(input.Length, written); // 总量守恒铁闸
        // 每帧双道同值=降单均值（回声桩下输出帧=输入帧均值复制回双道）
        for (int f = 0; f < input.Length / 2; f++)
        {
            short mean = (short)((input[f * 2] + input[f * 2 + 1]) / 2);
            Assert.Equal(mean, dst[f * 2]);
            Assert.Equal(mean, dst[f * 2 + 1]);
        }
    }
}
