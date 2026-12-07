using System;

namespace TaoAi.Core;

/// <summary>
/// 音频增强流式核心（2026-12-05 音频接线班，老板令「全部落完」）：
/// 块对齐（480 hop）缓冲、进出样本数守卫、失败/非 48k 直通、固定延迟账——纯逻辑无平台依赖，
/// 沙箱 xunit 可测（断言清单 A2/A3/A5/A6 + B3 内核桩口径）。
/// 内核经 <see cref="KernelProcess"/> 委托注入：沙箱用桩，真机由 TaoAiAudioProcessor 接 JNI（libtaoai.so）。
/// 线程约束：单实例串行喂入（与 ExoPlayer 音频处理器播放线程对齐，同 TaoAiKernelJni 单实例口径）。
/// </summary>
public sealed class TaoAiAudioStreamCore
{
    /// <summary>STFT hop（帧数口径，10.67ms@48kHz）：内核按此对齐喂入（taoai_audio.cpp 铁闸）。</summary>
    public const int Hop = 480;

    /// <summary>全频带采样率口径（DFN3 契约）：非此值一律直通。</summary>
    public const int SampleRate = 48000;

    /// <summary>算法延迟（帧数）：DFN3 3 跳 × 480 = 1440 帧 = 32ms@48kHz。
    /// 内核 process() 进出样本对齐（输出[off] 对应输入[off]），本常数仅供 A/V 同步一次性校准（老板令「固定偏移补偿」）。</summary>
    public const int AlgoDelayFrames = 1440;

    /// <summary>内核委托：n=每通道帧数（Hop 整数倍），ch=通道数，pcmIn/pcmOut 均 n*ch 交错样本。
    /// 返回 false=内核拒（降级直通）。实现方保证进出数组等长（B3 铁闸在 JNI 层再验一道）。</summary>
    public delegate bool KernelProcess(short[] pcmIn, int n, int ch, short[] pcmOut);

    private readonly KernelProcess? _kernel;
    private short[] _inFifo = [];   // 待处理输入（交错）
    private short[] _outFifo = [];  // 已处理待吐出（交错）
    private short[] _procBuf = [];  // 内核进出暂存（对齐块）
    private short[] _monoBuf = [];  // 降单声道暂存（多通道块进内核前归一，2026-12-07 通道口径修复）
    private int _inLen, _outLen;
    private int _channels = 1;
    private int _sampleRate;

    /// <summary>直通态：非 48k / 内核不在班 / 内核失败。直通=输入原样吐出，内核零调用。</summary>
    public bool Bypass { get; private set; }

    /// <summary>内核曾失败（失败后永久直通，留痕口径对齐视频路：不吞帧不劣化）。</summary>
    public bool EverFailed { get; private set; }

    /// <summary>失败次数（留痕账；日志节流在内核/宿主层，本账供诊断读数）。</summary>
    public long FailCount { get; private set; }

    /// <summary>直通累计帧数（诊断读数）。</summary>
    public long BypassedFrames { get; private set; }

    /// <summary>内核处理累计帧数（诊断读数）。</summary>
    public long ProcessedFrames { get; private set; }

    /// <summary>内核调用次数（A5 断言读数：直通态必须为 0）。</summary>
    public long KernelCalls { get; private set; }

    public TaoAiAudioStreamCore(KernelProcess? kernel) { _kernel = kernel; }

    /// <summary>配置流格式（ExoPlayer OnConfigure 对应口）：非 48kHz 直通（C3 守卫），格式不变换。
    /// 重配置清空缓冲（换流口径，防旧流样本串新流）。</summary>
    public void Configure(int sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _channels = channels < 1 ? 1 : channels;
        Bypass = sampleRate != SampleRate || _kernel is null;
        Clear();
    }

    /// <summary>解除直通（内核在班后恢复增强路；仅未失败过才可恢复——失败永久直通留痕）。</summary>
    public void Recover()
    {
        if (!EverFailed && _kernel is not null && _sampleRate == SampleRate) Bypass = false;
    }

    /// <summary>强制永久直通（2026-12-05 17:1x 静默输出自愈兜底）：内核在班但产出持续无声时调用——
    /// 置失败账永久直通（不再恢复探测），音频保声优先于增强。纯逻辑，日志由调用方落。</summary>
    public void ForceBypass()
    {
        Bypass = true;
        EverFailed = true;
        Clear();
    }

    /// <summary>清空缓冲（OnFlush/OnReset 对应口）：丢弃未吐出样本，状态账保留（诊断口径）。</summary>
    public void Clear()
    {
        _inLen = 0;
        _outLen = 0;
    }

    /// <summary>待吐出样本数（诊断读数）。</summary>
    public int PendingOutput => _outLen;

    /// <summary>
    /// 喂入交错 PCM（任意块长）：对齐块进内核，产出写入 <paramref name="dst"/>（交错）。
    /// 输出滞后输入至多 Hop-1 帧（不足一个对齐块的部分留在缓冲，Flush 补齐）。
    /// 返回写入 dst 的样本数（≤dst.Length；直通=输入原样，内核零调用）。
    /// </summary>
    public int Push(ReadOnlySpan<short> input, Span<short> dst)
    {
        Append(ref _inFifo, ref _inLen, input);
        if (Bypass)
        {
            // 直通：输入原样进输出队（零内核调用，A5 口径）
            Append(ref _outFifo, ref _outLen, input);
            BypassedFrames += input.Length / Math.Max(_channels, 1);
        }
        else
        {
            ProcessAligned();
        }
        return Emit(dst);
    }

