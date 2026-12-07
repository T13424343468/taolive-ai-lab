using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>FeedRepository：feeds 表（订阅源供给侧账本）。</summary>
public sealed class FeedRepository(Db db) : IFeedRepository
{
    public async Task<FeedEntity?> GetByIdAsync(long feedId, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT feed_id,name,url,kind,format,sync_interval_hours,last_sync_at,last_sync_status,fail_count,enabled FROM feeds WHERE feed_id=@id";
            cmd.Parameters.AddWithValue("@id", feedId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);

    public async Task<FeedEntity?> FindByUrlAsync(string url, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT feed_id,name,url,kind,format,sync_interval_hours,last_sync_at,last_sync_status,fail_count,enabled FROM feeds WHERE url=@u LIMIT 1";
            cmd.Parameters.AddWithValue("@u", url);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);

    public async Task<IReadOnlyList<FeedEntity>> GetAllAsync(CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT feed_id,name,url,kind,format,sync_interval_hours,last_sync_at,last_sync_status,fail_count,enabled FROM feeds ORDER BY feed_id";
            return ReadList(cmd);
        }, ct);

    public async Task<IReadOnlyList<FeedEntity>> GetDueAsync(DateTime now, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            // 到期 = 启用 && (从未成功刷新 || last_sync_at + interval <= now)
            cmd.CommandText = @"SELECT feed_id,name,url,kind,format,sync_interval_hours,last_sync_at,last_sync_status,fail_count,enabled FROM feeds
WHERE enabled=1 AND (last_sync_at IS NULL OR datetime(last_sync_at, '+' || sync_interval_hours || ' hours') <= datetime(@now))";
            cmd.Parameters.AddWithValue("@now", DbMapping.ToIso(now)!);
            return ReadList(cmd);
        }, ct);

    public async Task<long> InsertAsync(FeedEntity e, CancellationToken ct)
        => await db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO feeds(name,url,kind,format,sync_interval_hours,last_sync_at,last_sync_status,fail_count,enabled)
VALUES(@name,@url,@kind,@format,@interval,@last,@status,@fails,@enabled); SELECT last_insert_rowid();";
            Fill(cmd, e);
            return (long)cmd.ExecuteScalar()!;
        }, ct);

    public Task UpdateAsync(FeedEntity e, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"UPDATE feeds SET name=@name,url=@url,kind=@kind,format=@format,sync_interval_hours=@interval,last_sync_at=@last,last_sync_status=@status,fail_count=@fails,enabled=@enabled WHERE feed_id=@id";
            Fill(cmd, e);
            cmd.Parameters.AddWithValue("@id", e.FeedId);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task DeleteAsync(long feedId, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM feeds WHERE feed_id=@id";
            cmd.Parameters.AddWithValue("@id", feedId);
            cmd.ExecuteNonQuery();
        }, ct);

    private static void Fill(SqliteCommand cmd, FeedEntity e)
    {
        cmd.Parameters.AddWithValue("@name", e.Name);
        cmd.Parameters.AddWithValue("@url", e.Url);
        cmd.Parameters.AddWithValue("@kind", e.Kind);
        cmd.Parameters.AddWithValue("@format", e.Format);
        cmd.Parameters.AddWithValue("@interval", e.SyncIntervalHours);
        cmd.Parameters.AddWithValue("@last", (object?)e.LastSyncAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@status", e.LastSyncStatus);
        cmd.Parameters.AddWithValue("@fails", e.FailCount);
        cmd.Parameters.AddWithValue("@enabled", e.Enabled ? 1 : 0);
    }

    internal static FeedEntity Map(SqliteDataReader r) => new()
    {
        FeedId = r.GetInt64(0),
        Name = r.GetString(1),
        Url = r.GetString(2),
        Kind = r.GetString(3),
        Format = r.GetString(4),
        SyncIntervalHours = r.GetInt32(5),
        LastSyncAt = r.IsDBNull(6) ? null : r.GetString(6),
        LastSyncStatus = r.GetString(7),
        FailCount = r.GetInt32(8),
        Enabled = r.GetInt64(9) != 0,
    };

    internal static IReadOnlyList<FeedEntity> ReadList(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        List<FeedEntity> list = [];
        while (r.Read()) list.Add(Map(r));
        return list;
    }
}
