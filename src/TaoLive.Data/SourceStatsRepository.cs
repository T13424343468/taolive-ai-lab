using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>SourceStatsRepository：source_stats 流水表。保留策略：每源仅留最近 100 条（TrimAsync）。</summary>
public sealed class SourceStatsRepository(Db db) : ISourceStatsRepository
{
    public const int KeepPerSource = 100;

    public async Task InsertAsync(SourceStatsEntity e, CancellationToken ct)
        => await db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO source_stats(source_id,check_at,success,latency_ms,fail_reason,net_class,speed_kbps)
VALUES(@s,@at,@ok,@lat,@reason,@net,@speed)";
            cmd.Parameters.AddWithValue("@s", e.SourceId);
            cmd.Parameters.AddWithValue("@at", string.IsNullOrEmpty(e.CheckAt) ? DbMapping.NowIso() : e.CheckAt);
            cmd.Parameters.AddWithValue("@ok", e.Success ? 1 : 0);
            cmd.Parameters.AddWithValue("@lat", (object?)e.LatencyMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@reason", (object?)e.FailReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@net", e.NetClass);
            cmd.Parameters.AddWithValue("@speed", (object?)e.SpeedKbps ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }, ct);

    public async Task<IReadOnlyList<SourceStatsEntity>> GetRecentAsync(long sourceId, int count, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT stat_id,source_id,check_at,success,latency_ms,fail_reason,net_class,speed_kbps FROM source_stats WHERE source_id=@s ORDER BY check_at DESC, stat_id DESC LIMIT @n";
            cmd.Parameters.AddWithValue("@s", sourceId);
            cmd.Parameters.AddWithValue("@n", count);
            return ReadList(cmd);
        }, ct);

    public Task TrimAsync(long sourceId, int keep, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"DELETE FROM source_stats WHERE source_id=@s AND stat_id NOT IN
(SELECT stat_id FROM source_stats WHERE source_id=@s ORDER BY check_at DESC, stat_id DESC LIMIT @k)";
            cmd.Parameters.AddWithValue("@s", sourceId);
            cmd.Parameters.AddWithValue("@k", keep);
            cmd.ExecuteNonQuery();
        }, ct);

    internal static IReadOnlyList<SourceStatsEntity> ReadList(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        List<SourceStatsEntity> list = [];
        while (r.Read()) list.Add(new SourceStatsEntity
        {
            StatId = r.GetInt64(0),
            SourceId = r.GetInt64(1),
            CheckAt = r.GetString(2),
            Success = r.GetInt64(3) != 0,
            LatencyMs = r.IsDBNull(4) ? null : r.GetInt32(4),
            FailReason = r.IsDBNull(5) ? null : r.GetString(5),
            NetClass = r.GetString(6),
            SpeedKbps = r.IsDBNull(7) ? null : r.GetDouble(7),
        });
        return list;
    }
}
