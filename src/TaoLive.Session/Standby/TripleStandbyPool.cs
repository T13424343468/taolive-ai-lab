using TaoLive.Contracts;

namespace TaoLive.Session.Standby;

/// <summary>
/// 三备池（铁律 1/4/5）：候选族互斥选 ≤cap 路（cap 来自 IDecoderCapacity，钳 1..3）；
/// 全员竞速（全部起跑，就绪判据=攒水就绪/探活就绪，谁先就绪谁上画面——质量分只定参赛资格）；
/// 换屏目标=水最多的就绪热备；补位（死槽从剩余候选族互斥晋升，耗尽→上抛会话重装载死源带退避）；
/// Dispose 幂等弃装全部（切台清理，方案档五.5）。
/// </summary>
public sealed class TripleStandbyPool : IAsyncDisposable
{
    /// <summary>池容量下限（单路）。</summary>
    public const int MinCap = 1;
    /// <summary>池容量上限（三备）。</summary>
    public const int MaxCap = 3;
    /// <summary>竞速超时出厂值（方案档五.2）：三路 15 秒均未就绪→报「频道暂不可用」+后台继续攒水重试。</summary>
    public static readonly TimeSpan RaceTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<SourceInfo, SegmentFetcher> _fetcherFactory;
    private readonly TimeProvider _clock;
    private readonly StandbyWaterOptions _options;
    private readonly object _lock = new();
    private readonly List<StandbyWater> _routes = [];
    private readonly List<SourceInfo> _remainingCandidates = [];
    private readonly List<string> _occupiedFamilies = [];   // 含在屏路族：三路不同服务器全靠这条约束
    private int _cap;
    private bool _winnerAnnounced;
    private bool _winnerLoadConfirmed;   // 冠军装载确认账（会话 Load+Play 成功才置位；防「宣布了没装上」全池哑火）
    private bool _disposed;

    /// <summary>竞速冠军沿（首个就绪路）：起播/切台喂内核出画。</summary>
    public event EventHandler<StandbyWater>? WinnerReady;
    /// <summary>单路死亡沿：会话/诊断读数输入（补位由池内自驱）。</summary>
    public event EventHandler<StandbyWater>? RouteDied;
    /// <summary>竞速超时沿（15 秒无路就绪）：会话报「频道暂不可用」，池后台继续攒水重试。</summary>
    public event EventHandler<EventArgs>? RaceTimedOut;
    /// <summary>补位池耗尽沿：会话重装载死源带退避（方案档五.3）。</summary>
    public event EventHandler<EventArgs>? PoolExhausted;

    public TripleStandbyPool(IReadOnlyList<SourceInfo> orderedCandidates,
        IEnumerable<string> occupiedFamilies, int decoderCap,
        Func<SourceInfo, SegmentFetcher> fetcherFactory,
        TimeProvider? clock = null, StandbyWaterOptions? options = null)
    {
        _fetcherFactory = fetcherFactory;
        _clock = clock ?? TimeProvider.System;
        _options = options ?? new StandbyWaterOptions();
        _cap = Math.Clamp(decoderCap, MinCap, MaxCap);
        _occupiedFamilies.AddRange(occupiedFamilies);
        _remainingCandidates.AddRange(orderedCandidates);
    }

    /// <summary>在役路（诊断/读数口）。</summary>
    public IReadOnlyList<StandbyWater> Routes { get { lock (_lock) return _routes.ToList(); } }
    /// <summary>在用主机族（含在屏路）：会话选源时传入防同族。</summary>
    public IReadOnlyList<string> OccupiedFamilies { get { lock (_lock) return _occupiedFamilies.ToList(); } }
    /// <summary>当前池容量（机型降级会递减）。</summary>
    public int Cap { get { lock (_lock) return _cap; } }

