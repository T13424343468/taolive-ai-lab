using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>ChannelSourceRepository：channel_sources 关联表（联合主键，Link 幂等）。</summary>
public sealed class ChannelSourceRepository(Db db) : IChannelSourceRepository
{
    public async Task<IReadOnlyList<ChannelSourceEntity>> GetByChannelAsync(long channelId, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,source_id,priority FROM channel_sources WHERE channel_id=@ch ORDER BY priority";
            cmd.Parameters.AddWithValue("@ch", channelId);
            return ReadList(cmd);
        }, ct);

    public async Task<IReadOnlyList<ChannelSourceEntity>> GetBySourceAsync(long sourceId, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,source_id,priority FROM channel_sources WHERE source_id=@s";
            cmd.Parameters.AddWithValue("@s", sourceId);
            return ReadList(cmd);
        }, ct);

    public Task LinkAsync(long channelId, long sourceId, int priority, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO channel_sources(channel_id,source_id,priority) VALUES(@ch,@s,@p)
ON CONFLICT(channel_id,source_id) DO UPDATE SET priority=excluded.priority";
            cmd.Parameters.AddWithValue("@ch", channelId);
            cmd.Parameters.AddWithValue("@s", sourceId);
            cmd.Parameters.AddWithValue("@p", priority);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task UnlinkAsync(long channelId, long sourceId, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM channel_sources WHERE channel_id=@ch AND source_id=@s";
            cmd.Parameters.AddWithValue("@ch", channelId);
            cmd.Parameters.AddWithValue("@s", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task SetPriorityAsync(long channelId, long sourceId, int priority, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE channel_sources SET priority=@p WHERE channel_id=@ch AND source_id=@s";
            cmd.Parameters.AddWithValue("@p", priority);
            cmd.Parameters.AddWithValue("@ch", channelId);
            cmd.Parameters.AddWithValue("@s", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task ReplaceChannelSourcesAsync(long channelId, IReadOnlyList<(long sourceId, int priority)> links, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var tx = c.BeginTransaction();
            using (var del = c.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM channel_sources WHERE channel_id=@ch";
                del.Parameters.AddWithValue("@ch", channelId);
                del.ExecuteNonQuery();
            }
            foreach (var (sourceId, priority) in links)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR REPLACE INTO channel_sources(channel_id,source_id,priority) VALUES(@ch,@s,@p)";
                cmd.Parameters.AddWithValue("@ch", channelId);
                cmd.Parameters.AddWithValue("@s", sourceId);
                cmd.Parameters.AddWithValue("@p", priority);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }, ct);

    internal static IReadOnlyList<ChannelSourceEntity> ReadList(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        List<ChannelSourceEntity> list = [];
        while (r.Read()) list.Add(new ChannelSourceEntity
        {
            ChannelId = r.GetInt64(0),
            SourceId = r.GetInt64(1),
            Priority = r.GetInt32(2),
        });
        return list;
    }
}
