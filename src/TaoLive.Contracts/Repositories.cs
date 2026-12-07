namespace TaoLive.Contracts;

// ============ L0 数据访问接口（逐表仓储，唯一读写入口） ============
// L0 是唯一能碰 SQLite 的地方；写入口串行化（内部写队列），WAL 模式，读并发不受限。
// 层内纪律：不含业务规则（判死、评分在上层）；写失败重试与磁盘满降级在 L0 统一处理。

public interface IChannelRepository
{
    Task<ChannelEntity?> GetByIdAsync(long channelId, CancellationToken ct);
    Task<IReadOnlyList<ChannelEntity>> GetByCategoryAsync(string category, CancellationToken ct);
    Task<ChannelEntity?> FindByNameAsync(string normalizedName, CancellationToken ct);   // 归一合并用
    Task<IReadOnlyList<ChannelEntity>> GetPageAsync(int offset, int limit, CancellationToken ct);
    Task<long> InsertAsync(ChannelEntity e, CancellationToken ct);
    Task UpdateAsync(ChannelEntity e, CancellationToken ct);
    Task SetEnabledAsync(long channelId, bool enabled, CancellationToken ct);            // 内置频道只停用不删
}

public interface IFeedRepository
{
    Task<FeedEntity?> GetByIdAsync(long feedId, CancellationToken ct);
    Task<FeedEntity?> FindByUrlAsync(string url, CancellationToken ct);
    Task<IReadOnlyList<FeedEntity>> GetAllAsync(CancellationToken ct);
    Task<IReadOnlyList<FeedEntity>> GetDueAsync(DateTime now, CancellationToken ct);     // 到期待刷新
    Task<long> InsertAsync(FeedEntity e, CancellationToken ct);
    Task UpdateAsync(FeedEntity e, CancellationToken ct);
    Task DeleteAsync(long feedId, CancellationToken ct);                                  // 内置源由上层拒绝删除
}

public interface ISourceRepository
{
    Task<SourceEntity?> GetByIdAsync(long sourceId, CancellationToken ct);
    Task<SourceEntity?> FindByUrlAsync(string url, CancellationToken ct);                // URL 去重
    Task<IReadOnlyList<SourceEntity>> GetByChannelAsync(long channelId, CancellationToken ct);
    Task<IReadOnlyList<SourceEntity>> GetDueForProbeAsync(DateTime dueBefore, int limit, CancellationToken ct);
    Task<long> InsertAsync(SourceEntity e, CancellationToken ct);
    Task UpdateStatusAsync(long sourceId, string status, double qualityScore, CancellationToken ct);
    Task SetBlacklistedAsync(long sourceId, bool blacklisted, CancellationToken ct);
    Task SetTicketKindAsync(long sourceId, string kind, CancellationToken ct);           // 探活行为复核改判取票方式
    Task SetLabelAsync(long sourceId, string label, CancellationToken ct);               // 源名字（老板令 12-02 19:2x）：种子回补/改名
    Task DeleteAsync(long sourceId, CancellationToken ct);                                // 订阅源清理失效源用
}

public interface IChannelSourceRepository
{
    Task<IReadOnlyList<ChannelSourceEntity>> GetByChannelAsync(long channelId, CancellationToken ct);
    Task<IReadOnlyList<ChannelSourceEntity>> GetBySourceAsync(long sourceId, CancellationToken ct);
    Task LinkAsync(long channelId, long sourceId, int priority, CancellationToken ct);    // 幂等
    Task UnlinkAsync(long channelId, long sourceId, CancellationToken ct);
    Task SetPriorityAsync(long channelId, long sourceId, int priority, CancellationToken ct);
    Task ReplaceChannelSourcesAsync(long channelId, IReadOnlyList<(long sourceId, int priority)> links, CancellationToken ct);
}