    /// <summary>起跑：族互斥选 ≤cap 路全部起跑（铁律 5 全员竞速，没有主源优先级）。
    /// 起跑即返回不等探活/攒水完成（直连探活最长吃满请求超时，不能堵住换台串行闸）；
    /// 就绪沿经 Ready 事件上抛，起跑失败交死亡账与竞速超时兜底。</summary>
    public Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        List<SourceInfo> picked;
        lock (_lock)
        {
            picked = SourceHostFamily.PickDistinct(_remainingCandidates, s => SourceHostFamily.Of(s.Url),
                _occupiedFamilies, _cap).ToList();
            foreach (var p in picked) _remainingCandidates.Remove(p);
        }
        foreach (var source in picked)
        {
            var route = CreateRoute(source);
            bool disposed;
            lock (_lock)
            {
                disposed = _disposed;
                if (!disposed) _routes.Add(route);
            }
            if (disposed)
            {
                _ = route.DisposeAsync().AsTask();
                break;
            }
            _ = Task.Run(async () =>
            {
                try { await route.StartAsync(ct).ConfigureAwait(false); }
                catch { /* 起跑失败交死亡账/竞速超时兜底 */ }
            }, CancellationToken.None);
        }
        _ = WatchRaceTimeoutAsync();
        return Task.CompletedTask;
    }

    /// <summary>竞速冠军：首个就绪路（就绪即可喂内核出画，判据对齐「首帧时间」）。</summary>
    public StandbyWater? RaceWinner
    {
        get { lock (_lock) return _routes.FirstOrDefault(r => r.IsReady); }
    }

    /// <summary>换屏目标：水最多的就绪热备（铁律「换屏目标=水最多的就绪热备」）；
    /// excludeSourceId=排除在屏路（在屏路自身水满也不算换屏目标，防换回刚错之源）。</summary>
    public StandbyWater? BestReadyStandby(long? excludeSourceId = null)
    {
        lock (_lock)
            return _routes.Where(r => r.IsReady && r.Source.SourceId != excludeSourceId)
                          .OrderByDescending(r => r.WaterMs).FirstOrDefault();
    }

    /// <summary>运行时降级（方案档五.4）：解码实例创建失败自动再降一级——池容量减一并弃装水位最少的路；
    /// excludeSourceId=排除在屏路（在屏路正出画必保，只弃热备）。</summary>
    public void Degrade(long? excludeSourceId = null)
    {
        lock (_lock)
        {
            if (_disposed || _cap <= MinCap) return;
            _cap--;
            while (_routes.Count > _cap)
            {
                var victim = _routes.Where(r => r.Source.SourceId != excludeSourceId)
                                    .OrderBy(r => r.WaterMs).FirstOrDefault()
                                    ?? _routes.OrderBy(r => r.WaterMs).First();
                victim.Ready -= OnRouteReady;
                victim.Died -= OnRouteDied;
                _routes.Remove(victim);
                _occupiedFamilies.Remove(SourceHostFamily.Of(victim.Source.Url));
                _ = victim.DisposeAsync().AsTask();
            }
        }
    }

    /// <summary>旧源转热备（铁律 9）：换屏后旧在屏源还活着→建攒水路收编入池继续攒水（可能恢复）。
    /// 已在池或超容按幂等不动；确认死了走 RouteDied→补位口径。</summary>
    public void AdoptStandby(SourceInfo source)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_routes.Any(r => r.Source.SourceId == source.SourceId)) return;   // 幂等：已在池
        }
        _ = Task.Run(async () =>
        {
            var route = CreateRoute(source);
            bool disposed;
            lock (_lock)
            {
                disposed = _disposed;
                if (!disposed) _routes.Add(route);
            }
            if (disposed)
            {
                await route.DisposeAsync().ConfigureAwait(false);
                return;
            }
            try { await route.StartAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { /* 起跑失败交死亡账走补位 */ }
        });
    }

    private StandbyWater CreateRoute(SourceInfo source)
    {
        var route = new StandbyWater(source, _fetcherFactory(source), _clock, _options);
        route.Ready += OnRouteReady;
        route.Died += OnRouteDied;
        return route;
    }

    private void OnRouteReady(object? sender, StandbyWater route)
    {
        if (Volatile.Read(ref _winnerAnnounced)) return;
        Volatile.Write(ref _winnerAnnounced, true);
        try { WinnerReady?.Invoke(this, route); }
        catch
        {
            // 通知失败等同冠军没装上：退账放行后续就绪路（防宣布账置死全池哑火）
            Volatile.Write(ref _winnerAnnounced, false);
        }
    }

    /// <summary>冠军装载确认（会话 Load+Play 成功后调用）：竞速超时看护据此判「已出画」。</summary>
    public void ConfirmWinnerLoaded() => Volatile.Write(ref _winnerLoadConfirmed, true);

    /// <summary>冠军装载失败（会话装载沿异常时调用）：退冠军账并让已在池的就绪路重新竞选；
    /// 无就绪路则等后续就绪沿（OnRouteReady 放行）或竞速超时兜底。</summary>
    public void NotifyWinnerLoadFailed()
    {
        Volatile.Write(ref _winnerAnnounced, false);
        var retry = RaceWinner;
        if (retry is not null)
        {
            Volatile.Write(ref _winnerAnnounced, true);
            try { WinnerReady?.Invoke(this, retry); } catch { Volatile.Write(ref _winnerAnnounced, false); }
        }
    }

    private void OnRouteDied(object? sender, StandbyWater route)
    {
        try { RouteDied?.Invoke(this, route); } catch { /* 通知失败不拖垮补位 */ }
        PromoteReplacement(route);
    }

    /// <summary>补位（铁律 9）：死槽从剩余候选族互斥晋升；耗尽→上抛（会话重装载死源带退避，方案档五.3）。
    /// 死路即时除账弃装（防死路积在池里占容），族释放给替补复用。</summary>
    private void PromoteReplacement(StandbyWater deadRoute)
    {
        SourceInfo? promoted;
        lock (_lock)
        {
            if (_disposed) return;
            _routes.Remove(deadRoute);                                            // 死路除账
            _occupiedFamilies.Remove(SourceHostFamily.Of(deadRoute.Source.Url));   // 死源族释放，替补可复用该族
            var picked = SourceHostFamily.PickDistinct(_remainingCandidates, s => SourceHostFamily.Of(s.Url),
                _occupiedFamilies, 1);
            promoted = picked.Count > 0 ? picked[0] : null;
            if (promoted is not null) _remainingCandidates.Remove(promoted);
        }
        _ = deadRoute.DisposeAsync().AsTask();   // 死路弃装（幂等，事件已发不再重复）
        if (promoted is null)
        {
            try { PoolExhausted?.Invoke(this, EventArgs.Empty); } catch { /* 通知失败不拖垮收口 */ }
            return;
        }
        _ = Task.Run(async () =>
        {
            var route = CreateRoute(promoted);
            bool disposed;
            lock (_lock)
            {
                disposed = _disposed;
                if (!disposed) _routes.Add(route);
            }
            if (disposed)
            {
                await route.DisposeAsync().ConfigureAwait(false);
                return;
            }
            try { await route.StartAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { /* 起跑失败交死亡账走再补位 */ }
        });
    }

    /// <summary>竞速超时看护：超时窗内冠军未确认装载→报超时沿；池不散，后台继续攒水重试（方案档五.2）。
    /// 判据用装载确认账而非宣布账：冠军宣布了但没装上（装载失败未退账的旧缺陷）也照报，不哑火。</summary>
    private async Task WatchRaceTimeoutAsync()
    {
        await Task.Delay(_options.RaceTimeout).ConfigureAwait(false);
        if (_disposed || Volatile.Read(ref _winnerLoadConfirmed)) return;
        try { RaceTimedOut?.Invoke(this, EventArgs.Empty); } catch { /* 通知失败不拖垮重试 */ }
    }

    public async ValueTask DisposeAsync()
    {
        List<StandbyWater> routes;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            routes = _routes.ToList();
            _routes.Clear();
        }
        foreach (var r in routes)
        {
            r.Ready -= OnRouteReady;
            r.Died -= OnRouteDied;
            await r.DisposeAsync().ConfigureAwait(false);
        }
    }
}
