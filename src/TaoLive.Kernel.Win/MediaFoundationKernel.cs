using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using TaoLive.Contracts;
using TaoLive.Playback;

namespace TaoLive.Kernel.Win;

/// <summary>
/// Win 内核适配：系统媒体栈 Windows.Media.Playback（Media Foundation 封装）实现（2026-12-02 落码）。
/// 选型按设计书 4.7「优先系统栈」：包体小、依赖少；实测 HLS 直播流兼容性不足再切 FFmpeg——
/// 接口已锁 IPlayerKernel，换内核只换实现类不动架构。
/// 已知边界：①MF 经 MediaPlayer 无自定义请求头通道（同安卓 MediaPlayer 缺口），防盗链 Referer
/// 场景待真机实测，实锤缺口再按设计书切 FFmpeg；②HEVC 解码走系统硬解，MediaFailed 归因
/// （DECODE 归为解码能力问题，与网络故障分账，不混报）；③逐帧脉冲/取片脉冲 MF 无对应回调，
/// FrameTick/SegmentLoaded 不发（端壳零帧守卫退化为首帧+缓冲双信号，见壳层接线注释）。
/// </summary>
public sealed class MediaFoundationKernel : KernelBase, IPlayerKernel, IPlayerKernelExtensions, IPlaybackSpeedKernel
{
    private readonly object _lock = new();
    private MediaPlayer? _player;
    private AdaptiveMediaSource? _adaptiveSource; // PC对齐批④：自适应源句柄（码率上限钳制挂此）
    private long? _pendingCapBps;                 // PC对齐批④：待套码率上限（源未建时先记账，建源即套）
    private KernelState _state = KernelState.Idle;
    private BufferConfig _config = new();

    public MediaFoundationKernel() : base() { }

    /// <summary>
    /// 端壳接线用：把内核持有的 MediaPlayer 交给 MediaPlayerElement 呈现（Win 交换链口径，
    /// AttachSurfaceAsync 空实现对应）。Load 前为 null；换源会重建实例，端壳在 Playing 态取用。
    /// </summary>
    public MediaPlayer? UnderlyingPlayer => _player;

    public override async Task LoadCoreAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        MediaPlayer player;
        lock (_lock)
        {
            ReleasePlayer();
            player = new MediaPlayer
            {
                AudioCategory = MediaPlayerAudioCategory.Media,
                AutoPlay = false,
                IsLoopingEnabled = false, // 直播不回放；断流自救走 L2 会话层
            };
            _player = player;

            player.MediaOpened += OnMediaOpened;
            player.MediaFailed += OnMediaFailed;
            var session = player.PlaybackSession;
            session.BufferingStarted += OnBufferingStarted;
            session.BufferingEnded += OnBufferingEnded;
            session.PlaybackStateChanged += OnPlaybackStateChanged;

            SetState(KernelState.Buffering);
        }

