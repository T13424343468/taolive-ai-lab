using Android.Media;
using Android.Views;
using Java.Lang;
using TaoLive.Contracts;
using TaoLive.Playback;

namespace TaoLive.Kernel.Android;

/// <summary>
/// 安卓内核适配：框架 MediaPlayer 实现（选型记录 2026-12-01）。
/// Media3/ExoPlayer 官方 NuGet 绑定包（Xamarin.Media3.*）在 nuget.org 无货（实测 NotFound），
/// 按设计书 4.7「优先系统栈」原则落 MediaPlayer；接口已锁 IPlayerKernel，后续换 ExoPlayer 只换实现类。
/// 已知边界：MediaPlayer 不支持自定义请求头（防盗链 Referer/UA 场景为缺口，换 ExoPlayer 时补）；
/// HEVC 解码走设备硬解，解码失败经 OnError 归因（Unsupported 归为解码能力问题）。
/// </summary>
public sealed class MediaPlayerKernel : KernelBase, IPlayerKernel, IPlayerKernelExtensions
{
    private MediaPlayer? _player;
    private readonly object _lock = new();
    private KernelState _state = KernelState.Idle;
    private BufferConfig _config = new();
    private long _lastBufferedPercent;
    private volatile bool _prepared; // prepared 闸：PrepareAsync 是异步的，prepared 前 Start/Pause 必抛 IllegalStateException（真机 2026-12-01 18:08 实锤：每次起播必炸→好源被误判全线路不可达）

