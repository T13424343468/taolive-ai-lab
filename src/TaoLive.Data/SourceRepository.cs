using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>SourceRepository：sources 表（URL 去重键，重定向最终地址不回写保持稳定）。</summary>
public sealed class SourceRepository(Db db) : ISourceRepository
{
    private const string Col = "source_id,url,source_type,headers,origin_feed_id,status,quality_score,blacklisted,last_check_at,created_at,ticket_kind,label";

    public async Task<SourceEntity?> GetByIdAsync(long sourceId, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT {Col} FROM sources WHERE source_id=@id";
            cmd.Parameters.AddWithValue("@id", sourceId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);

    public async Task<SourceEntity?> FindByUrlAsync(string url, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT {Col} FROM sources WHERE url=@u LIMIT 1";
            cmd.Parameters.AddWithValue("@u", url);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);

    public async Task<IReadOnlyList<SourceEntity>> GetByChannelAsync(long channelId, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $@"SELECT s.source_id,s.url,s.source_type,s.headers,s.origin_feed_id,s.status,s.quality_score,s.blacklisted,s.last_check_at,s.created_at,s.ticket_kind,s.label
FROM sources s JOIN channel_sources cs ON cs.source_id=s.source_id
WHERE cs.channel_id=@ch ORDER BY cs.priority,s.quality_score DESC";
            cmd.Parameters.AddWithValue("@ch", channelId);
            return ReadList(cmd);
        }, ct);

    public async Task<IReadOnlyList<SourceEntity>> GetDueForProbeAsync(DateTime dueBefore, int limit, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $@"SELECT s.source_id,s.url,s.source_type,s.headers,s.origin_feed_id,s.status,s.quality_score,s.blacklisted,s.last_check_at,s.created_at,s.ticket_kind,s.label
FROM sources s JOIN source_probe_queue q ON q.source_id=s.source_id
WHERE q.due_at <= @due AND s.blacklisted=0
ORDER BY q.priority DESC, q.due_at LIMIT @l";
            cmd.Parameters.AddWithValue("@due", DbMapping.ToIso(dueBefore)!);
            cmd.Parameters.AddWithValue("@l", limit);
            return ReadList(cmd);
        }, ct);

    public async Task<IReadOnlyList<SourceEntity>> GetPageAsync(int offset, int limit, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT {Col} FROM sources ORDER BY source_id LIMIT @l OFFSET @o";
            cmd.Parameters.AddWithValue("@l", limit);
            cmd.Parameters.AddWithValue("@o", offset);
            return ReadList(cmd);
        }, ct);

    public async Task<long> InsertAsync(SourceEntity e, CancellationToken ct)
        => await db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO sources(url,source_type,headers,origin_feed_id,status,quality_score,blacklisted,last_check_at,created_at,ticket_kind,label)
VALUES(@url,@type,@headers,@feed,@status,@score,@black,@check,@created,@kind,@label); SELECT last_insert_rowid();";
            Fill(cmd, e);
            return (long)cmd.ExecuteScalar()!;
        }, ct);

    public Task UpdateStatusAsync(long sourceId, string status, double qualityScore, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE sources SET status=@st,quality_score=@sc,last_check_at=@ck WHERE source_id=@id";
            cmd.Parameters.AddWithValue("@st", status);
            cmd.Parameters.AddWithValue("@sc", qualityScore);
            cmd.Parameters.AddWithValue("@ck", DbMapping.NowIso());
            cmd.Parameters.AddWithValue("@id", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task SetBlacklistedAsync(long sourceId, bool blacklisted, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE sources SET blacklisted=@b WHERE source_id=@id";
            cmd.Parameters.AddWithValue("@b", blacklisted ? 1 : 0);
            cmd.Parameters.AddWithValue("@id", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    /// <summary>探活行为复核改判取票方式（2026-12-01 落码）：字符串口径同 ticket_kind 枚举。</summary>
    public Task SetTicketKindAsync(long sourceId, string kind, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE sources SET ticket_kind=@k WHERE source_id=@id";
            cmd.Parameters.AddWithValue("@k", kind);
            cmd.Parameters.AddWithValue("@id", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    /// <summary>源名字（老板令 12-02 19:2x「源能不能取名字」）：种子回补/界面改名落库。</summary>
    public Task SetLabelAsync(long sourceId, string label, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE sources SET label=@l WHERE source_id=@id";
            cmd.Parameters.AddWithValue("@l", string.IsNullOrWhiteSpace(label) ? DBNull.Value : label);
            cmd.Parameters.AddWithValue("@id", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task DeleteAsync(long sourceId, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM sources WHERE source_id=@id";
            cmd.Parameters.AddWithValue("@id", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    private static void Fill(SqliteCommand cmd, SourceEntity e)
    {
        cmd.Parameters.AddWithValue("@url", e.Url);
        cmd.Parameters.AddWithValue("@type", e.SourceType);
        cmd.Parameters.AddWithValue("@headers", (object?)e.Headers ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@feed", (object?)e.OriginFeedId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@status", e.Status);
        cmd.Parameters.AddWithValue("@score", e.QualityScore);
        cmd.Parameters.AddWithValue("@black", e.Blacklisted ? 1 : 0);
        cmd.Parameters.AddWithValue("@check", (object?)e.LastCheckAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@created", string.IsNullOrEmpty(e.CreatedAt) ? DbMapping.NowIso() : e.CreatedAt);
        cmd.Parameters.AddWithValue("@kind", string.IsNullOrWhiteSpace(e.TicketKind) ? "direct" : e.TicketKind);
        cmd.Parameters.AddWithValue("@label", string.IsNullOrWhiteSpace(e.Label) ? DBNull.Value : e.Label);
    }

    internal static SourceEntity Map(SqliteDataReader r) => new()
    {
        SourceId = r.GetInt64(0),
        Url = r.GetString(1),
        SourceType = r.GetString(2),
        Headers = r.IsDBNull(3) ? null : r.GetString(3),
        OriginFeedId = r.IsDBNull(4) ? null : r.GetInt64(4),
        Status = r.GetString(5),
        QualityScore = r.GetDouble(6),
        Blacklisted = r.GetInt64(7) != 0,
        LastCheckAt = r.IsDBNull(8) ? null : r.GetString(8),
        CreatedAt = r.GetString(9),
        TicketKind = r.IsDBNull(10) ? "direct" : r.GetString(10),
        Label = r.IsDBNull(11) ? null : r.GetString(11),
    };

    internal static IReadOnlyList<SourceEntity> ReadList(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        List<SourceEntity> list = [];
        while (r.Read()) list.Add(Map(r));
        return list;
    }
}
