using TaoLive.Contracts;

namespace TaoLive.Playback;

/// <summary>
/// 可测试内核：不依赖平台解码器，按脚本模拟装载/出画/错误/缓冲，
/// 供单元与集成测试注入（真实内核在端壳工程，真机编译）。
/// </summary>
public sealed class FakeKernel : KernelBase, IPlayerKernelExtensions, IDecoderCapacity, IPlaybackSpeedKernel, IPreloadCapableKernel
{
    private KernelState _state = KernelState.Idle;
    private BufferStats _stats = new();
    private BufferConfig _config = new();

    /// <summary>脚本化行为：Load 时延迟（毫秒）后自动出画；null 表示模拟失败。</summary>
    public int? LoadDelayMs { get; set; } = 0;
    public bool FailOnLoad { get; set; }
    public bool FailIsDecoderIssue { get; set; }
    public Func<string, Task>? OnLoad { get; set; }

    public BufferConfig CurrentConfig => _config;
    public string? LastLoadedUrl { get; private set; }
    public int LoadCount { get; private set; }
    public int StopCount { get; private set; }

    /// <summary>读数注入口（三备弱灌判定测试）：HasReading=false 模拟未上报，水位 0=上报真实 0。</summary>
    public BufferStats Stats { get => _stats; set => _stats = value; }

    /// <summary>解码器并发实例上限（三备机型降级测试注入；探不到按 3 兜底口径）。</summary>
    public int DecoderInstanceCap { get; set; } = 3;

    // ============ 变速追帧（拍板 C 测试账） ============

    /// <summary>变速支持账：false=内核不支持（会话层记一次后不再尝试）。</summary>
    public bool SpeedSupported { get; set; } = true;
    /// <summary>变速调用流水（升速/回速断言用）。</summary>
    public List<float> SpeedLog { get; } = new();

    public Task<bool> SetSpeedAsync(float speed, CancellationToken ct)
    {
        if (!SpeedSupported) return Task.FromResult(false);
        SpeedLog.Add(speed);
        return Task.FromResult(true);
    }

    // ============ 预装载（拍板 A 测试账） ============

    /// <summary>预装载支持账：false=模拟不支持预装载（会话层走先停后建降级）。</summary>
    public bool PreloadCapable { get; set; }
    public bool PreloadSucceeds { get; set; } = true;
    public int PreloadCount { get; private set; }
    public int ActivateCount { get; private set; }
    public int DiscardCount { get; private set; }
    public string? LastPreloadUrl { get; private set; }

    public Task<bool> PreloadAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        PreloadCount++;
        LastPreloadUrl = url;
        return Task.FromResult(PreloadCapable && PreloadSucceeds);
    }

    public Task<bool> ActivatePreloadedAsync(CancellationToken ct)
    {
        ActivateCount++;
        if (PreloadCapable && PreloadSucceeds) { LastLoadedUrl = LastPreloadUrl; _state = KernelState.Playing; RaiseFirstFrame(); }
        return Task.FromResult(PreloadCapable && PreloadSucceeds);
    }

    public Task DiscardPreloadedAsync() { DiscardCount++; return Task.CompletedTask; }

    public override Task<KernelState> GetStateAsync(CancellationToken ct) => Task.FromResult(_state);
    public override Task<BufferStats> GetBufferStatsAsync(CancellationToken ct) => Task.FromResult(_stats);

    public override Task LoadCoreAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        LastLoadedUrl = url;
        LoadCount++;
        if (FailOnLoad)
        {
            _state = KernelState.Error;
            RaiseError(ErrorCode.Internal, "fake load failure", FailIsDecoderIssue);
            throw new TaoLiveException(ErrorCode.Internal, "fake load failure");
        }
        _state = KernelState.Buffering;
        return LoadDelayMs is int d && d > 0
            ? Task.Delay(d, ct).ContinueWith(_ => { _state = KernelState.Playing; RaiseFirstFrame(); }, ct)
            : Task.Run(() => { _state = KernelState.Playing; RaiseFirstFrame(); }, ct);
    }

    public override Task PlayAsync(CancellationToken ct) { _state = KernelState.Playing; return Task.CompletedTask; }
    public override Task PauseAsync(CancellationToken ct) { _state = KernelState.Paused; return Task.CompletedTask; }
    public override Task StopAsync(CancellationToken ct) { StopCount++; _state = KernelState.Idle; return Task.CompletedTask; }

    public Task SetBufferConfigAsync(BufferConfig config, CancellationToken ct)
    {
        _config = config;
        return Task.CompletedTask;
    }

    public Task SetTrackAsync(TrackSelection selection, CancellationToken ct) => Task.CompletedTask;

    public Task AttachSurfaceAsync(IntPtr surfaceHandle) => Task.CompletedTask;

    public Task DetachSurfaceAsync() => Task.CompletedTask;

    /// <summary>测试辅助：模拟断流错误。</summary>
    public void SimulateError(string message = "stream broken", bool decoderIssue = false)
        => RaiseError(ErrorCode.Internal, message, decoderIssue);

    /// <summary>测试辅助：模拟缓冲变化。</summary>
    public void SimulateBuffering(long bufferedMs, bool isBuffering)
    {
        _stats = new BufferStats { BufferedDurationMs = bufferedMs };
        RaiseBuffering(_stats, isBuffering);
    }
}