    /// <summary>收尾（OnQueueEndOfStream 对应口）：不足对齐块的尾帧补零进内核，
    /// 只吐真实帧数（补零产出丢弃，总量守恒铁闸）。返回剩余可吐出样本数（调用方再 Emit 取走）。</summary>
    public int Flush()
    {
        int ch = Math.Max(_channels, 1);
        int tail = _inLen / ch; // 不足一块的尾帧
        if (!Bypass && tail > 0)
        {
            int block = Hop * ch;
            Array.Resize(ref _procBuf, block);
            Array.Clear(_procBuf);
            _inFifo.AsSpan(0, _inLen).CopyTo(_procBuf);
            if (ProcessBlock(_procBuf, Hop, ch))
            {
                // 只收真实尾帧产出（补零段产出丢弃）：内核进出对齐口径，输出[0..tail) 对应真实输入
                Append(ref _outFifo, ref _outLen, _procBuf.AsSpan(0, tail * ch));
                ProcessedFrames += tail;
            }
            else
            {
                Append(ref _outFifo, ref _outLen, _procBuf.AsSpan(0, tail * ch)); // 拒收：真实尾帧原样直通
                BypassedFrames += tail;
            }
            _inLen = 0;
        }
        else if (Bypass && tail > 0)
        {
            _inLen = 0; // 直通态尾帧已在 Push 原样吐出，清账
        }
        return _outLen;
    }

    /// <summary>取走待吐出样本（Flush 后余量吐出口）。</summary>
    public int Emit(Span<short> dst)
    {
        int e = Math.Min(_outLen, dst.Length);
        if (e > 0)
        {
            _outFifo.AsSpan(0, e).CopyTo(dst);
            _outFifo.AsSpan(e, _outLen - e).CopyTo(_outFifo);
            _outLen -= e;
        }
        return e;
    }

    /// <summary>对齐块进内核：一次喂入全部整块帧（减少 JNI 往返）；失败整块直通并永久降级。
    /// 通道口径（2026-12-07 真机 11:04 循环崩实锤修复）：此前把总样本数当帧数算块，立体声
    /// (_inLen=960) 算出 samples=1920 &gt; 实际缓冲 960，AsSpan 越界抛 ArgumentOutOfRange——
    /// 异常沿 QueueInput 冲上 ExoPlayer 播放线程被包成 ERROR_CODE_FAILED_RUNTIME_CHECK，
    /// 会话判死重建=真机 250ms 一轮的挂点循环崩。现按每通道帧数对齐；内核单声道口径
    /// （taoai_audio.cpp 单声道契约），立体声降单进内核、产出复制回双道。</summary>
    private void ProcessAligned()
    {
        int ch = Math.Max(_channels, 1);
        int block = Hop * ch;
        while (_inLen >= block)
        {
            int frames = (_inLen / ch / Hop) * Hop; // 每通道整块帧数（Hop 整数倍）
            int samples = frames * ch;
            if (_procBuf.Length < samples) Array.Resize(ref _procBuf, samples);
            _inFifo.AsSpan(0, samples).CopyTo(_procBuf);
            if (Bypass)
            {
                // 本轮内核已失败降级：余块原样直通（A5 口径，内核零调用）
                Append(ref _outFifo, ref _outLen, _procBuf.AsSpan(0, samples));
                BypassedFrames += frames;
            }
            else if (ProcessBlock(_procBuf, frames, ch))
            {
                Append(ref _outFifo, ref _outLen, _procBuf.AsSpan(0, samples));
                ProcessedFrames += frames;
            }
            else
            {
                // 内核拒（含样本数铁闸不符）：整块直通 + 永久降级（A2/A6 口径，不吞帧不劣化）
                Append(ref _outFifo, ref _outLen, _procBuf.AsSpan(0, samples));
                BypassedFrames += frames;
            }
            _inFifo.AsSpan(samples, _inLen - samples).CopyTo(_inFifo);
            _inLen -= samples;
        }
    }

    /// <summary>单块进内核（通道归一口径）：单声道直进；多通道降单声道进内核（内核单声道契约），
    /// 产出复制回各通道。返回 false=内核拒（调用方整块直通）。</summary>
    private bool ProcessBlock(short[] buf, int frames, int ch)
    {
        if (ch == 1) return RunKernel(buf, frames, 1);
        if (_monoBuf.Length < frames) Array.Resize(ref _monoBuf, frames);
        for (int f = 0; f < frames; f++)
        {
            int acc = 0;
            for (int c = 0; c < ch; c++) acc += buf[f * ch + c];
            _monoBuf[f] = (short)(acc / ch);
        }
        if (!RunKernel(_monoBuf, frames, 1)) return false;
        for (int f = 0; f < frames; f++)
            for (int c = 0; c < ch; c++) buf[f * ch + c] = _monoBuf[f];
        return true;
    }

    /// <summary>内核调用包装：失败记账一次（EverFailed 置位后不再进增强路）。
    /// ch=本次喂入通道数（核心保证内核恒收单声道）。</summary>
    private bool RunKernel(short[] buf, int frames, int ch)
    {
        KernelCalls++;
        try
        {
            if (_kernel!(buf, frames, ch, buf)) return true;
        }
        catch (Exception)
        {
            // 内核异常按拒收口径（不外抛不吞帧，直通保播放，留痕在账）
        }
        FailCount++;
        EverFailed = true;
        Bypass = true;
        return false;
    }

    private static void Append(ref short[] fifo, ref int len, ReadOnlySpan<short> data)
    {
        if (data.Length == 0) return;
        if (fifo.Length < len + data.Length) Array.Resize(ref fifo, Math.Max(len + data.Length, fifo.Length * 2));
        data.CopyTo(fifo.AsSpan(len));
        len += data.Length;
    }
}
