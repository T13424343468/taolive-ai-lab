using TaoLive.Contracts;

namespace TaoLive.App;

/// <summary>L4 门面：频道服务（分页渐进渲染 + 搜索 + 详情 + 手动刷新）。</summary>
public sealed class ChannelService : IChannelService
{
    private readonly IChannelRepository _channels;
    private readonly IFavoriteRepository _favorites;
    private readonly IFeedSyncService _feedSync;

    public ChannelService(IChannelRepository channels, IFavoriteRepository favorites, IFeedSyncService feedSync)
    {
        _channels = channels; _favorites = favorites; _feedSync = feedSync;
    }

    public async Task<IReadOnlyList<ChannelInfo>> GetChannelsAsync(string? category, int offset, int limit, CancellationToken ct)
    {
        var list = category is null
            ? await _channels.GetPageAsync(offset, limit, ct).ConfigureAwait(false)
            : await _channels.GetByCategoryAsync(category, ct).ConfigureAwait(false);
        return await ToInfoAsync(list, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ChannelInfo>> SearchChannelsAsync(string keyword, CancellationToken ct)
    {
        var list = await _channels.GetPageAsync(0, int.MaxValue, ct).ConfigureAwait(false);
        var kw = keyword.Trim();
        var hits = list.Where(c =>
                c.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                (c.ShortName?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();
        return await ToInfoAsync(hits, ct).ConfigureAwait(false);
    }

    public async Task<ChannelDetail> GetChannelDetailAsync(long channelId, CancellationToken ct)
    {
        var e = await _channels.GetByIdAsync(channelId, ct).ConfigureAwait(false)
            ?? throw new TaoLiveException(ErrorCode.ChannelNotFound, $"频道 {channelId} 不存在");
        var infos = await ToInfoAsync([e], ct).ConfigureAwait(false);
        return new ChannelDetail(infos[0], [], null, infos[0].IsFavorite);
    }

    public Task RefreshChannelsAsync(CancellationToken ct) => _feedSync.SyncAllDueAsync(ct);

    private async Task<IReadOnlyList<ChannelInfo>> ToInfoAsync(IEnumerable<ChannelEntity> list, CancellationToken ct)
    {
        var result = new List<ChannelInfo>();
        foreach (var c in list)
        {
            var fav = await _favorites.ExistsAsync(c.ChannelId, ct).ConfigureAwait(false);
            result.Add(new ChannelInfo(c.ChannelId, c.Name, c.ShortName, c.Category, c.LogoPath, c.Origin, c.Enabled, fav));
        }
        return result;
    }
}

/// <summary>L4 门面：播放服务（转调 L2 会话层，事件透传）。</summary>
public sealed class PlaybackService : IPlaybackService
{
    private readonly ISessionManager _sessions;
    private readonly ISourceService _sources;

    public PlaybackService(ISessionManager sessions, ISourceService sources)
    {
        _sessions = sessions;
        _sources = sources;
    }

    public async Task PlayAsync(long channelId, CancellationToken ct)
        => await _sessions.StartOrSwitchAsync(channelId, ct).ConfigureAwait(false);

    public async Task PlaySourceAsync(long channelId, long sourceId, CancellationToken ct)
    {
        // 点名源播放（老板令 12-02 19:2x 展开选源）：解析源 URL 后钉线起播/切线；
        // 源不存在（已删/越权）回退自动选，不抛给界面层。
        var list = await _sources.GetSourcesAsync(channelId, ct).ConfigureAwait(false);
        var src = list.FirstOrDefault(s => s.SourceId == sourceId);
        if (src is null)
        {
            await _sessions.StartOrSwitchAsync(channelId, ct).ConfigureAwait(false);
            return;
        }
        await _sessions.StartOrSwitchAsync(channelId, ct, pinUrl: src.Url).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken ct) => _sessions.StopAsync(ct);

    public Task<PlaybackState> GetStateAsync(CancellationToken ct)
        => Task.FromResult(_sessions.Current?.State ?? PlaybackState.Idle);

    public event EventHandler<PlaybackStateChangedEventArgs>? StateChanged;
    public event EventHandler<SourceSwitchedEventArgs>? SourceSwitched;
    public event EventHandler<PlaybackErrorEventArgs>? ErrorOccurred;

    /// <summary>组合根调用：把 L2 会话事件接到 L4 事件流。</summary>
    public void AttachSessionEvents(IWatchStatsService watchStats)
    {
        _sessions.SessionChanged += (o, e) =>
        {
            StateChanged?.Invoke(this, new PlaybackStateChangedEventArgs
                { OldState = e.OldState, NewState = e.NewState, Reason = e.Reason });
            // 错误终态与换源随状态流透出（L2 当前仅会话级事件，细分载荷待测试阶段接线）
            if (e.NewState == PlaybackState.Error)
                ErrorOccurred?.Invoke(this, new PlaybackErrorEventArgs { Code = ErrorCode.Internal, Message = e.Reason });
            else if (e.NewState == PlaybackState.Playing && e.OldState == PlaybackState.Loading)
                SourceSwitched?.Invoke(this, new SourceSwitchedEventArgs { Reason = e.Reason });
        };
    }
}

/// <summary>L4 门面：源管理（读快照 + 写申请走 L3）。</summary>
public sealed class SourceService : ISourceService
{
    private readonly ISourceRepository _sources;
    private readonly IChannelSourceRepository _links;
    private readonly IProbeScheduler _probe;

    public SourceService(ISourceRepository sources, IChannelSourceRepository links, IProbeScheduler probe)
    {
        _sources = sources; _links = links; _probe = probe;
    }

    public async Task<IReadOnlyList<SourceInfo>> GetSourcesAsync(long channelId, CancellationToken ct)
    {
        var links = await _links.GetByChannelAsync(channelId, ct).ConfigureAwait(false);
        var loaded = new List<(ChannelSourceEntity Link, SourceEntity? Src)>(links.Count);
        foreach (var l in links)
        {
            var s = await _sources.GetByIdAsync(l.SourceId, ct).ConfigureAwait(false);
            if (s is null) continue;
            loaded.Add((l, s));
        }
        // 排序三键（老板令 12-02「源列表排序三键」）：①健康档——死源/不可用源沉底，正常/未探测前排，
        // 序号不随测速抖动；②优先级；③收录先后（source_id 递增=入库次序），活源之间「第X路」稳定。
        return loaded
            .OrderBy(x => x.Src!.Status is SourceStatus.Dead or SourceStatus.Unsupported ? 1 : 0)
            .ThenBy(x => x.Link.Priority)
            .ThenBy(x => x.Src!.SourceId)
            .Select(x => new SourceInfo(x.Src!.SourceId, x.Src.Url, x.Src.SourceType, x.Src.Headers,
                x.Src.Status, x.Src.QualityScore, x.Link.Priority, x.Src.TicketKind, x.Src.Label))
            .ToList();
    }

    public async Task<SourceInfo> AddSourceAsync(long channelId, string url, string sourceType, CancellationToken ct)
    {
        var existing = await _sources.FindByUrlAsync(url, ct).ConfigureAwait(false);
        long sourceId = existing?.SourceId ??
            await _sources.InsertAsync(new SourceEntity
            {
                Url = url, SourceType = sourceType, CreatedAt = DateTime.UtcNow.ToString("o")
            }, ct).ConfigureAwait(false);
        await _links.LinkAsync(channelId, sourceId, 0, ct).ConfigureAwait(false);
        await _probe.EnqueueAsync(sourceId, priority: true, ct).ConfigureAwait(false);   // 新源插队探活
        return new SourceInfo(sourceId, url, sourceType, null, SourceStatus.Unknown, 0, 0);
    }

    public async Task RemoveSourceAsync(long channelId, long sourceId, CancellationToken ct)
    {
        await _links.UnlinkAsync(channelId, sourceId, ct).ConfigureAwait(false);
        var remaining = await _links.GetBySourceAsync(sourceId, ct).ConfigureAwait(false);
        if (remaining.Count == 0)
            await _sources.DeleteAsync(sourceId, ct).ConfigureAwait(false);              // 无频道引用才删源
    }

    public Task ProbeAsync(long sourceId, CancellationToken ct) => _probe.EnqueueAsync(sourceId, priority: true, ct);

    public Task SetPriorityAsync(long channelId, long sourceId, int priority, CancellationToken ct)
        => _links.SetPriorityAsync(channelId, sourceId, priority, ct);
}

/// <summary>L4 门面：收藏（幂等）。</summary>
public sealed class FavoriteService : IFavoriteService
{
    private readonly IFavoriteRepository _favorites;
    private readonly IChannelRepository _channels;

    public FavoriteService(IFavoriteRepository favorites, IChannelRepository channels)
    {
        _favorites = favorites; _channels = channels;
    }

    public async Task<IReadOnlyList<ChannelInfo>> GetAllFavoritesAsync(CancellationToken ct)
    {
        var result = new List<ChannelInfo>();
        foreach (var f in await _favorites.GetAllAsync(ct).ConfigureAwait(false))
        {
            var c = await _channels.GetByIdAsync(f.ChannelId, ct).ConfigureAwait(false);
            if (c is not null)
                result.Add(new ChannelInfo(c.ChannelId, c.Name, c.ShortName, c.Category, c.LogoPath, c.Origin, c.Enabled, true));
        }
        return result;
    }

    public Task AddFavoriteAsync(long channelId, CancellationToken ct) => _favorites.AddAsync(channelId, ct);
    public Task RemoveFavoriteAsync(long channelId, CancellationToken ct) => _favorites.RemoveAsync(channelId, ct);
}

/// <summary>L4 门面：设置（转调 L3）。</summary>
public sealed class UserSettingsService : IUserSettingsService
{
    private readonly ISettingsService _inner;
    public UserSettingsService(ISettingsService inner) => _inner = inner;
    public Task<string?> GetSettingAsync(string key, CancellationToken ct) => _inner.GetAsync(key, ct);
    public Task SetSettingAsync(string key, string? value, CancellationToken ct) => _inner.SetAsync(key, value, ct);
}

/// <summary>L4 门面：节目单（转调 L3；无节目单返回空列表，不阻塞播放）。</summary>
public sealed class UserEpgService : IUserEpgService
{
    private readonly IEpgService _inner;
    public UserEpgService(IEpgService inner) => _inner = inner;
    public Task<IReadOnlyList<EpgProgram>> GetProgramsAsync(long channelId, CancellationToken ct) => _inner.GetProgramsAsync(channelId, ct);
    public Task<EpgProgram?> GetCurrentProgramAsync(long channelId, CancellationToken ct) => _inner.GetCurrentProgramAsync(channelId, ct);
}