        // headers 缺口：MF 无请求头通道，见类注释（票类 URL 为完整地址不受影响）。
        // PC对齐批④：优先走 AdaptiveMediaSource（支持 DesiredMaxBitrate 码率上限钳制，对齐电视版
        // ExoPlayerKernel.ApplyMaxVideoBitrate 口径）；创建失败（非自适应流/网络异常）回退
        // CreateFromUri 直连，起播链路不因预建失败中断。
        try
        {
            // CreateFromUriAsync 返回 CreationResult（Status+MediaSource），云测 CS0029 实修。
            var result = await AdaptiveMediaSource.CreateFromUriAsync(new Uri(url));
            if (result.Status == AdaptiveMediaSourceCreationStatus.Success && result.MediaSource is not null)
            {
                var ams = result.MediaSource;
                lock (_lock)
                {
                    if (!ReferenceEquals(_player, player)) return; // 等待期间已被换源/停止清场
                    _adaptiveSource = ams;
                    if (_pendingCapBps is { } cap) ApplyCapCore(ams, cap);
                    player.Source = MediaSource.CreateFromAdaptiveMediaSource(ams);
                }
            }
            else
            {
                lock (_lock)
                {
                    if (!ReferenceEquals(_player, player)) return;
                    _adaptiveSource = null;
                    player.Source = MediaSource.CreateFromUri(new Uri(url));
                }
            }
        }
        catch
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_player, player)) return;
                _adaptiveSource = null;
                player.Source = MediaSource.CreateFromUri(new Uri(url));
            }
        }
    }

    /// <summary>PC对齐批④：画质档码率上限口（对齐电视版 ExoPlayerKernel.ApplyMaxVideoBitrate）。
    /// null=智能档不设限；源未建时先记账，LoadCoreAsync 建源即套；换源后由端壳重套当前档。</summary>
    public void ApplyMaxVideoBitrate(long? capBps)
    {
        lock (_lock)
        {
            _pendingCapBps = capBps;
            try { if (_adaptiveSource is not null) ApplyCapCore(_adaptiveSource, capBps); } catch { }
        }
    }

    /// <summary>PC对齐批④：上限落点——手动档钳 bps；智能档置 uint.MaxValue（等效不设限，兼容 0=无限两种口径）。</summary>
    private static void ApplyCapCore(AdaptiveMediaSource ams, long? capBps)
        => ams.DesiredMaxBitrate = capBps is { } c && c > 0 ? (uint)Math.Min(c, int.MaxValue) : uint.MaxValue;

    public override Task PlayAsync(CancellationToken ct)
    {
        lock (_lock) { try { _player?.Play(); } catch { } }
        return Task.CompletedTask;
    }

    public override Task PauseAsync(CancellationToken ct)
    {
        lock (_lock) { try { _player?.Pause(); SetState(KernelState.Paused); } catch { } }
        return Task.CompletedTask;
    }

    public override Task StopAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            try
            {
                if (_player is not null)
                {
                    _player.Pause();
                    _player.Source = null; // 直播流：清源即复位，防续播旧画面（MF 无独立 Reset 口）
                }
            }
            catch { }
            SetState(KernelState.Idle);
        }
        return Task.CompletedTask;
    }

    public override Task<KernelState> GetStateAsync(CancellationToken ct) => Task.FromResult(_state);

    public override Task<BufferStats> GetBufferStatsAsync(CancellationToken ct)
    {
        long bufferedMs = 0;
        lock (_lock)
        {
            try
            {
                var session = _player?.PlaybackSession;
                if (session is not null)
                {
                    var ranges = session.GetBufferedRanges();
                    if (ranges.Count > 0)
                    {
                        var pos = session.Position;
                        // 取覆盖当前位置的缓冲段末端与位置差（直播水位口径，同 L2 水位账）
                        for (var i = 0; i < ranges.Count; i++)
                        {
                            var r = ranges[i];
                            if (r.Start <= pos && pos <= r.End)
                            {
                                bufferedMs = (long)(r.End - pos).TotalMilliseconds;
                                break;
                            }
                        }
                    }
                }
            }
            catch { }
        }
        return Task.FromResult(new BufferStats { BufferedDurationMs = bufferedMs });
    }

    // ============ IPlayerKernelExtensions（端特有能力） ============

    public Task SetBufferConfigAsync(BufferConfig config, CancellationToken ct)
    {
        _config = config; // MF 无直接水位旋钮；水位账由 L2 会话层按 GetBufferStatsAsync 判定
        return Task.CompletedTask;
    }

    public Task SetTrackAsync(TrackSelection selection, CancellationToken ct) => Task.CompletedTask; // 端特有音轨/字幕：直播场景暂无诉求

    /// <summary>变速追帧口（静默重连极致化批，老板 2026-12-03 拍板 C）：MF PlaybackSession.PlaybackRate
    /// 落地（音调随速率走为 MF 系统口径，追帧档 1.1x 听感可忽略）。无实例返回 false，会话层记账降级。</summary>
    public Task<bool> SetSpeedAsync(float speed, CancellationToken ct)
    {
        lock (_lock)
        {
            try
            {
                var session = _player?.PlaybackSession;
                if (session is null) return Task.FromResult(false);
                session.PlaybackRate = speed;
                return Task.FromResult(true);
            }
            catch { return Task.FromResult(false); }
        }
    }

    public Task AttachSurfaceAsync(IntPtr surfaceHandle) => Task.CompletedTask; // Win 渲染走 MediaPlayerElement 交换链，无需句柄挂面

    public Task DetachSurfaceAsync() => Task.CompletedTask;

    // ============ 事件转发 ============

    private void OnMediaOpened(MediaPlayer sender, object args)
    {
        SetState(KernelState.Playing);
        RaiseFirstFrame(); // MF 无逐帧回调：首帧出画以 MediaOpened 计（真机实测口径，偏乐观待校）
        try { sender.Play(); } catch { } // prepared 后自动起播（同安卓 prepared 闸口径）
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        // HEVC 归因：MF 错误枚举各 SDK 版本命名不一，按枚举文本关键字分账
        // （含 Decoder/Encoding 记解码能力，与网络故障分账不混报）；ErrorMessage 兜底文案。
        var msg = string.IsNullOrWhiteSpace(args.ErrorMessage) ? "media failed" : args.ErrorMessage;
        var errText = args.Error.ToString();
        var isDecoder = errText.Contains("Decoder", StringComparison.OrdinalIgnoreCase)
                        || errText.Contains("Encoding", StringComparison.OrdinalIgnoreCase);
        SetState(KernelState.Error);
        RaiseError(isDecoder ? ErrorCode.NetworkUnavailable : ErrorCode.AllSourcesFailed, msg, isDecoder);
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        var s = sender.PlaybackState;
        if (s == MediaPlaybackState.Playing) SetState(KernelState.Playing);
        else if (s == MediaPlaybackState.Paused) SetState(KernelState.Paused);
        else if (s == MediaPlaybackState.Buffering || s == MediaPlaybackState.Opening) SetState(KernelState.Buffering);
    }

    private void OnBufferingStarted(MediaPlaybackSession sender, object args)
    {
        SetState(KernelState.Buffering);
        RaiseBuffering(new BufferStats { BufferedDurationMs = ReadWatermarkMs() }, true);
    }

    private void OnBufferingEnded(MediaPlaybackSession sender, object args)
    {
        SetState(KernelState.Playing);
        RaiseBuffering(new BufferStats { BufferedDurationMs = ReadWatermarkMs() }, false);
    }

    private long ReadWatermarkMs()
    {
        try
        {
            var session = _player?.PlaybackSession;
            if (session is null) return 0;
            var ranges = session.GetBufferedRanges();
            var pos = session.Position;
            for (var i = 0; i < ranges.Count; i++)
            {
                var r = ranges[i];
                if (r.Start <= pos && pos <= r.End) return (long)(r.End - pos).TotalMilliseconds;
            }
        }
        catch { }
        return 0;
    }

    private void SetState(KernelState s)
    {
        if (_state == s) return;
        _state = s;
    }

    private void ReleasePlayer()
    {
        if (_player is null) return;
        try
        {
            var p = _player;
            p.MediaOpened -= OnMediaOpened;
            p.MediaFailed -= OnMediaFailed;
            var session = p.PlaybackSession;
            session.BufferingStarted -= OnBufferingStarted;
            session.BufferingEnded -= OnBufferingEnded;
            session.PlaybackStateChanged -= OnPlaybackStateChanged;
            p.Source = null;
            if (p is IDisposable d) d.Dispose();
        }
        catch { }
        _player = null;
        _adaptiveSource = null; // PC对齐批④：清场连自适应源句柄一并清，防旧源上限账串台
    }
}
