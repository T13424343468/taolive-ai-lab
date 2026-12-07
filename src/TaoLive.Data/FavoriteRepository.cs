using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>FavoriteRepository：favorites 表（幂等增删；频道清理由外键级联）。</summary>
public sealed class FavoriteRepository(Db db) : IFavoriteRepository
{
    public async Task<IReadOnlyList<FavoriteEntity>> GetAllAsync(CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,added_at FROM favorites ORDER BY added_at DESC";
            using var r = cmd.ExecuteReader();
            List<FavoriteEntity> list = [];
            while (r.Read()) list.Add(new FavoriteEntity { ChannelId = r.GetInt64(0), AddedAt = r.GetString(1) });
            return list;
        }, ct);

    public async Task<bool> ExistsAsync(long channelId, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM favorites WHERE channel_id=@id";
            cmd.Parameters.AddWithValue("@id", channelId);
            return (long)cmd.ExecuteScalar()! > 0;
        }, ct);

    public Task AddAsync(long channelId, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO favorites(channel_id,added_at) VALUES(@id,@at)";
            cmd.Parameters.AddWithValue("@id", channelId);
            cmd.Parameters.AddWithValue("@at", DbMapping.NowIso());
            cmd.ExecuteNonQuery();
        }, ct);

    public Task RemoveAsync(long channelId, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM favorites WHERE channel_id=@id";
            cmd.Parameters.AddWithValue("@id", channelId);
            cmd.ExecuteNonQuery();
        }, ct);
}
