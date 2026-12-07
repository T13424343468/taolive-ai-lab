namespace TaoLive.Contracts;

/// <summary>错误码（设计书 3.7）。界面按码给预期行为，不吞不编。</summary>
public enum ErrorCode
{
    None = 0,
    ChannelNotFound,      // 频道不存在 → 提示后返回列表
    AllSourcesFailed,     // 该频道全部源尝试失败 → 提示重试，频道进入低频复活重探
    NetworkUnavailable,   // 网络不可用 → 提示检查网络，联网后自动恢复
    ProbeFailed,          // 探活失败 → 静默记入源质量，不打扰用户
    StorageLimited,       // 磁盘满/存储不足 → 已自动清理缓存并降级纯网络播放
    DatabaseCorrupted,    // 数据库损坏已重建 → 如实告知数据已重置，内置频道已恢复
    Internal,             // 未归类内部错误 → 如实上报
}

/// <summary>统一业务异常：错误统一走 TaoLiveException(Code, Message)。</summary>
public sealed class TaoLiveException : Exception
{
    public ErrorCode Code { get; }

    public TaoLiveException(ErrorCode code, string message, Exception? inner = null)
        : base(message, inner) => Code = code;
}

/// <summary>源状态（sources.status）。</summary>
public static class SourceStatus
{
    public const string Ok = "ok";
    public const string Dead = "dead";
    public const string Slow = "slow";
    public const string Unsupported = "unsupported";
    public const string Unknown = "unknown";
}

/// <summary>源类型（sources.source_type）。</summary>
public static class SourceType
{
    public const string Hls = "hls";
    public const string Ts = "ts";
    public const string Mp4 = "mp4";
    public const string Other = "other";
}

/// <summary>探活失败原因分类（source_stats.fail_reason）：永久类判死，可自愈类降频重探。</summary>
public static class FailReason
{
    public const string Timeout = "timeout";
    public const string Dns = "dns";
    public const string Tls = "tls";
    public const string NotFound = "404";
    public const string Format = "format";
    public const string Other = "other";
    /// <summary>假直播：HLS 清单带 #EXT-X-ENDLIST，点播内容伪装直播（测试卡/影片）。
    /// 竞品机制拍板（老板 2026-12-02）：连通再好也不算活源，按永久类清退。</summary>
    public const string FakeLive = "fake_live";

    /// <summary>永久类：连续 N 次失败即拉黑。</summary>
    public static bool IsPermanent(string reason) =>
        reason is NotFound or Format or FakeLive;

    /// <summary>可自愈类：降频重探不轻易拉黑。</summary>
    public static bool IsRecoverable(string reason) =>
        reason is Timeout or Dns or Tls;
}

/// <summary>网络档位（source_stats.net_class）：弱网分档记账，不拖垮正常网评分。</summary>
public static class NetClass
{
    public const string Normal = "normal";
    public const string Weak = "weak";
}

/// <summary>频道来源（channels.origin）。内置频道不允许用户误删，只允许停用。</summary>
public static class ChannelOrigin
{
    public const string Builtin = "builtin";
    public const string Feed = "feed";
    public const string Manual = "manual";
}

/// <summary>订阅源类型（feeds.kind）。内置更新源不可删。</summary>
public static class FeedKind
{
    public const string Builtin = "builtin";
    public const string User = "user";
}

/// <summary>订阅源刷新状态（feeds.last_sync_status）。</summary>
public static class SyncStatus
{
    public const string Pending = "pending";
    public const string Ok = "ok";
    public const string Fail = "fail";
}
