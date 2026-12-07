using System;
using AndroidX.Media3.Common.Audio;
using Java.Nio;

namespace TaoAi;

/// <summary>
/// 音频增强处理器（2026-12-05 音频接线班，老板令「全部落完」）：
/// Media3 BaseAudioProcessor 子类，挂 ExoPlayer 音频链（DefaultAudioSink.Builder.SetAudioProcessors）。
/// 48kHz 16bit PCM 进出（同规格，内核契约）；流式对齐、守卫、直通全在 TaoAiAudioStreamCore（纯逻辑可测）。
/// 线程约束：ExoPlayer 单播放线程串行 QueueInput；内核（libtaoai.so TaoAiAudio）为进程单例——
/// 主实例/预装载实例各持本类实例但同一时刻只有一个在播（预装载只 Prepare 不播），串行口径成立。
/// </summary>
public sealed class TaoAiAudioProcessor : BaseAudioProcessor
{
    private readonly TaoAi.Core.TaoAiAudioStreamCore _core;
    private short[] _inScratch = new short[4096];  // QueueInput 读入暂存（按需扩）
    private short[] _outScratch = new short[8192]; // 吐出暂存（按需扩）
    private int _lastRate, _lastChannels;
    private int _recoverTick; // 直通恢复探测节拍账
    private int _silentOutStreak; // 静默输出连击账（有声进/全零出自愈用）

    public TaoAiAudioProcessor()
        : this(TaoAiKernelJni.AudioProcess) { }

    // 内核委托注入口（测试桩用；生产走 JNI 单例）
    internal TaoAiAudioProcessor(TaoAi.Core.TaoAiAudioStreamCore.KernelProcess kernel)
    {
        _core = new TaoAi.Core.TaoAiAudioStreamCore(kernel);
    }

    /// <summary>格式协商：非 48kHz 直通（C3 守卫，返回原格式不变换，播放不受挡）。</summary>
    protected override AudioProcessorAudioFormat OnConfigure(AudioProcessorAudioFormat? inputAudioFormat)
    {
        if (inputAudioFormat is null) throw new ArgumentNullException(nameof(inputAudioFormat));
        _lastRate = inputAudioFormat.SampleRate;
        _lastChannels = inputAudioFormat.ChannelCount;
        _core.Configure(inputAudioFormat.SampleRate, inputAudioFormat.ChannelCount);
        return inputAudioFormat;
    }

    public override void QueueInput(ByteBuffer? input)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));
        // Media3 PCM16 缓冲按本机字节序（契约）：视图字节序随 Order 走，防大小端错读
        input.Order(ByteOrder.NativeOrder()!);
        var view = input.AsShortBuffer();
        int shorts = view.Remaining();
        if (_inScratch.Length < shorts) _inScratch = new short[shorts];
        view.Get(_inScratch, 0, shorts);

        TryRecover();
        // 上界=现有待吐 + 本次输入（直通）+ 一块（对齐处理产出），一次吐净
        int bound = _core.PendingOutput + shorts + TaoAi.Core.TaoAiAudioStreamCore.Hop * Math.Max(_lastChannels, 1) * 2;
        if (_outScratch.Length < bound) _outScratch = new short[bound];

        // 输入峰值（静默输出自愈账 2026-12-05 17:1x）：进得有声、吐得全零且连续 128 次（≈1.3 秒）
        // =内核静默输出实锤，强制永久直通保声——音频增强永不许吃掉声音（稳定性红线）。
        short peakIn = 0;
        for (int i = 0; i < shorts; i++) { var a = Math.Abs((int)_inScratch[i]); if (a > peakIn) peakIn = (short)a; }

        int written = _core.Push(_inScratch.AsSpan(0, shorts), _outScratch);

        if (!_core.Bypass)
        {
            short peakOut = 0;
            for (int i = 0; i < written; i++) { var a = Math.Abs((int)_outScratch[i]); if (a > peakOut) peakOut = (short)a; }
            if (peakIn >= 300 && written > 0 && peakOut == 0)
            {
                if (++_silentOutStreak >= 128)
                {
                    Android.Util.Log.Warn("TaoAiAudio", $"[Aura] 音频增强静默输出实锤自愈：进得有声（峰值={peakIn}）而产出连续 {_silentOutStreak} 次全零，强制永久直通保声");
                    _core.ForceBypass();
                    _silentOutStreak = 0;
                }
            }
            else if (peakIn >= 300)
            {
                _silentOutStreak = 0;
            }
        }

        var outBuf = ReplaceOutputBuffer(written * 2)!;
        if (written > 0)
        {
            outBuf.AsShortBuffer().Put(_outScratch, 0, written);
            outBuf.Position(written * 2); // 视图写只推进视图 position，先同步父 position 再 Flip
            outBuf.Flip(); // 写完 Flip（媒体库契约）：不 Flip 则 getOutput 读不到=静音
        }
        input.Position(input.Limit()); // 消费输入（AudioProcessor 契约）：progressMade 判据靠 input.remaining 前进，不消费=串联链卡死
    }

    /// <summary>流尾收尾：尾帧补零进内核后吐净真实帧数（不足一块的尾样本不丢）。</summary>
    protected override void OnQueueEndOfStream()
    {
        _core.Flush();
        int bound = _core.PendingOutput + 1;
        if (_outScratch.Length < bound) _outScratch = new short[bound];
        int written = _core.Emit(_outScratch);
        if (written > 0)
        {
            var outBuf = ReplaceOutputBuffer(written * 2)!;
            outBuf.AsShortBuffer().Put(_outScratch, 0, written);
            outBuf.Position(written * 2); // 视图写只推进视图 position，先同步父 position 再 Flip
            outBuf.Flip();
        }
        base.OnQueueEndOfStream();
    }

    // 换流清账：基类 OnFlush() 已废弃（绑定实锤 2026-12-05），重写新签名 OnFlush(metadata)
    protected override void OnFlush(AudioProcessorStreamMetadata? streamMetadata)
    {
        _core.Clear();
        base.OnFlush(streamMetadata);
    }

    protected override void OnReset() { _core.Clear(); base.OnReset(); }

    /// <summary>直通恢复探测（内核异步装载晚于首流配置的兜底）：未失败过的直通态每 64 次
    /// QueueInput（≈0.64s@48k/480hop）探一次在班，在班即恢复增强路；失败过永久直通（留痕口径）。</summary>
    private void TryRecover()
    {
        if (!_core.Bypass || _core.EverFailed) return;
        if (++_recoverTick % 64 != 0) return;
        try
        {
            if (TaoAiKernelJni.AudioReady)
            {
                _core.Recover();
                if (!_core.Bypass)
                    Android.Util.Log.Info("TaoAiAudio", "[Aura] 音频增强路恢复（内核在班，直通解除）");
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("TaoAiAudio", $"[Aura] 音频恢复探测异常（保持直通）：{ex.Message}");
        }
    }
}