    public override Task LoadCoreAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        lock (_lock)
        {
            ReleasePlayer();
            var player = new MediaPlayer();
            _player = player;
            player.SetAudioAttributes(new AudioAttributes.Builder()!
                .SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Movie)!.Build()!);
            player.SetDataSource(url);   // headers 缺口：MediaPlayer 无请求头通道，见类注释
            player.SetOnPreparedListener(new PreparedListener(this));
            player.SetOnInfoListener(new InfoListener(this));
            player.SetOnErrorListener(new ErrorListener(this));
            player.SetOnBufferingUpdateListener(new BufferingListener(this));
            player.SetOnCompletionListener(new CompletionListener(this));
            if (_surfaceHandle != IntPtr.Zero)
            {
                var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(_surfaceHandle, global::Android.Runtime.JniHandleOwnership.DoNotTransfer);
                try { if (surface is not null) player.SetSurface(surface); } catch { }
            }
            SetState(KernelState.Buffering);
            _prepared = false; // 新一轮装载：prepared 闸复位，OnPrepared 回调放行
            player.PrepareAsync();
        }
        return Task.CompletedTask;
    }

    public override Task PlayAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            // prepared 闸：未 prepared 不抢跑 Start（PreparedListener 回调里会自动 Start），
            // 抢跑=IllegalStateException→会话误判源死连环换线（真机 18:08 死循环根因）
            if (_prepared) { try { _player?.Start(); SetState(KernelState.Playing); } catch { } }
        }
        return Task.CompletedTask;
    }

    public override Task PauseAsync(CancellationToken ct)
    {
        lock (_lock) { if (_prepared) { try { _player?.Pause(); SetState(KernelState.Paused); } catch { } } }
        return Task.CompletedTask;
    }

    public override Task StopAsync(CancellationToken ct)
    {
        lock (_lock) { ReleasePlayer(); SetState(KernelState.Idle); }
        return Task.CompletedTask;
    }

    public override Task<KernelState> GetStateAsync(CancellationToken ct)
        => Task.FromResult(_state);

    public override Task<BufferStats> GetBufferStatsAsync(CancellationToken ct)
        => Task.FromResult(new BufferStats
        {
            // MediaPlayer 只给百分比水位，毫秒水位换算在端壳按直播时长近似；吞吐率不可得，抖动检测降级用百分比
            BufferedDurationMs = _lastBufferedPercent,
            BufferedBytes = _lastBufferedPercent,
            ThroughputBytesPerSecond = -1,
        });

    public Task SetBufferConfigAsync(BufferConfig config, CancellationToken ct)
    {
        _config = config;   // MediaPlayer 无起播水位接口，配置生效于换 ExoPlayer 后；如实降级
        return Task.CompletedTask;
    }

    public Task SetTrackAsync(TrackSelection selection, CancellationToken ct) => Task.CompletedTask;

    // ---- 输出面（端特有能力）：壳层持 Surface 生命周期，内核只 attach/detach ----
    private IntPtr _surfaceHandle;

    /// <summary>接输出面：传入 Surface 句柄；起播前挂面，换台重挂不重建设置。</summary>
    public Task AttachSurfaceAsync(IntPtr surfaceHandle)
    {
        _surfaceHandle = surfaceHandle;
        lock (_lock)
        {
            if (_player is not null && surfaceHandle != IntPtr.Zero)
            {
                // 壳层传入的是 Android.Views.Surface 的 Java 对象指针，还原包装（壳层持有所有权，不转移）
                var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(surfaceHandle, global::Android.Runtime.JniHandleOwnership.DoNotTransfer);
                try { if (surface is not null) _player.SetSurface(surface); }
                catch { /* 挂面失败走错误沿自救 */ }
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>摘输出面：换源/换台/退出前必调，防黑屏花屏。重复 detach 无害。</summary>
    public Task DetachSurfaceAsync()
    {
        _surfaceHandle = IntPtr.Zero;
        lock (_lock) { try { _player?.SetSurface(null); } catch { } }
        return Task.CompletedTask;
    }

    // ---- 回调桥接（监听器独立内嵌类，避免在托管类上直挂 Java 接口） ----

    private sealed class PreparedListener : Java.Lang.Object, MediaPlayer.IOnPreparedListener
    {
        private readonly MediaPlayerKernel _owner;
        public PreparedListener(MediaPlayerKernel owner) => _owner = owner;

        public void OnPrepared(MediaPlayer? mp)
        {
            _owner._prepared = true; // prepared 闸放行：此后 Start/Pause 合法
            _owner.SetState(KernelState.Buffering);
            mp?.Start();
            _owner.SetState(KernelState.Playing);
        }
    }

    private sealed class InfoListener : Java.Lang.Object, MediaPlayer.IOnInfoListener
    {
        private readonly MediaPlayerKernel _owner;
        public InfoListener(MediaPlayerKernel owner) => _owner = owner;

        public bool OnInfo(MediaPlayer? mp, MediaInfo what, int extra)
        {
            if (what == MediaInfo.VideoRenderingStart)
                _owner.RaiseFirstFrame();                            // 出画时刻（出画快度量点）
            else if (what == MediaInfo.BufferingStart)
            {
                _owner.SetState(KernelState.Buffering);
                _owner.RaiseBuffering(new BufferStats { BufferedDurationMs = _owner._lastBufferedPercent }, true);
            }
            else if (what == MediaInfo.BufferingEnd)
            {
                _owner.SetState(KernelState.Playing);
                _owner.RaiseBuffering(new BufferStats { BufferedDurationMs = _owner._lastBufferedPercent }, false);
            }
            return true;
        }
    }

    private sealed class ErrorListener : Java.Lang.Object, MediaPlayer.IOnErrorListener
    {
        private readonly MediaPlayerKernel _owner;
        public ErrorListener(MediaPlayerKernel owner) => _owner = owner;

        public bool OnError(MediaPlayer? mp, MediaError what, int extra)
        {
            // 解码类错误归因：Unsupported 归为解码能力问题（HEVC 场景），不与网络故障混报
            bool decoderIssue = what == MediaError.Unsupported;
            _owner.SetState(KernelState.Error);
            _owner.RaiseError(Contracts.ErrorCode.Internal, $"MediaPlayer error: {what}", decoderIssue);
            return true;
        }
    }

    private sealed class BufferingListener : Java.Lang.Object, MediaPlayer.IOnBufferingUpdateListener
    {
        private readonly MediaPlayerKernel _owner;
        public BufferingListener(MediaPlayerKernel owner) => _owner = owner;

        public void OnBufferingUpdate(MediaPlayer? mp, int percent)
        {
            _owner._lastBufferedPercent = percent;
            _owner.RaiseBuffering(new BufferStats { BufferedDurationMs = percent, BufferedBytes = percent }, false);
        }
    }

    private sealed class CompletionListener : Java.Lang.Object, MediaPlayer.IOnCompletionListener
    {
        private readonly MediaPlayerKernel _owner;
        public CompletionListener(MediaPlayerKernel owner) => _owner = owner;

        public void OnCompletion(MediaPlayer? mp)
        {
            _owner.SetState(KernelState.Ended);
            // 直播流 Ended 视为断流信号，交会话层自救
            _owner.RaiseError(Contracts.ErrorCode.Internal, "live stream ended unexpectedly");
        }
    }

    private void SetState(KernelState s) => _state = s;

    private void ReleasePlayer()
    {
        if (_player is null) return;
        _prepared = false; // 释放即落闸：旧实例句柄不可再 Start/Pause
        try { _player.Stop(); } catch { }
        try { _player.Release(); } catch { }
        _player = null;
    }
}
