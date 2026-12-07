using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>PlayHistoryRepository：play_history。每频道仅保留最新一条（Upsert 内实现），支持「上次台」与续播。</summary>
public sealed class PlayHistoryRepository(Db db) : IPlayHistoryRepository
{
    public async Task<PlayHistoryEntity?> GetLatestAsync(CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT record_id,channel_id,played_at,position_seconds FROM play_history ORDER BY played_at DESC, record_id DESC LIMIT 1";
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);

    public async Task<PlayHistoryEntity?> GetLatestByChannelAsync(long channelId, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT record_id,channel_id,played_at,position_seconds FROM play_history WHERE channel_id=@id ORDER BY played_at DESC, record_id DESC LIMIT 1";
            cmd.Parameters.AddWithValue("@id", channelId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);

    public Task UpsertAsync(long channelId, long positionSeconds, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            // 每频道仅保留最新一条：先删旧行再插入（同事务）。
            using var tx = c.BeginTransaction();
            using (var del = c.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM play_history WHERE channel_id=@id";
                del.Parameters.AddWithValue("@id", channelId);
                del.ExecuteNonQuery();
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO play_history(channel_id,played_at,position_seconds) VALUES(@id,@at,@pos)";
                cmd.Parameters.AddWithValue("@id", channelId);
                cmd.Parameters.AddWithValue("@at", DbMapping.NowIso());
                cmd.Parameters.AddWithValue("@pos", positionSeconds);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }, ct);

    internal static PlayHistoryEntity Map(SqliteDataReader r) => new()
    {
        RecordId = r.GetInt64(0),
        ChannelId = r.GetInt64(1),
        PlayedAt = r.GetString(2),
        PositionSeconds = r.GetInt64(3),
    };
}
