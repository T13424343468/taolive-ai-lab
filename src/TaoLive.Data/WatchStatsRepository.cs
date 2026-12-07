using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>WatchStatsRepository：watch_stats 按频道聚合（不存流水），习惯预热取 Top N。</summary>
public sealed class WatchStatsRepository(Db db) : IWatchStatsRepository
{
    public async Task<WatchStatsEntity?> GetByChannelAsync(long channelId, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,watch_count,total_seconds,last_watched_at,habit_score,updated_at FROM watch_stats WHERE channel_id=@id";
            cmd.Parameters.AddWithValue("@id", channelId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);

    public async Task<IReadOnlyList<WatchStatsEntity>> GetTopHabitAsync(int topN, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,watch_count,total_seconds,last_watched_at,habit_score,updated_at FROM watch_stats ORDER BY habit_score DESC LIMIT @n";
            cmd.Parameters.AddWithValue("@n", topN);
            return ReadList(cmd);
        }, ct);

    public Task RecordWatchAsync(long channelId, int seconds, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            // 聚合累加：无行则建行；habit_score 由上层重算（L0 不含业务规则）。
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO watch_stats(channel_id,watch_count,total_seconds,last_watched_at,habit_score,updated_at)
VALUES(@id,1,@sec,@now,0,@now)
ON CONFLICT(channel_id) DO UPDATE SET watch_count=watch_count+1,total_seconds=total_seconds+@sec,last_watched_at=@now,updated_at=@now";
            cmd.Parameters.AddWithValue("@id", channelId);
            cmd.Parameters.AddWithValue("@sec", seconds);
            cmd.Parameters.AddWithValue("@now", DbMapping.NowIso());
            cmd.ExecuteNonQuery();
        }, ct);

    public Task UpdateHabitScoreAsync(long channelId, double habitScore, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            // 上层重算习惯分后回写；频道无聚合行时补建（保证预热 Top N 可查）。
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO watch_stats(channel_id,watch_count,total_seconds,last_watched_at,habit_score,updated_at)
VALUES(@id,0,0,NULL,@score,@now)
ON CONFLICT(channel_id) DO UPDATE SET habit_score=@score,updated_at=@now";
            cmd.Parameters.AddWithValue("@id", channelId);
            cmd.Parameters.AddWithValue("@score", habitScore);
            cmd.Parameters.AddWithValue("@now", DbMapping.NowIso());
            cmd.ExecuteNonQuery();
        }, ct);

    internal static WatchStatsEntity Map(SqliteDataReader r) => new()
    {
        ChannelId = r.GetInt64(0),
        WatchCount = r.GetInt64(1),
        TotalSeconds = r.GetInt64(2),
        LastWatchedAt = r.IsDBNull(3) ? null : r.GetString(3),
        HabitScore = r.GetDouble(4),
        UpdatedAt = r.GetString(5),
    };

    internal static IReadOnlyList<WatchStatsEntity> ReadList(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        List<WatchStatsEntity> list = [];
        while (r.Read()) list.Add(Map(r));
        return list;
    }
}