public interface ISourceStatsRepository
{
    Task InsertAsync(SourceStatsEntity e, CancellationToken ct);
    Task<IReadOnlyList<SourceStatsEntity>> GetRecentAsync(long sourceId, int count, CancellationToken ct);
    /// <summary>保留策略：仅保留每源最近 100 条，写入前检查、超出滚动清理。</summary>
    Task TrimAsync(long sourceId, int keep, CancellationToken ct);
}

public interface IWatchStatsRepository
{
    Task<WatchStatsEntity?> GetByChannelAsync(long channelId, CancellationToken ct);
    Task<IReadOnlyList<WatchStatsEntity>> GetTopHabitAsync(int topN, CancellationToken ct);  // 习惯预热取 Top N
    Task RecordWatchAsync(long channelId, int seconds, CancellationToken ct);                // 聚合累加，不存流水
    /// <summary>习惯分落库（L3 算分后写入；契约增补 2026-12-01，主班定版）。</summary>
    Task UpdateHabitScoreAsync(long channelId, double habitScore, CancellationToken ct);
}

public interface IFavoriteRepository
{
    Task<IReadOnlyList<FavoriteEntity>> GetAllAsync(CancellationToken ct);
    Task<bool> ExistsAsync(long channelId, CancellationToken ct);
    Task AddAsync(long channelId, CancellationToken ct);                                     // 幂等
    Task RemoveAsync(long channelId, CancellationToken ct);
}

public interface IPlayHistoryRepository
{
    Task<PlayHistoryEntity?> GetLatestAsync(CancellationToken ct);                           // 「上次台」恢复
    Task<PlayHistoryEntity?> GetLatestByChannelAsync(long channelId, CancellationToken ct);  // 续播位置
    Task UpsertAsync(long channelId, long positionSeconds, CancellationToken ct);            // 每频道仅保留最新一条
}

public interface ISettingRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct);
    Task SetAsync(string key, string? value, CancellationToken ct);                          // 幂等
    Task<IReadOnlyList<SettingEntity>> GetAllAsync(CancellationToken ct);
}

public interface ISourceProbeQueueRepository
{
    Task<IReadOnlyList<SourceProbeQueueEntity>> GetDueAsync(DateTime now, int limit, CancellationToken ct);
    Task EnqueueAsync(long sourceId, string dueAt, int priority, CancellationToken ct);      // 幂等
    Task DequeueAsync(long sourceId, CancellationToken ct);
    Task SetFailStreakAsync(long sourceId, int failStreak, CancellationToken ct);
}

public interface IUserPrefRepository
{
    Task<string?> GetAsync(string prefKey, CancellationToken ct);
    Task SetAsync(string prefKey, string jsonValue, CancellationToken ct);
}

public interface IResourceRepository
{
    Task<ResourceEntity?> GetByKeyAsync(string resKey, CancellationToken ct);
    Task UpsertAsync(ResourceEntity e, CancellationToken ct);
    Task<IReadOnlyList<ResourceEntity>> GetAllAsync(CancellationToken ct);
}

public interface IEpgRepository
{
    Task<IReadOnlyList<EpgEntity>> GetByChannelAsync(long channelId, DateTime from, DateTime to, CancellationToken ct);
    Task<EpgEntity?> GetCurrentAsync(long channelId, DateTime now, CancellationToken ct);    // 正在播的节目
    /// <summary>整频道替换写入（幂等，UNIQUE(channel_id,start_time,title) 去重，含滚动清理：仅保留当前时刻之后及最近 24 小时内条目）。</summary>
    Task ReplaceChannelAsync(long channelId, IReadOnlyList<EpgEntity> programs, CancellationToken ct);
}

/// <summary>数据库生命周期：完整性检查、建表迁移、损坏重建（4.6 兜底）。</summary>
public interface IDatabaseInitializer
{
    /// <summary>启动完整性检查；无库/损坏则重建并返回 true（调用方负责灌种子）。</summary>
    Task<bool> EnsureDatabaseAsync(CancellationToken ct);
    /// <summary>灌内置频道种子（随包资源），幂等。</summary>
    Task SeedBuiltinAsync(CancellationToken ct);
}
