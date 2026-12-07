// 兼容面（新写，2026-12-01 加速令）：旧界面层直引的底层类型名保留，实现归新底层。
// MediaCache/竞速源工厂属底层（vc183 代码不复用令）——此处只留界面层读数与接线口，
// 供水位读数恒 null（界面按「清单未换代」口径降级），换票/备清单接线由新底层缓存层承接。
namespace TaoLive.Players;

/// <summary>媒体缓存兼容面：界面层水位读数与备清单接线口（实现归新底层缓存层）。</summary>
public static class MediaCache
{
    /// <summary>备清单解析器（vc165 坏票轮换接线口）：新底层缓存层换装时承接。</summary>
    public static Func<string, Task<System.Collections.Generic.IReadOnlyList<string>?>>? BackupPlaylistResolver;

    /// <summary>未播可播水位（毫秒）：null=清单未换代（界面按 0 计，不回退上一拍账）。</summary>
    public static long? CurrentAheadMs => null;
}

/// <summary>竞速源工厂兼容面：换票接线口（新底层取票器频控自管）。</summary>
public static class RacingDataSourceFactory
{
    /// <summary>坏票轮换器（vc165）：清单 403 换新票，频控由取票器自管。</summary>
    public static Func<string, System.Threading.Tasks.Task<string?>>? TicketReissuer;
}
