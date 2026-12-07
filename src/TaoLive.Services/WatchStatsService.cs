using TaoLive.Contracts;

namespace TaoLive.Services;

/// <summary>
/// 观看习惯统计（设计书 4.3）：按频道聚合累加，不存流水。
/// 常看分 = 频次 × 时长 × 时间衰减（近期权重高），0~100；时间跳变钳制，异常窗口丢弃。
/// </summary>
public sealed class WatchStatsService : IWatchStatsService
{
    private readonly IWatchStatsRepository _repo;
    private readonly TimeProvider _clock;

    /// <summary>单次观看时长上限（秒）：超过视为异常窗口丢弃。</summary>
    public int MaxSingleWatchSeconds { get; set; } = 24 * 3600;
    /// <summary>时间衰减半衰期（天）：30 天半衰。</summary>
    public double HalfLifeDays { get; set; } = 30;

    public WatchStatsService(IWatchStatsRepository repo, TimeProvider? clock = null)
    {
        _repo = repo;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task RecordAsync(long channelId, int watchSeconds, CancellationToken ct)
    {
        // 异常窗口丢弃：负值或超上限不记账（DATA-07 时间跳变钳制同口径）
        if (watchSeconds < 0 || watchSeconds > MaxSingleWatchSeconds)
            return;
        await _repo.RecordWatchAsync(channelId, watchSeconds, ct);

        var stats = await _repo.GetByChannelAsync(channelId, ct);
        if (stats is null)
            return;
        var score = ComputeHabitScore(stats, Now());
        await _repo.UpdateHabitScoreAsync(channelId, score, ct);
    }

    public async Task<IReadOnlyList<long>> GetTopHabitChannelsAsync(int topN, CancellationToken ct)
    {
        var all = await _repo.GetTopHabitAsync(int.MaxValue, ct);
        return all
            .OrderByDescending(s => s.HabitScore)
            .ThenByDescending(s => s.LastWatchedAt)
            .Take(Math.Max(0, topN))
            .Select(s => s.ChannelId)
            .ToList();
    }

    /// <summary>
    /// 常看分 0~100：频次分（40）+ 时长分（40）按时间衰减加权，近期观看权重高。
    /// 时间跳变：last_watched_at 在未来或解析失败按 0 天衰减处理（钳制）。
    /// </summary>
    public double ComputeHabitScore(WatchStatsEntity stats, DateTimeOffset now)
    {
        if (stats.WatchCount <= 0)
            return 0;
        var freqScore = Math.Min(stats.WatchCount, 100) / 100.0 * 40;
        var avgSeconds = stats.WatchCount > 0 ? (double)stats.TotalSeconds / stats.WatchCount : 0;
        var durationScore = Math.Min(avgSeconds, 3600) / 3600.0 * 40;

        var decay = 1.0;
        if (stats.LastWatchedAt is not null && DateTimeOffset.TryParse(stats.LastWatchedAt, out var last))
        {
            var days = (now - last).TotalDays;
            days = Math.Clamp(days, 0, 3650);   // 时间跳变钳制：未来时间按 0 天，久远按 10 年封顶
            decay = Math.Pow(0.5, days / HalfLifeDays);
        }

        var raw = (freqScore + durationScore) * decay;
        return Math.Clamp(raw / 0.8 * 0.8, 0, 100);   // 归一到 0~100
    }

    private DateTimeOffset Now() => _clock.GetUtcNow();
    private string NowText() => Now().ToString("O");
}
