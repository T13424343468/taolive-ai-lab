namespace TaoLive.Contracts;

// ============ 对外 DTO（L4 契约载荷，界面层只见这些） ============

public sealed record ChannelInfo(
    long ChannelId,
    string Name,
    string? ShortName,
    string Category,
    string? LogoPath,
    string Origin,
    bool Enabled,
    bool IsFavorite);

public sealed record SourceInfo(
    long SourceId,
    string Url,
    string SourceType,
    string? Headers,
    string Status,
    double QualityScore,
    int Priority,
    /// <summary>取票方式（DB ticket_kind 同名口径：direct/ysp_ckey/…；空=direct）。vc8 主链切换：取票闸按此分流。</summary>
    string? TicketKind = null,
    /// <summary>源名字（老板令 12-02 19:2x「源能不能取名字」）：官方源/湖南CDN 等；空=未取名（界面按主机族兜底）。</summary>
    string? Label = null);

public sealed record EpgProgram(
    long ChannelId,
    DateTime StartTime,
    DateTime EndTime,
    string Title,
    string? Description);

public sealed record FeedInfo(
    long FeedId,
    string Name,
    string Url,
    string Kind,
    string Format,
    int SyncIntervalHours,
    string? LastSyncAt,
    string LastSyncStatus,
    int FailCount,
    bool Enabled);

public sealed record ChannelDetail(
    ChannelInfo Channel,
    IReadOnlyList<SourceInfo> Sources,
    EpgProgram? CurrentProgram,
    bool IsFavorite);

// ============ 内核 DTO（L1） ============

public enum KernelState { Idle, Buffering, Playing, Paused, Ended, Error }

public enum PlaybackState { Idle, Loading, Playing, Recovering, Error }

public sealed class BufferStats
{
    /// <summary>当前缓冲水位（毫秒）。</summary>
    public long BufferedDurationMs { get; set; }
    /// <summary>当前缓冲字节数。</summary>
    public long BufferedBytes { get; set; }
    /// <summary>近期吞吐率（字节/秒，滑动窗口）。</summary>
    public double ThroughputBytesPerSecond { get; set; }
    /// <summary>读数通道是否真实上报（三备弱灌判定口径，老板 12-02 令）：false=内核无读数（未就绪/已释放），
    /// 会话层未上报不判弱灌；true 且水位 0=上报真实 0，判弱灌（半死源不报错但没水）。</summary>
    public bool HasReading { get; set; } = true;
    /// <summary>当前播放位置绝对时刻（历元毫秒，PROGRAM-DATE-TIME 口径；null=清单无 PDT 或未就绪）。
    /// 对帧对准锚点（对帧精度批，老板 2026-12-04 令「进来对准，秒内」）：换屏/重连/换线按此时刻
    /// 寻位续播，不按水位估算——水位估不准 CDN 时差，PDT 是内容本身的绝对时刻。</summary>
    public long? PositionPdtMs { get; set; }
}

public sealed class BufferConfig
{
    /// <summary>起播水位（毫秒）：缓冲达到即出画。</summary>
    public long StartPlaybackWatermarkMs { get; set; } = 1200;
    /// <summary>持续播放水位（毫秒）：低于则再缓冲。</summary>
    public long OngoingWatermarkMs { get; set; } = 30000;
    /// <summary>缓冲上限（毫秒），防内存无界；0=不限制（内核转 int.MaxValue + 内存软顶兜底）。</summary>
    public long MaxBufferMs { get; set; } = 120000;
}

public sealed class TrackSelection
{
    public string? AudioTrackId { get; set; }
    public string? SubtitleTrackId { get; set; }
}

// ============ 事件载荷（设计书 3.6，主线程派发约定见各事件注释） ============

public sealed class FirstFrameEventArgs : EventArgs
{
    /// <summary>从装载调用到首帧上屏的耗时（毫秒）——出画快度量点。</summary>
    public long RenderLatencyMs { get; init; }
}

/// <summary>视频真实宽高（老板 2026-12-02 令接线）：内核探得即报，端壳按真实比例适配画面。</summary>
public sealed class VideoSizeEventArgs : EventArgs
{
    public int Width { get; init; }
    public int Height { get; init; }
}

public sealed class KernelErrorEventArgs : EventArgs
{
    public ErrorCode Code { get; init; } = ErrorCode.Internal;
    public string Message { get; init; } = "";
    /// <summary>流为 HEVC 且解码能力不足时置 true，错误归因不与网络故障混报。</summary>
    public bool IsDecoderCapabilityIssue { get; init; }
    /// <summary>内部渲染类归因（判死改真，老板 2026-12-06 令）：解码/渲染/音轨/DRM 类错误=本机内部问题，
    /// 不与源/网络断联混报——会话层据此不进冷却账、不进致命连击账、不触发换屏/换线/换源自救。</summary>
    public bool IsInternalRender { get; init; }
}

public sealed class BufferingEventArgs : EventArgs
{
    public BufferStats Stats { get; init; } = new();
    public bool IsBuffering { get; init; }
}

public sealed class SessionEventArgs : EventArgs
{
    public PlaybackState OldState { get; init; }
    public PlaybackState NewState { get; init; }
    public string Reason { get; init; } = "";
}

public sealed class PlaybackStateChangedEventArgs : EventArgs
{
    public PlaybackState OldState { get; init; }
    public PlaybackState NewState { get; init; }
    public string Reason { get; init; } = "";
}

public sealed class SourceSwitchedEventArgs : EventArgs
{
    public long ChannelId { get; init; }
    public SourceInfo? OldSource { get; init; }
    public SourceInfo NewSource { get; init; } = new(0, "", SourceType.Hls, null, SourceStatus.Ok, 0, 0);
    /// <summary>切换原因：user_manual / probe_fail / stream_broken / preheat_hit 等。</summary>
    public string Reason { get; init; } = "";
}

public sealed class PlaybackErrorEventArgs : EventArgs
{
    public long ChannelId { get; init; }
    public ErrorCode Code { get; init; }
    public string Message { get; init; } = "";
}

public sealed class ProbeResultEventArgs : EventArgs
{
    public long SourceId { get; init; }
    public bool Success { get; init; }
    public int? LatencyMs { get; init; }
    public string? FailReason { get; init; }
}

/// <summary>断流自救原因（L2 内部）。</summary>
public enum RecoveryReason
{
    KernelError,
    ReadTimeout,
    ConsecutiveBadSegments,
    NetworkSwitch,
}
