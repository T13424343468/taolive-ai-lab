using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>SettingRepository：settings 键值表（幂等写；非法值由上层校验回默认）。</summary>
public sealed class SettingRepository(Db db) : ISettingRepository
{
    public async Task<string?> GetAsync(string key, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key=@k";
            cmd.Parameters.AddWithValue("@k", key);
            var v = cmd.ExecuteScalar();
            return v is string s ? s : null;
        }, ct);

    public Task SetAsync(string key, string? value, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO settings(key,value,updated_at) VALUES(@k,@v,@u)
ON CONFLICT(key) DO UPDATE SET value=excluded.value,updated_at=excluded.updated_at";
            cmd.Parameters.AddWithValue("@k", key);
            cmd.Parameters.AddWithValue("@v", (object?)value ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@u", DbMapping.NowIso());
            cmd.ExecuteNonQuery();
        }, ct);

    public async Task<IReadOnlyList<SettingEntity>> GetAllAsync(CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT key,value,updated_at FROM settings";
            using var r = cmd.ExecuteReader();
            List<SettingEntity> list = [];
            while (r.Read()) list.Add(new SettingEntity
            {
                Key = r.GetString(0),
                Value = r.IsDBNull(1) ? null : r.GetString(1),
                UpdatedAt = r.GetString(2),
            });
            return list;
        }, ct);
}

/// <summary>UserPrefRepository：user_prefs 结构化偏好（JSON 值）。</summary>
public sealed class UserPrefRepository(Db db) : IUserPrefRepository
{
    public async Task<string?> GetAsync(string prefKey, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT pref_value FROM user_prefs WHERE pref_key=@k";
            cmd.Parameters.AddWithValue("@k", prefKey);
            var v = cmd.ExecuteScalar();
            return v is string s ? s : null;
        }, ct);

    public Task SetAsync(string prefKey, string jsonValue, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO user_prefs(pref_key,pref_value,updated_at) VALUES(@k,@v,@u)
ON CONFLICT(pref_key) DO UPDATE SET pref_value=excluded.pref_value,updated_at=excluded.updated_at";
            cmd.Parameters.AddWithValue("@k", prefKey);
            cmd.Parameters.AddWithValue("@v", jsonValue);
            cmd.Parameters.AddWithValue("@u", DbMapping.NowIso());
            cmd.ExecuteNonQuery();
        }, ct);
}

/// <summary>ResourceRepository：resources 资源清单（相对路径，各端壳解析）。</summary>
public sealed class ResourceRepository(Db db) : IResourceRepository
{
    public async Task<ResourceEntity?> GetByKeyAsync(string resKey, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT res_key,res_path,res_kind FROM resources WHERE res_key=@k";
            cmd.Parameters.AddWithValue("@k", resKey);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);

    public Task UpsertAsync(ResourceEntity e, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO resources(res_key,res_path,res_kind) VALUES(@k,@p,@kind)
ON CONFLICT(res_key) DO UPDATE SET res_path=excluded.res_path,res_kind=excluded.res_kind";
            cmd.Parameters.AddWithValue("@k", e.ResKey);
            cmd.Parameters.AddWithValue("@p", e.ResPath);
            cmd.Parameters.AddWithValue("@kind", e.ResKind);
            cmd.ExecuteNonQuery();
        }, ct);

    public async Task<IReadOnlyList<ResourceEntity>> GetAllAsync(CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT res_key,res_path,res_kind FROM resources";
            using var r = cmd.ExecuteReader();
            List<ResourceEntity> list = [];
            while (r.Read()) list.Add(Map(r));
            return list;
        }, ct);

    internal static ResourceEntity Map(SqliteDataReader r) => new()
    {
        ResKey = r.GetString(0),
        ResPath = r.GetString(1),
        ResKind = r.GetString(2),
    };
}

/// <summary>SourceProbeQueueRepository：source_probe_queue 探活队列（落库续跑，不靠内存）。</summary>
public sealed class SourceProbeQueueRepository(Db db) : ISourceProbeQueueRepository
{
    public async Task<IReadOnlyList<SourceProbeQueueEntity>> GetDueAsync(DateTime now, int limit, CancellationToken ct)
        => await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT source_id,due_at,priority,fail_streak FROM source_probe_queue WHERE due_at <= @now ORDER BY priority DESC, due_at LIMIT @n";
            cmd.Parameters.AddWithValue("@now", DbMapping.ToIso(now)!);
            cmd.Parameters.AddWithValue("@n", limit);
            return ReadList(cmd);
        }, ct);

    public Task EnqueueAsync(long sourceId, string dueAt, int priority, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO source_probe_queue(source_id,due_at,priority,fail_streak) VALUES(@s,@due,@p,0)
ON CONFLICT(source_id) DO UPDATE SET due_at=excluded.due_at,priority=excluded.priority";
            cmd.Parameters.AddWithValue("@s", sourceId);
            cmd.Parameters.AddWithValue("@due", dueAt);
            cmd.Parameters.AddWithValue("@p", priority);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task DequeueAsync(long sourceId, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM source_probe_queue WHERE source_id=@s";
            cmd.Parameters.AddWithValue("@s", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task SetFailStreakAsync(long sourceId, int failStreak, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE source_probe_queue SET fail_streak=@f WHERE source_id=@s";
            cmd.Parameters.AddWithValue("@f", failStreak);
            cmd.Parameters.AddWithValue("@s", sourceId);
            cmd.ExecuteNonQuery();
        }, ct);

    internal static IReadOnlyList<SourceProbeQueueEntity> ReadList(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        List<SourceProbeQueueEntity> list = [];
        while (r.Read()) list.Add(new SourceProbeQueueEntity
        {
            SourceId = r.GetInt64(0),
            DueAt = r.GetString(1),
            Priority = r.GetInt32(2),
            FailStreak = r.GetInt32(3),
        });
        return list;
    }
}
