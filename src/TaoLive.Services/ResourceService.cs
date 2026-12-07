using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaoLive.Contracts;

namespace TaoLive.Services;

/// <summary>
/// 台标等资源服务（设计书 2.12/4.4）：相对路径→端内绝对路径；
/// 台标下载落缓存目录并登记 resources 表；缓存目录 LRU 配额（默认 512MB 可配）。
/// </summary>
public sealed class ResourceService : IResourceService
{
    private readonly string _rootPath;
    private readonly string _cacheDir;
    private readonly IResourceRepository _repo;
    private readonly HttpClient _http;
    private readonly IResourceGate _gate;
    private readonly TimeProvider _clock;

    /// <summary>缓存配额（字节），默认 512MB，可经 settings 覆盖。</summary>
    public long CacheQuotaBytes { get; set; } = 512 * 1024 * 1024;
    /// <summary>水位线：超配额清理到该比例以下。</summary>
    public double WatermarkRatio { get; set; } = 0.8;

    public ResourceService(
        string rootPath,
        IResourceRepository repo,
        HttpClient http,
        IResourceGate gate,
        TimeProvider? clock = null)
    {
        _rootPath = rootPath;
        _cacheDir = Path.Combine(rootPath, "cache", "resources");
        _repo = repo;
        _http = http;
        _gate = gate;
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(_cacheDir);
    }

    public async Task<string?> ResolveAsync(string resKey, CancellationToken ct)
    {
        var res = await _repo.GetByKeyAsync(resKey, ct);
        if (res is null)
            return null;
        var full = Path.Combine(_rootPath, res.ResPath);
        // 文件被 LRU 清掉时返回 null，调用方回退文字台标并可重新下载
        return File.Exists(full) ? full : null;
    }

    /// <summary>下载台标到缓存目录并登记 resources 表；弱网/播放高峰让路（返回 null 不重试不报错）。</summary>
    public async Task<string?> DownloadLogoAsync(string resKey, string url, CancellationToken ct)
    {
        if (!_gate.TryAcquire("logo_download", out var lease))
            return null;
        using (lease)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                var bytes = await _http.GetByteArrayAsync(url, cts.Token);
                var ext = Path.GetExtension(new Uri(url).AbsolutePath) is { Length: > 0 } e ? e : ".png";
                var fileName = $"logo-{Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(resKey))).ToLowerInvariant()}{ext}";
                var relPath = Path.Combine("cache", "resources", fileName);
                var fullPath = Path.Combine(_rootPath, relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                await File.WriteAllBytesAsync(fullPath, bytes, ct);

                await _repo.UpsertAsync(new ResourceEntity
                {
                    ResKey = resKey,
                    ResPath = relPath,
                    ResKind = "logo",
                }, ct);

                await EnforceQuotaAsync(ct);
                return fullPath;
            }
            catch (HttpRequestException)
            {
                return null;   // 下载失败静默，界面回退文字台标
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    /// <summary>配额制：超上限按最后访问时间 LRU 清理到水位线以下（RES-01/02）。</summary>
    public async Task EnforceQuotaAsync(CancellationToken ct)
    {
        var files = Directory.EnumerateFiles(_cacheDir)
            .Select(f => new FileInfo(f))
            .OrderBy(f => f.LastAccessTimeUtc)
            .ToList();
        var total = files.Sum(f => f.Length);
        if (total <= CacheQuotaBytes)
            return;
        var target = CacheQuotaBytes * WatermarkRatio;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            if (total <= target)
                break;
            try
            {
                f.Delete();
                total -= f.Length;
            }
            catch (IOException)
            {
                // 文件被占用跳过，下轮再清
            }
        }
        await Task.CompletedTask;
    }

    /// <summary>缓存整体可随时清空重建（清空只损失速度不损失数据）。</summary>
    public Task ClearCacheAsync(CancellationToken ct)
    {
        if (Directory.Exists(_cacheDir))
            Directory.Delete(_cacheDir, recursive: true);
        Directory.CreateDirectory(_cacheDir);
        return Task.CompletedTask;
    }
}

/// <summary>
/// 设置读写（内部实现，L4 同名契约转调）：转调仓储，读取时校验，非法回默认值。
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private readonly ISettingRepository _repo;

    /// <summary>已知键校验器与默认值：非法值回默认，不静默吞错。</summary>
    private static readonly Dictionary<string, (Func<string?, bool> Validate, string Default)> KnownKeys =
        new(StringComparer.Ordinal)
        {
            ["cache_quota_mb"] = (v => int.TryParse(v, out var n) && n is >= 64 and <= 4096, "512"),
            ["font_size"] = (v => v is "小" or "中" or "大", "中"),
            ["startup_channel"] = (_ => true, ""),
            ["last_channel"] = (_ => true, ""),
            ["auto_startup_tv"] = (v => v is "0" or "1", "1"),
            ["auto_startup_phone"] = (v => v is "0" or "1", "0"),
            ["auto_startup_win"] = (v => v is "0" or "1", "0"),
        };

    public SettingsService(ISettingRepository repo) => _repo = repo;

    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        var value = await _repo.GetAsync(key, ct);
        if (KnownKeys.TryGetValue(key, out var rule) && !rule.Validate(value))
            return rule.Default;   // 非法回默认值
        return value;
    }

    public async Task SetAsync(string key, string? value, CancellationToken ct)
    {
        if (KnownKeys.TryGetValue(key, out var rule) && !rule.Validate(value))
            throw new TaoLiveException(ErrorCode.Internal, $"设置值非法: {key}={value}");
        await _repo.SetAsync(key, value, ct);
    }
}

/// <summary>
/// 节目单服务（2.13）：转调仓储；GetCurrentProgramAsync 按当前时刻取正在播节目。
/// </summary>
public sealed class EpgService : IEpgService
{
    private readonly IEpgRepository _repo;
    private readonly TimeProvider _clock;

    public EpgService(IEpgRepository repo, TimeProvider? clock = null)
    {
        _repo = repo;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<EpgProgram>> GetProgramsAsync(long channelId, CancellationToken ct)
    {
        var now = Now().UtcDateTime;
        var entities = await _repo.GetByChannelAsync(channelId, now.AddDays(-1), now.AddDays(7), ct);
        return entities
            .Select(e => new EpgProgram(
                e.ChannelId,
                DateTime.Parse(e.StartTime, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal),
                DateTime.Parse(e.EndTime, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal),
                e.Title,
                e.Description))
            .OrderBy(p => p.StartTime)
            .ToList();
    }

    public async Task<EpgProgram?> GetCurrentProgramAsync(long channelId, CancellationToken ct)
    {
        var e = await _repo.GetCurrentAsync(channelId, Now().UtcDateTime, ct);
        if (e is null)
            return null;
        return new EpgProgram(
            e.ChannelId,
            DateTime.Parse(e.StartTime, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal),
            DateTime.Parse(e.EndTime, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal),
            e.Title,
            e.Description);
    }

    public async Task MergeAsync(long channelId, IReadOnlyList<EpgProgram> programs, CancellationToken ct)
    {
        var entities = programs.Select(p => new EpgEntity
        {
            ChannelId = channelId,
            StartTime = p.StartTime.ToString("O"),
            EndTime = p.EndTime.ToString("O"),
            Title = p.Title,
            Description = p.Description,
            UpdatedAt = NowText(),
        }).ToList();
        await _repo.ReplaceChannelAsync(channelId, entities, ct);
    }

    private DateTimeOffset Now() => _clock.GetUtcNow();
    private string NowText() => Now().ToString("O");
}
