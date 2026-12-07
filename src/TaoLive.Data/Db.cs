using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>
/// 连接工厂与单写入口。
/// 设计口径（设计书 3.1）：L0 是唯一能碰 SQLite 的地方；写入口串行化（内部写队列），
/// WAL 模式，读并发不受限；写失败短退避重试；磁盘满（SqliteError 13）→ 抛
/// TaoLiveException(StorageLimited)，不崩溃不静默丢数据。
/// </summary>
public sealed class Db : IAsyncDisposable
{
    private const int BusyTimeoutMs = 5000;
    private const int WriteRetryCount = 3;
    private const int RetryBackoffMs = 50;

    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public Db(string dbPath)
    {
        // Cache=Shared 让 WAL 在同进程多连接下生效；每连接独立 SQLiteConnection。
        // Pooling=false：禁用连接池，防文件被备份重建后旧池连接持有过期页缓存/旧 inode。
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString();
    }

    /// <summary>读连接：WAL 下读并发不受限。</summary>
    public SqliteConnection OpenRead()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        ApplyPragmas(conn, isWrite: false);
        return conn;
    }

    /// <summary>读操作唯一入口（秒开即用 2026-12-02 令·读写分家）：走 WAL 读连接，不占写闸——
    /// 纯读不排队、读不挡写；此前全仓纯读也排 _writeLock 写信号量，读写在同一道闸上互相堵。
    /// 仓储纯读方法一律走本口，写闸只留真写。</summary>
    public async Task<T> ReadAsync<T>(Func<SqliteConnection, T> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var conn = OpenRead();
        return action(conn);
    }

    /// <summary>写操作唯一入口：信号量串行化所有写，短退避重试，磁盘满转 StorageLimited。</summary>
    public async Task<T> WriteAsync<T>(Func<SqliteConnection, T> action, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var conn = new SqliteConnection(_connectionString);
                    conn.Open();
                    ApplyPragmas(conn, isWrite: true);
                    return action(conn);
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 13) // SQLITE_FULL 磁盘满
                {
                    throw new TaoLiveException(ErrorCode.StorageLimited,
                        "磁盘空间不足，写入失败。已通知上层降级（清理缓存/纯网络播放）。", ex);
                }
                catch (SqliteException) when (attempt < WriteRetryCount)
                {
                    // busy/locked 等瞬态错误：短退避重试，不无限硬耗。
                    await Task.Delay(RetryBackoffMs * attempt, ct);
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task WriteAsync(Action<SqliteConnection> action, CancellationToken ct)
        => WriteAsync<object?>(c => { action(c); return null; }, ct);

    private static void ApplyPragmas(SqliteConnection conn, bool isWrite)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA busy_timeout={BusyTimeoutMs};";
        cmd.ExecuteNonQuery();
        if (isWrite)
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
            cmd.ExecuteNonQuery();
        }
    }

    public ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose() => _writeLock.Dispose();
}

/// <summary>实体↔行映射与 ISO8601 时间约定的公共助手。</summary>
public static class DbMapping
{
    public static string NowIso(DateTime? utc = null)
        => (utc ?? DateTime.UtcNow).ToString("o");

    public static string? ToIso(DateTime? value)
        => value?.ToString("o");

    public static DateTime? FromIso(string? s)
        => DateTime.TryParse(s, out var d) ? d : null;
}
