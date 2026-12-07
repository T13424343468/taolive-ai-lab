using TaoLive.Contracts;
using TaoLive.Session.Standby;

namespace TaoLive.Session;

/// <summary>
/// 单个播放会话：装载→出画→断流自救全流程（设计书 4.5）。
/// 自救有终止条件：同源重试 N 次→切备源；备源试尽（含补队复核）→报 ALL_SOURCES_FAILED，
/// 绝不无限重试、绝不冻帧假活。
/// 实战口径（Shim 验证过逻辑归位，vc8 主链切换令 2026-12-02）：
/// - 出画账：从未出画的会话内核错误=起播阶段报错收口，不自动连环换线（真机 18:08 死循环实锤）；
///   出过画的会话断流/坏票封顶=升级换线不断链（12:47 云测实锤）。
/// - 防快切闸：滑窗 60 秒内真实换线达上限即按住不切（老板 2026-11-17 拍板第 7 旋钮，默认 6 不降档）。
/// - 备源补队：队列耗尽先回源池复核（读库快照可能已更新），仍无源才收口。
/// </summary>
public sealed class PlaybackSession : IPlaybackSession
{
    /// <summary>同源重试上限：超过切备源（4.5 自救终止条件）。</summary>
    public const int MaxRetryPerSource = 2;
    /// <summary>防快切闸滑窗（Shim 口径 60 秒）。</summary>
    public static readonly TimeSpan FailoverThrottleWindow = TimeSpan.FromSeconds(60);
    /// <summary>防快切闸上限端壳下发覆盖（老板 2026-12-02 令「没接线的全部接线」）：端壳读 adv_failover_cap 赋值；null=出厂 6。</summary>
    public static int? FailoverCapOverride { get; set; }
    /// <summary>预防换源灵敏度水线端壳下发覆盖（毫秒，弱灌线口径=min(7000, LiveLagSec×500)）：
    /// 端壳读 adv_live_lag_sec 换算赋值；null=出厂 1000。</summary>
    public static int? WeakFillFloorOverride { get; set; }
    /// <summary>防快切闸上限：滑窗内真实换线次数（老板定稿默认 6 不降档；构造时接端壳下发档）。</summary>
    public int FailoverCapPerMin { get; set; } = FailoverCapOverride ?? 6;
    /// <summary>弱灌检测水线（毫秒）：库存低于此线报弱灌（预防性换源输入，Shim MainSignalWaterFloorMs 口径）。</summary>
    public const int MainSignalWaterFloorMs = 1_000;
    /// <summary>坏票轮换封顶：本次播放最多换新票次数（vc165 口径，超封顶上抛自救）。</summary>
    private const int MaxReissuePerPlay = 2;
    /// <summary>后台恢复重接阈值（毫秒）：后台超过此时长重接直播边缘（Shim ResumeAfterBackground 口径）。</summary>
    private const long ResumeRebuildThresholdMs = 10_000;
    /// <summary>源冷却窗（毫秒）：内核报错后此时长内视为源已知断供（vc177 断粮快切口径）。</summary>
    private const long SourceCoolingWindowMs = 30_000;
    /// <summary>断流硬上限（老板 12-03 令「判据与提示同吃一个真实设置变量，不写死」）：
    /// 出画后连续致命错误达此数停止重试、终态收口提示。端壳经 PushTuningToRuntime 下发
    /// 「断流重试次数」旋钮（AdvancedTuning.SelfHealFailGate，出厂不限制）；未下发按出厂值。
    /// 老板 12-04 令：加 30/不限制两档且默认不限制——哨兵 0=永不判死（Foundation.FailGateUnlimitedSentinel 同口径）。</summary>
    public static int? FatalErrorStreakCapOverride { get; set; }
    public static int FatalErrorStreakCap => FatalErrorStreakCapOverride ?? DefaultFatalErrorStreakCap;
    internal const int DefaultFatalErrorStreakCap = 0; // 0=不限制哨兵（老板 12-04 令默认不限制）
    /// <summary>弱灌预警线（毫秒，静默重连极致化拍板 D，老板 2026-12-03 令）：水位低于此线即预热
    /// 热备（第二实例解码到首帧待命），真换屏时激活零等待——介入动作从「检测后才开始」变「提前备好」。</summary>
    public const int PreWarnFloorMs = 3_000;
    /// <summary>深追线（毫秒，拍板 C）：水位超此线=深落后直播头，1.1x 慢追；短距不追不跳免顿挫。</summary>
    public const int ChaseHighMs = 20_000;
    /// <summary>追平回带线（毫秒，拍板 C）：水位回到此线以下回 1.0 原速。</summary>
    public const int ChaseRestoreMs = 8_000;
    /// <summary>追帧速率（拍板 C）：1.1x 慢追，音调不变口径，听感可忽略。</summary>
    public const float ChaseSpeed = 1.1f;

    private readonly IPlayerKernel _kernel;
    private readonly ISourceService _sourceReader;
    private readonly IWatchStatsService _watchStats;
    private readonly IResourceGate? _gate;
    private readonly ITicketGate? _tickets;        // 取票闸（vc8 主链切换致命项下沉，对账清单#1）
    private readonly TimeProvider _clock;

    private readonly List<SourceInfo> _sources = [];
    private int _sourceIndex;
    private int _retryCountOnCurrentSource;
    private PlaybackState _state = PlaybackState.Idle;
    private SourceInfo? _currentSource;
    private long _watchStartMs;
    private bool _stopped;
    private bool _everDrawn;                       // 出画账：本会话出过首帧即 true（封顶换线判据）
    private readonly Queue<long> _failoverTickMs = new();   // 防快切闸：滑窗内真实换线时刻账
    private int _failoverCount;
    private readonly object _stateLock = new();
    private int _failoverInFlight;                 // 自救单飞守卫（对账清单#2）：并发错误只放一条换线路
    private StandbyWater? _preloadedRoute;         // 预热账（拍板 D）：已预装载到首帧的热备路
    private bool _preDecodeActive;                 // 备路按需解码账（卡屏审查高危批）：会话层视角预装是否在解
    private int _prewarmInFlight;                  // 预热单飞守卫：预热中不叠加
    private bool _chasing;                         // 追帧账（拍板 C）：true=1.1x 追帧中
    private bool _speedUnsupported;                // 内核变速不支持账：记后不再尝试
    private int _reissueInFlight;                  // 坏票轮换单飞守卫：轮换中不再叠加
    private string? _lastLoadedUrl;                // 最近喂内核的流地址（坏票轮换反查锚点）
    private IReadOnlyDictionary<string, string>? _lastHeaders;   // 装载请求头（轮换重装同头）
    private int _reissueCount;                     // 本次播放已轮换次数（封顶防循环）
    private long _bufferedStockMs;                 // 最近一次内核水位读数（界面读数泵直读，Shim BufferedStockMs 口径）
    private long _lastKernelErrorAtMs;             // 当前源最近内核报错时刻（冷却账；新装载清零）
    private int _fatalErrorStreak;                 // 断流硬上限账：出画后连续致命错误连击（首帧清零，老板 12-02 拍板③）
    private string _lastErrorCode = "";            // 最近内核错误码（错误提示带码，老板 12-02 拍板②）
    private string _lastErrorMessage = "";         // 最近内核错误消息（同上）
    private TripleStandbyPool? _pool;              // 三备池（多源台竞速+热备保水；单源台为 null 走重装载兜底）
    private int _raceLoadInFlight;                 // 竞速冠军装载单飞守卫
    private bool _raceLoaded;                      // 竞速冠军已装载账（超时后补就绪仍可上屏的判据）
    private SharedWaterProxy? _sharedProxy;        // 共享水代理（多源叠加加速定稿条 6）：主画面取水口
    private long? _sharedProxySourceId;            // 代理所挂源（同源重装复用，换源重建）
    private readonly Func<SourceInfo, SegmentFetcher> _fetcherFactory;   // 热备分片抓取口（测试注入）
    private readonly StandbyWaterOptions? _standbyOptions;               // 攒水旋钮覆盖（测试注入短窗；null=出厂档）

    /// <summary>出厂抓取口：每路热备共用生产 HTTP 抓取器（UA 兜底与内核装载同纪律）。</summary>
    private static readonly Func<SourceInfo, SegmentFetcher> DefaultFetcherFactory = _ => StandbyHttpFetcher.Fetch;

    public long ChannelId { get; }
    public PlaybackState State => _state;
    /// <summary>底层播放内核（端壳诊断口：IVideoSinkDiagnostics 等扩展能力经此取用）。</summary>
    public IPlayerKernel Kernel => _kernel;
    public SourceInfo? CurrentSource => _currentSource;
    /// <summary>最近一次内核缓冲水位读数（毫秒；界面读数泵直读，边沿更新与 Shim 同口径）。</summary>
    public long BufferedStockMs => Interlocked.Read(ref _bufferedStockMs);
    /// <summary>备源队列长度（界面换线 UI 读数）。</summary>
    public int LineCount => _sources.Count;
    /// <summary>当前线序号（界面换线 UI 读数）。</summary>
    public int CurrentLineIndex => _sourceIndex;
    /// <summary>本会话真实换线次数。</summary>
    public int FailoverCount => _failoverCount;
    /// <summary>出画账（封顶换线判据；Start 重置）。</summary>
    public bool EverDrawn => _everDrawn;
    /// <summary>当前源冷却账（vc177 断粮快切口径归位）：近期内核报错=源已知断供，守卫跳过重建直切线。
    /// 判死改真（老板 2026-12-06 令）：账只认真断联——内部渲染类错误不记账（见 OnKernelError）。</summary>
    public bool CurrentSourceCooling
        => _lastKernelErrorAtMs != 0 && _clock.GetTimestampMs() - _lastKernelErrorAtMs < SourceCoolingWindowMs;
    /// <summary>最近内核错误是否内部渲染类（判死改真）：端壳失败终态沿据此决定是否写健康账红叉。</summary>
    public bool LastFaultInternal { get; private set; }
    /// <summary>开画闸放行读数（vc160 刀②④口径归位）：出过画或已有水位读数=攒流期已过，守卫可起算零帧窗。</summary>
    public bool StartupGateOpened => _everDrawn || Interlocked.Read(ref _bufferedStockMs) >= MainSignalWaterFloorMs;
    /// <summary>指定线序号的源（界面备源列表/换线预览读数；越界返回 null）。</summary>
    public SourceInfo? PeekSourceAt(int index)
        => index >= 0 && index < _sources.Count ? _sources[index] : null;

    /// <summary>三备池诊断口（测试/端壳读数；单源台或未建池为 null）。</summary>
    internal TripleStandbyPool? Pool => _pool;

    /// <summary>换线通知（界面换源打点/黑屏埋点起点）：真实换线沿，带前后源与次数。</summary>
    public event EventHandler<FailoverNoticeEventArgs>? LineAdvanced;

    /// <summary>挂面（端壳 TextureView/SurfaceHolder 出画口）：经内核扩展口转发（vc8 主链切换）。</summary>
    public Task AttachSurfaceAsync(IntPtr surfaceHandle)
        => _kernel is IPlayerKernelExtensions ext ? ext.AttachSurfaceAsync(surfaceHandle) : Task.CompletedTask;

    /// <summary>摘面：经内核扩展口转发，重复摘无害。</summary>
    public Task DetachSurfaceAsync()
        => _kernel is IPlayerKernelExtensions ext ? ext.DetachSurfaceAsync() : Task.CompletedTask;

    public event EventHandler<SessionEventArgs>? StateChanged;
    /// <summary>弱灌检测（库存低于主动线）：预防性换源输入，不直接动播放。</summary>
    public event EventHandler<SourceInfo>? WeakFillDetected;

    internal PlaybackSession(long channelId, IPlayerKernel kernel, ISourceService sourceReader,
        IWatchStatsService watchStats, TimeProvider clock, IResourceGate? gate = null,
        ITicketGate? tickets = null, Func<SourceInfo, SegmentFetcher>? fetcherFactory = null,
        StandbyWaterOptions? standbyOptions = null)
    {
        ChannelId = channelId;
        _kernel = kernel;
        _sourceReader = sourceReader;
        _watchStats = watchStats;
        _clock = clock;
        _gate = gate;
        _tickets = tickets;
        _fetcherFactory = fetcherFactory ?? DefaultFetcherFactory;
        _standbyOptions = standbyOptions;

        _kernel.ErrorOccurred += OnKernelError;
        _kernel.FirstFrameRendered += OnFirstFrame;
        _kernel.BufferingChanged += OnBufferingChanged;
    }

    internal async Task StartAsync(CancellationToken ct, string? pinUrl = null)
    {
        SetState(PlaybackState.Loading, "start");
        Interlocked.Exchange(ref _raceRebuildCount, 0);   // 新会话重置静默重连账
        await LoadSourceListAsync(ct).ConfigureAwait(false);
        // 指定源起播（老板令 12-02 19:2x 手动选源）：点名 URL 在队列中则定位到该线，找不到按评分序兜底
        if (!string.IsNullOrWhiteSpace(pinUrl))
        {
            var idx = _sources.FindIndex(s => string.Equals(s.Url, pinUrl, StringComparison.Ordinal));
            if (idx >= 0) _sourceIndex = idx;
        }
        // 三备竞速起播（铁律 5）：多源台全员竞速谁先就绪谁上画面；单源台与点名源走顺序装载
        if (string.IsNullOrWhiteSpace(pinUrl) && _sources.Count >= 2)
        {
            await StartTripleStandbyRaceAsync(ct).ConfigureAwait(false);
            return;
        }
        await PlayCurrentSourceAsync(ct).ConfigureAwait(false);
    }

    /// <summary>三备竞速起播（铁律 1/4/5）：建池起跑 ≤cap 路族互斥候选，冠军就绪即装载上屏；
    /// 池起跑即回不堵换台闸；起跑异常回退顺序装载路径，不因新机制起播失败。</summary>
    private async Task StartTripleStandbyRaceAsync(CancellationToken ct)
    {
        var cap = _kernel is IDecoderCapacity dc ? dc.DecoderInstanceCap : TripleStandbyPool.MaxCap;
        var standbyOpts = _standbyOptions ?? new StandbyWaterOptions();
        standbyOpts.Library ??= SharedSegmentLibrary.Shared;   // 定稿条 6：备道进水入共享段库
        // 保水按起播水位（老板 12-06 04:3x 令「保水按水位」）：端壳按网络类型置位总开关
        // （MaintainDefaultStandby），开则热备默认台攒水从「攒到就绪线即缓」改持续维持——
        // 设备开启期间水位不低于起播水位线（旋钮值=端壳下发可调，出厂 1.2s），不追 24MB 全满
        if (StandbyWaterOptions.MaintainDefaultStandby && standbyOpts.WaterMaintainMs == 0)
            standbyOpts.WaterMaintainMs = standbyOpts.ReadyWaterMs;
        var pool = new TripleStandbyPool(_sources, [], cap, _fetcherFactory, _clock, standbyOpts);
        pool.WinnerReady += OnRaceWinnerReady;
        pool.RaceTimedOut += OnRaceTimedOut;
        pool.PoolExhausted += OnPoolExhausted;
        pool.RouteDied += OnPoolRouteDied;
        _pool = pool;
        SetState(PlaybackState.Loading, "race_start");
        try { await pool.StartAsync(ct).ConfigureAwait(false); }
        catch
        {
            // 池起跑失败：回退旧顺序装载路径（评分序第一线直连起播）
            await PlayCurrentSourceAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>竞速冠军就绪沿：装载冠军路（本地水整包喂内核，直连流原址），Surface 保持末帧。</summary>
    private void OnRaceWinnerReady(object? sender, StandbyWater route)
        => _ = LoadRaceWinnerAsync(route);

    private async Task LoadRaceWinnerAsync(StandbyWater route)
    {
        if (_stopped || Volatile.Read(ref _raceLoaded)) return;
        if (Interlocked.CompareExchange(ref _raceLoadInFlight, 1, 0) != 0) return;
        try
        {
            if (_stopped || Volatile.Read(ref _raceLoaded)) return;
            Volatile.Write(ref _raceLoaded, true);
            Interlocked.Exchange(ref _raceRebuildCount, 0);   // 冠军装载成功沿：静默重连账清零重计
            var source = route.Source;
            var idx = _sources.FindIndex(s => s.SourceId == source.SourceId);
            if (idx >= 0) _sourceIndex = idx;
            _currentSource = source;
            SetState(PlaybackState.Loading, "race_winner");
            _watchStartMs = _clock.GetTimestampMs();
            _lastLoadedUrl = route.TakeFeedUrl() ?? source.Url;   // 本地水整包喂入；非 HLS 直连原址
            _lastHeaders = BuildLoadHeaders(source, _lastLoadedUrl);
            _reissueCount = 0;
            _lastKernelErrorAtMs = 0;
            _preloadedRoute = null;   // 新装载即弃预热账（内核 Load 已释放预装载实例）
            _preDecodeActive = false;   // 按需解码账随清（预热路已弃）
            _chasing = false;
            await _kernel.LoadAsync(_lastLoadedUrl, _lastHeaders, CancellationToken.None).ConfigureAwait(false);
            await _kernel.PlayAsync(CancellationToken.None).ConfigureAwait(false);
            _pool?.ConfirmWinnerLoaded();   // 装载确认账：竞速超时看护据此判已出画（起播竞争上岗修复）
        }
        catch
        {
            // 冠军装载失败：回退装载账，退池冠军账放行其余就绪路重新竞选（防宣布账置死全池哑火）
            Volatile.Write(ref _raceLoaded, false);
            _pool?.NotifyWinnerLoadFailed();
        }
        finally { Interlocked.Exchange(ref _raceLoadInFlight, 0); }
    }

    /// <summary>竞速超时静默重连封顶：单会话最多主动重建次数（防源全死时空转重建）。</summary>
    private const int MaxRaceSilentRebuilds = 3;
    private int _raceRebuildCount;                 // 竞速超时静默重连账（LoadRaceWinner 成功与 Start 重置）

    /// <summary>竞速超时沿（方案档五.2）：报「频道暂不可用」，池不散后台继续攒水，后续就绪仍可上屏。
    /// 竞速超时静默重连（老板 12-06 04:2x 令）：老板还没换台就静默重连——主动重建当前频道，
    /// 不等被动攒水。会话未停、未换台（池未被替换）才触发，走既有重建路径，封顶 3 次。</summary>
    private void OnRaceTimedOut(object? sender, EventArgs e)
    {
        if (_stopped || Volatile.Read(ref _raceLoaded)) return;
        SetState(PlaybackState.Error, "race_timeout_频道暂不可用");
        var rebuild = Interlocked.Increment(ref _raceRebuildCount);
        if (rebuild > MaxRaceSilentRebuilds) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _clock).ConfigureAwait(false);   // 报错先上屏，3 秒后静默重建
                if (_stopped || Volatile.Read(ref _raceLoaded)) return;
                var pool = _pool;
                if (pool is null || _state != PlaybackState.Error) return;   // 已换台/已恢复：静默重连作废
                await DisposePoolAsync(pool).ConfigureAwait(false);          // 弃旧池（退订+幂等弃装）
                if (_stopped || !ReferenceEquals(_pool, pool)) return;       // 换台沿：作废不重建
                _pool = null;
                SetState(PlaybackState.Loading, "race_silent_rebuild");
                await LoadSourceListAsync(CancellationToken.None).ConfigureAwait(false);
                await StartTripleStandbyRaceAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception _ex) { SessionTrace.Emit($"[会话] 竞速静默重连失败交被动攒水：{_ex.Message}"); }
        });
    }

    /// <summary>补位池耗尽沿（方案档五.3）：竞速未出画回退顺序装载；已出画在错误态重装载死源带退避。</summary>
    private void OnPoolExhausted(object? sender, EventArgs e)
        => _ = HandlePoolExhaustedAsync();

    private async Task HandlePoolExhaustedAsync()
    {
        if (_stopped) return;
        if (!Volatile.Read(ref _raceLoaded))
        {
            // 竞速未出画且候选耗尽：回退顺序装载路径（评分序第一线直连起播），不空转等死
            if (_currentSource is not null) return;   // 防重入：回退沿重复触发不重复装载
            try { await PlayCurrentSourceAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception _ex) { SessionTrace.Emit($"[会话] 收口已走 Error 态事件，端壳按状态提示：{_ex.Message}"); }
            return;
        }
        if (_state == PlaybackState.Error)
        {
            // 已出画在错误态：重装载死源带退避（5 秒），给源池/网络恢复留窗口
            try { await Task.Delay(TimeSpan.FromSeconds(5), _clock).ConfigureAwait(false); }
            catch { return; }
            if (_stopped || _state != PlaybackState.Error) return;
            try { await RebuildSameSourceAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception _ex) { SessionTrace.Emit($"[会话] 收口已走 Error 态事件，端壳按状态提示：{_ex.Message}"); }
        }
    }

    /// <summary>池内路死亡沿：防快切闸记账（方案四「计换屏与补位」）；补位由池内自驱，会话不重复动作。</summary>
    private void OnPoolRouteDied(object? sender, StandbyWater route)
    {
        if (_stopped) return;
        lock (_failoverTickMs) _failoverTickMs.Enqueue(_clock.GetTimestampMs());
    }

    private async Task LoadSourceListAsync(CancellationToken ct)
    {
        _sources.Clear();
        var list = await _sourceReader.GetSourcesAsync(ChannelId, ct).ConfigureAwait(false);
        // 按优先级+质量分排序：主源在前，质量分高在前
        foreach (var s in list.OrderByDescending(s => s.QualityScore).ThenBy(s => s.Priority))
            _sources.Add(s);
        _sourceIndex = 0;
        _retryCountOnCurrentSource = 0;
    }

    private async Task PlayCurrentSourceAsync(CancellationToken ct)
    {
        if (_stopped) return;
        if (_sourceIndex >= _sources.Count)
        {
            // 备源试尽：报错收口，绝不冻帧假活
            await FailAllSourcesAsync("all_sources_failed").ConfigureAwait(false);
            throw new TaoLiveException(ErrorCode.AllSourcesFailed,
                $"频道 {ChannelId} 全部源尝试失败");
        }

        _currentSource = _sources[_sourceIndex];
        SetState(PlaybackState.Loading, $"load_source_{_sourceIndex}");
        _watchStartMs = _clock.GetTimestampMs();
        // 取票闸（vc8 主链切换致命项，对账清单#1）：Web 取票口先换真实流地址再喂内核；
        // 取不到票不吃死票硬撞——未出画报错收口（老板 12-01 令），出过画换下一线
        var url = _currentSource.Url;
        if (_tickets is not null)
        {
            // 起播并发取票（老板 2026-12-06 令「取票并发化」）：多源台起播阶段跨族竞速取票，
            // 谁先拿到真实流地址谁上画面，不按序逐线干等慢服务器；出画后换线保持单源顺序原口径
            string? resolved = null;
            if (!_everDrawn && _sources.Count > 1)
            {
                var (winner, attempted) = await ResolveTicketsConcurrentAsync(_sourceIndex, ct).ConfigureAwait(false);
                if (attempted)
                {
                    if (winner is null)
                    {
                        // 并发全败：换下一线再试（vc10 同口径②），备源试尽才收口——
                        // 取票口临时抽风不该判死整台，活备源（直连源）要有机会上
                        await AdvanceToNextSourceAsync("ticket_failed", ct).ConfigureAwait(false);
                        return;
                    }
                    _sourceIndex = winner.Value.Index;
                    _currentSource = _sources[winner.Value.Index];
                    resolved = winner.Value.Url;
                }
            }
            resolved ??= await _tickets.ResolveAsync(_currentSource, ChannelId, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(resolved))
            {
                if (_everDrawn)
                {
                    // 出过画：换下一线（此处已在自救/换线流程内，直接走核心不重入单飞守卫）
                    await AdvanceToNextSourceAsync("ticket_failed", ct).ConfigureAwait(false);
                    return;
                }
                // 起播阶段取票失败：换下一线再试（vc10 同口径②），备源试尽才收口——
                // 取票口临时抽风不该判死整台，活备源（直连源）要有机会上
                await AdvanceToNextSourceAsync("ticket_failed", ct).ConfigureAwait(false);
                return;
            }
            url = resolved;
        }
        _lastLoadedUrl = url;                       // 坏票轮换反查锚点
        _lastHeaders = BuildLoadHeaders(_currentSource, url);
        _reissueCount = 0;                          // 新一次装载重置轮换账
        _lastKernelErrorAtMs = 0;                   // 新装载清冷却账：新源按未断供起算
        _preloadedRoute = null;                     // 新装载即弃预热账（内核 Load 已释放预装载实例）
        _preDecodeActive = false;   // 按需解码账随清（预热路已弃）
        _chasing = false;
        var feedUrl = await ResolveFeedUrlAsync(_currentSource, url, ct).ConfigureAwait(false);
        await _kernel.LoadAsync(feedUrl, _lastHeaders, ct).ConfigureAwait(false);
        await _kernel.PlayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>起播并发取票（老板 2026-12-06 令「取票并发化」）：候选按主机族分组，组内同服务器
    /// 按序取票（道内排队口径，0472.org 限频实证不并发撞限），跨组 Task.WhenAny 竞速——谁先拿到
    /// 真实流地址谁上画面；胜者定，败者组 linked CTS 取消在途请求。单族候选并发不适用
    /// （Attempted=false，调用方回退原顺序口径）；全组皆败返回 (null, true)。</summary>
    private async Task<((int Index, string Url)? Winner, bool Attempted)> ResolveTicketsConcurrentAsync(
        int startIndex, CancellationToken ct)
    {
        if (_tickets is null) return (null, false);
        var tickets = _tickets;   // 闭包内空性账：局部捕获后编译器不再判可能空
        var candidates = new List<(int Index, SourceInfo Source)>();
        for (var i = startIndex; i < _sources.Count; i++)
            candidates.Add((i, _sources[i]));
        var groups = candidates
            .GroupBy(c => SourceHostFamily.Of(c.Source.Url), StringComparer.Ordinal)
            .ToList();
        if (groups.Count <= 1) return (null, false);   // 单族：并发不适用，走原顺序口径

        async Task<(int Index, string Url)?> ResolveGroupAsync(
            IEnumerable<(int Index, SourceInfo Source)> group, CancellationToken token)
        {
            foreach (var (idx, source) in group)
            {
                token.ThrowIfCancellationRequested();
                var resolved = await tickets.ResolveAsync(source, ChannelId, token).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(resolved)) return (idx, resolved);
            }
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = groups.Select(g => ResolveGroupAsync(g, linked.Token)).ToList();
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(done);
            (int Index, string Url)? winner = null;
            try { winner = await done.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { }   // 单组异常按该组败走，不拖垮其余组竞速
            if (winner is not null)
            {
                await linked.CancelAsync().ConfigureAwait(false);   // 胜者定：取消败者组在途请求
                return (winner, true);
            }
        }
        return (null, true);   // 全组皆败
    }

    /// <summary>多源叠加加速喂水口（定稿条 1/6，老板 2026-12-03 拍板）：总闸开且源为 HLS 时，
    /// 主装载改指共享水代理——主画面按段序从共享段库取水，几路进水叠起来喂主画面；总闸关或
    /// 非 HLS（直连流）回直连原址。代理起不起得来都不挡起播（起失败回直连），正在播的画面
    /// 不打断：开关即时生效=下一拍装载按新档位走。</summary>
    private async Task<string> ResolveFeedUrlAsync(SourceInfo source, string url, CancellationToken ct)
    {
        if (!SharedSegmentLibrary.MasterEnabled
            || !source.SourceType.Equals(SourceType.Hls, StringComparison.OrdinalIgnoreCase))
            return url;
        try
        {
            if (_sharedProxy is not null && _sharedProxySourceId == source.SourceId
                && _sharedProxy.ProxyUrl is { } existing)
                return existing;   // 同源重装：复用已起代理
            await DisposeSharedProxyAsync().ConfigureAwait(false);
            var proxy = new SharedWaterProxy(url, BuildLoadHeaders(source, url),
                SharedSegmentLibrary.Shared, _fetcherFactory(source));
            await proxy.StartAsync(ct).ConfigureAwait(false);
            _sharedProxy = proxy;
            _sharedProxySourceId = source.SourceId;
            // 日志瘦身令 2026-12-06：代理起属正常进展，不落账（起失败/弃装失败仍落账）
            return proxy.ProxyUrl!;
        }
        catch (Exception _ex)
        {
            SessionTrace.Emit($"[叠加] 共享水代理起失败回直连：{_ex.Message}");
            await DisposeSharedProxyAsync().ConfigureAwait(false);
            return url;
        }
    }

    private async Task DisposeSharedProxyAsync()
    {
        var proxy = _sharedProxy;
        _sharedProxy = null;
        _sharedProxySourceId = null;
        if (proxy is null) return;
        try { await proxy.DisposeAsync().ConfigureAwait(false); }
        catch (Exception _ex) { SessionTrace.Emit($"[叠加] 共享水代理弃装失败不阻断：{_ex.Message}"); }
    }

    /// <summary>
    /// 装载请求头（UA 纪律，对账清单#1）：源自带头优先；频道未带 UA 时统一兜底洗过指纹的浏览器 UA，
    /// 不让内核以缺省身份发请求（Dalvik UA 被 CDN 4xx 指纹放行口径，旧线 2026-11-27 真机实锤）。
    /// nmtv 防盗链（2026-12-03 探针实锤）：内蒙古台流（livestream-bt.nmtv.cn）必须带官网 Referer，
    /// 缺头被 CDN 拒。主机规则落代码而非种子头：存量升级库源行无 headers 字段同样生效。
    /// </summary>
    private IReadOnlyDictionary<string, string>? BuildLoadHeaders(SourceInfo source, string loadUrl)
    {
        Dictionary<string, string>? headers = null;
        if (!string.IsNullOrWhiteSpace(source.Headers))
        {
            try
            {
                var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(source.Headers);
                if (parsed is not null) headers = new Dictionary<string, string>(parsed);
            }
            catch (Exception _ex) { SessionTrace.Emit($"[会话] 头解析失败按空头走，UA 兜底照注入：{_ex.Message}"); }
        }
        headers ??= new Dictionary<string, string>();
        var hasUa = headers.Keys.Any(k => k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase));
        if (!hasUa) headers["User-Agent"] = _tickets?.FallbackUserAgent ?? "Mozilla/5.0 (Linux; Android 12) AppleWebKit/537.36 Chrome/124.0.0.0 Mobile Safari/537.36";
        if (Uri.TryCreate(loadUrl, UriKind.Absolute, out var loadUri)
            && loadUri.Host.EndsWith("nmtv.cn", StringComparison.OrdinalIgnoreCase)
            && !headers.Keys.Any(k => k.Equals("Referer", StringComparison.OrdinalIgnoreCase)))
            headers["Referer"] = "https://www.nmtv.cn/";
        return headers;
    }

    /// <summary>断流自救入口：快切下一优先级源；换台竞争时随旧会话取消。单飞守卫：并发自救只放一条。</summary>
    public async Task RequestRecoveryAsync(RecoveryReason reason, CancellationToken ct)
    {
        if (_stopped) return;
        if (Interlocked.CompareExchange(ref _failoverInFlight, 1, 0) != 0) return;   // 已有自救在跑，不叠加
        try
        {
            SetState(PlaybackState.Recovering, reason.ToString());

            _retryCountOnCurrentSource++;
            if (_retryCountOnCurrentSource > MaxRetryPerSource)
            {
                _sourceIndex++;                       // 切备源
                _retryCountOnCurrentSource = 0;
            }
            await _kernel.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await PlayCurrentSourceAsync(ct).ConfigureAwait(false);
        }
        finally { Interlocked.Exchange(ref _failoverInFlight, 0); }
    }

    /// <summary>
    /// 强制换线（Shim ForceFailover 口径归位）：单飞守卫→防快切闸→备源补队→换线/收口。
    /// 出过画的会话断流自救走此路；闸只拦换线动作，不记次数不改状态。
    /// </summary>
    internal async Task ForceFailoverAsync(string reason, CancellationToken ct)
    {
        if (_stopped) return;
        // 单飞守卫（对账清单#2）：并发错误只放一条换线路，_sourceIndex/_retryCount 不交叉
        if (Interlocked.CompareExchange(ref _failoverInFlight, 1, 0) != 0) return;
        try
        {
            await AdvanceToNextSourceAsync(reason, ct).ConfigureAwait(false);
        }
        finally { Interlocked.Exchange(ref _failoverInFlight, 0); }
    }

    /// <summary>
    /// 换屏（三备铁律 8/9 + 静默重连极致化拍板 A/B，老板 2026-12-03 令）：装载水最多的就绪热备。
    /// 对帧原子切换：热备第二实例后台解码到首帧才激活换屏接棒，旧画面播到最后一刻，零冻结零空窗；
    /// 内核不支持预装载降级先停后建（原路）。喂水窗口按旧播放深度对齐（拍板 B），起播位置≈旧播放
    /// 位置，消除内容跳变。热备没出画不换（返回 false，不占防快切闸额度）；换屏计闸账（方案四
    /// 「计换屏与补位」）；旧源处置：活着转热备收编入池（幂等），死了交池补位。
    /// </summary>
    internal async Task<bool> SwitchToStandbyAsync(string reason, CancellationToken ct)
    {
        if (_stopped || _pool is null) return false;
        if (Interlocked.CompareExchange(ref _failoverInFlight, 1, 0) != 0) return false;
        try
        {
            var nowMs = _clock.GetTimestampMs();
            var target = _pool.BestReadyStandby(_currentSource?.SourceId);
            if (target is null) return false;   // 热备没出画不换（铁律 8）：弱灌继续观察，断流交错误沿兜底
            // 换屏终检（老板 2026-12-06 令）：不同内容不换屏不占闸额度——单帧比对未过直接放弃
            // 本次换屏（热备抓到的可能是广告位/彩条等异内容），防快切闸额度留给真换屏
            if (!ContentCertify.VerifyFrame(target.Source.Url)) return false;
            if (!TryTakeFailoverSlot(nowMs)) return false;   // 防快切闸：滑窗内换屏达上限按住不切
            var from = _currentSource;
            var newSource = target.Source;
            var idx = _sources.FindIndex(s => s.SourceId == newSource.SourceId);
            if (idx >= 0) _sourceIndex = idx;
            _currentSource = newSource;
            _retryCountOnCurrentSource = 0;
            _reissueCount = 0;
            _lastKernelErrorAtMs = 0;
            _failoverCount++;
            RaiseLineAdvanced(from, newSource, _failoverCount, reason);
            // 喂水窗口对齐（拍板 B）：旧水位=落后直播头深度，新会话起播位置≈旧播放位置
            target.SetFeedWindowMs(Interlocked.Read(ref _bufferedStockMs));
            // 对帧对准（对帧精度批，老板 2026-12-04 令「进来对准，秒内」）：旧播放位置按 PDT 锚定——
            // 喂水窗口头先裁到目标段，切换后按窗口偏移寻位；无 PDT 锚点回退水位回退口径
            var (alignOffsetMs, alignBackMs) = await PrepareAlignAsync(target, ct).ConfigureAwait(false);
            var feedUrl = target.TakeFeedUrl() ?? newSource.Url;   // 本地水整包喂入；非 HLS 直连原址
            var headers = BuildLoadHeaders(newSource, feedUrl);
            // 对帧原子切换（拍板 A）：预热命中直接激活；未命中现场预装载——旧画面全程播到激活沿，零冻结
            var (switched, crossOffsetMs) = await TryAtomicSwitchAsync(target, feedUrl, headers).ConfigureAwait(false);
            if (switched)
            {
                _lastLoadedUrl = feedUrl;
                _lastHeaders = headers;
                _preloadedRoute = null;   // 预热实例已转正
                _preDecodeActive = false;   // 按需解码账随清（预热路已弃）
                _chasing = false;
                // 对帧对音（终版口径②）：跨源指纹对上=按实测偏移寻位（直接量得新旧位置差，比 PDT 估算准）；
                // 同源对上/未比对=沿 PDT 窗口口径寻位。负偏移（新源落后）直播无法前进，交 PDT 口径
                if (crossOffsetMs is { } fpOff && fpOff > 0)
                    await SeekAlignedAsync(null, fpOff).ConfigureAwait(false);
                else
                    await SeekAlignedAsync(alignOffsetMs, alignBackMs).ConfigureAwait(false);   // 激活即寻位
                if (from is not null) _pool.AdoptStandby(from);
                return true;
            }
            // 降级：先停后建（内核不支持预装载或预装载/激活失败；Win 内核走此路）
            await _kernel.StopAsync(CancellationToken.None).ConfigureAwait(false);
            _lastLoadedUrl = feedUrl;
            _lastHeaders = headers;
            _preloadedRoute = null;
            _preDecodeActive = false;   // 按需解码账随清（预热路已弃）
            _chasing = false;
            await _kernel.LoadAsync(_lastLoadedUrl, _lastHeaders, CancellationToken.None).ConfigureAwait(false);
            await _kernel.PlayAsync(CancellationToken.None).ConfigureAwait(false);
            await SeekAlignedAsync(alignOffsetMs, alignBackMs).ConfigureAwait(false);   // 降级路同口径寻位
            // 旧源处置（铁律 9）：活着转热备继续攒水（已在池幂等不动），确认死了交池补位
            if (from is not null) _pool.AdoptStandby(from);
            return true;
        }
        finally { Interlocked.Exchange(ref _failoverInFlight, 0); }
    }

    /// <summary>对帧对准准备（对帧精度批，老板 2026-12-04 令「进来对准，秒内」）：换屏前取旧播放位置
    /// 绝对时刻（PDT 锚点）——热备喂水窗口头裁到目标段，算出窗口内寻位偏移（亚秒级段内微调）；
    /// 无 PDT 锚点回退水位回退口径（出过画且读数可靠才给，防攒流期大水位倒回）。返回 (窗口偏移, 回退量)。</summary>
    private async Task<(long OffsetMs, long BackMs)> PrepareAlignAsync(StandbyWater target, CancellationToken ct)
    {
        long backMs = 0;
        if (_everDrawn && Interlocked.Read(ref _bufferedStockMs) > 500)
            backMs = Math.Min(Interlocked.Read(ref _bufferedStockMs) + 300, 15_000);
        try
        {
            var stats = await _kernel.GetBufferStatsAsync(ct).ConfigureAwait(false);
            if (stats.PositionPdtMs is not { } oldPosPdt || oldPosPdt <= 0) return (0, backMs);
            target.AlignToPdtMs(oldPosPdt);   // 窗口头先裁到目标段（尽力对齐，绝不硬凑）
            if (target.HeadPdtMs is not { } headPdt) return (0, backMs);
            var off = oldPosPdt - headPdt;
            var winDur = target.WindowDurationMs;
            if (off < 0 || winDur <= 1500) return (0, backMs);   // 目标已滚出窗口：交内核沿窗口头钳制
            // 日志瘦身令 2026-12-06：换屏对准属正常流程，不落账（对准失败仍落账）
            return (Math.Min(off, winDur - 1500), backMs);
        }
        catch (Exception _ex) { SessionTrace.Emit($"[对帧] 对准准备失败按回退口径：{_ex.Message}"); return (0, backMs); }
    }

    /// <summary>对帧寻位（对帧精度批）：窗口偏移优先（PDT 锚点，亚秒级）；无锚点回退水位回退。
    /// 内核不支持寻位能力=现状口径（不寻位不挡换屏）。</summary>
    private async Task SeekAlignedAsync(long? windowOffsetMs, long fallbackBackMs)
    {
        if (_kernel is not IPositionSeekKernel seek) return;
        try
        {
            if (windowOffsetMs is { } off)
                await seek.SeekToWindowOffsetAsync(off, CancellationToken.None).ConfigureAwait(false);
            else if (fallbackBackMs > 0)
            {
                // 日志瘦身令 2026-12-06：水位回退对准属正常流程，不落账（寻位失败仍落账）
                await seek.SeekBackAsync(fallbackBackMs, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception _ex) { SessionTrace.Emit($"[对帧] 寻位失败不致命：{_ex.Message}"); }
    }

    /// <summary>对帧原子切换（拍板 A）：预热命中零等待激活；未命中现场预装载（第二实例离屏解码到
    /// 首帧）再激活。返回 false=内核不支持或预装载/激活失败，调用方走先停后建降级。
    /// 对帧对音（老板 2026-12-06 终版口径）：激活前指纹比对——同源硬比对双对上才激活；跨源感知
    /// 对齐算实测偏移随激活返回交寻位；指纹未就绪不空等、2 秒对不上落账，均走兜底
    /// （直接激活+静音过渡已接住）。返回 (是否切换成功, 跨源实测偏移毫秒)。</summary>
    private async Task<(bool Switched, long? CrossOffsetMs)> TryAtomicSwitchAsync(StandbyWater target, string feedUrl, IReadOnlyDictionary<string, string>? headers)
    {
        if (_kernel is not IPreloadCapableKernel pre) return (false, null);
        try
        {
            if (!ReferenceEquals(_preloadedRoute, target))
            {
                // 未预热（或预热的是别的路）：现场预装载，旧画面继续播不被打断
                var ok = await pre.PreloadAsync(feedUrl, headers, CancellationToken.None).ConfigureAwait(false);
                if (!ok || _stopped) { await pre.DiscardPreloadedAsync().ConfigureAwait(false); return (false, null); }
            }
            // 对帧对音比对（终版口径①②③）：预热路径指纹已前置积累，即刻出结果；
            // 现场预装载指纹未就绪不空等直接兜底（静音过渡接住）
            // 备路按需解码（卡屏审查高危批）：比对前确保在解——停解态指纹空窗，先开解再比对
            if (_kernel is IPreloadDecodeControlKernel ctl && !_preDecodeActive)
            {
                if (await ctl.ResumePreloadDecodeAsync(CancellationToken.None).ConfigureAwait(false))
                    _preDecodeActive = true;
            }
            var crossOffsetMs = await CompareFingerprintsBeforeActivateAsync().ConfigureAwait(false);
            if (_stopped) { await pre.DiscardPreloadedAsync().ConfigureAwait(false); return (false, null); }
            if (!await pre.ActivatePreloadedAsync(CancellationToken.None).ConfigureAwait(false))
            {
                await pre.DiscardPreloadedAsync().ConfigureAwait(false);
                return (false, null);
            }
            return (true, crossOffsetMs);
        }
        catch
        {
            try { await pre.DiscardPreloadedAsync().ConfigureAwait(false); } catch { }
            return (false, null);
        }
    }

    /// <summary>对帧对音激活前比对（终版口径①②③）：同源硬比对双对上=直接激活（PDT 窗口寻位照旧）；
    /// 跨源互相关对上=返回实测偏移（激活后按偏移寻位）；预装首帧疑似黑帧/静帧、指纹未就绪或
    /// 2 秒内对不上=落账走兜底（直接激活，静音过渡已接住咔哒声）。返回 null=未量得偏移。</summary>
    private async Task<long?> CompareFingerprintsBeforeActivateAsync()
    {
        if (_kernel is not IFingerprintCapableKernel fpk) return null;
        try
        {
            // 限时 2 秒（终版口径③兜底）：预热期指纹已积累通常即刻出结果；未就绪不空等
            var deadline = Environment.TickCount64 + 2_000;
            while (true)
            {
                if (_stopped) return null;
                if (!fpk.TryGetFingerprints(out var mainAudio, out var preAudio, out _, out var blockMs))
                    return null;   // 指纹未就绪：不等待直接兜底（静音过渡已接住）
                if (fpk.IsPreloadFrameSuspicious)
                {
                    SessionTrace.Emit("[对帧] 预装首帧疑似黑帧/静帧，落账走兜底");
                    return null;
                }
                if (FingerprintMatcher.MatchSameSource(mainAudio, preAudio))
                    return null;   // 同源双对上：直接激活，PDT 窗口寻位照旧
                if (FingerprintMatcher.AlignCrossSource(mainAudio, preAudio, blockMs) is { } offMs)
                    return offMs;   // 跨源对上：实测偏移交寻位
                if (Environment.TickCount64 >= deadline)
                {
                    SessionTrace.Emit("[对帧] 指纹 2 秒未对上，落账走兜底");
                    return null;
                }
                await Task.Delay(100).ConfigureAwait(false);   // 窗口滚动再试
            }
        }
        catch (Exception _ex) { SessionTrace.Emit($"[对帧] 指纹比对异常走兜底：{_ex.Message}"); return null; }
    }

    /// <summary>热备预热（拍板 D）：弱灌预警带即把水最多的就绪热备预装载到首帧待命，真换屏时
    /// 激活零等待。预热单飞；解码器并发不足三路不预热（防挤占在屏路）。</summary>
    private async Task PrewarmStandbyAsync(StandbyWater target)
    {
        if (_stopped || _pool is null) return;
        if (_kernel is not IPreloadCapableKernel pre) return;
        if (_kernel is IDecoderCapacity dc && dc.DecoderInstanceCap < 3) return;
        if (Interlocked.CompareExchange(ref _prewarmInFlight, 1, 0) != 0) return;
        try
        {
            if (_stopped || ReferenceEquals(_preloadedRoute, target)) return;
            var feed = target.TakeFeedUrl();
            if (feed is null) return;
            target.SetFeedWindowMs(Interlocked.Read(ref _bufferedStockMs));
            var headers = BuildLoadHeaders(target.Source, feed);
            var ok = await pre.PreloadAsync(feed, headers, CancellationToken.None).ConfigureAwait(false);
            if (ok && !_stopped) { _preloadedRoute = target; _preDecodeActive = false; }   // 首帧沿内核已自动停手（按需解码）
        }
        catch (Exception _ex) { SessionTrace.Emit($"[会话] 预热失败不致命走降级：{_ex.Message}"); }
        finally { Interlocked.Exchange(ref _prewarmInFlight, 0); }
    }

    /// <summary>防快切闸额度（方案四「计换屏与补位，竞速起播不计」）：滑窗未满记一笔放行，满则按住。
    /// 未出画不设限（起播阶段换线受备源队列天然封顶，同 AdvanceToNextSource 口径）。</summary>
    private bool TryTakeFailoverSlot(long nowMs)
    {
        lock (_failoverTickMs)
        {
            while (_failoverTickMs.Count > 0 && nowMs - _failoverTickMs.Peek() >= (long)FailoverThrottleWindow.TotalMilliseconds)
                _failoverTickMs.Dequeue();
            if (_everDrawn && _failoverTickMs.Count >= (FailoverCapOverride ?? FailoverCapPerMin)) return false;
            _failoverTickMs.Enqueue(nowMs);
            return true;
        }
    }

    /// <summary>换线核心（调用方持单飞守卫）：防快切闸→备源补队→换线/收口。
    /// vc10 排查补：闸只拦出过画会话的连环换线（治同秒死循环）；起播阶段未出画时换线本身
    /// 受备源队列天然封顶，若也被闸按住会无人重驱、卡死在加载态——起播换线不过闸。</summary>
    private async Task AdvanceToNextSourceAsync(string reason, CancellationToken ct)
    {
        // 防快切闸：滑窗内真实换线达上限即按住不切（同秒连环换线死循环形态由闸兜底）
        var nowMs = _clock.GetTimestampMs();
        if (_everDrawn)
        {
            lock (_failoverTickMs)
            {
                while (_failoverTickMs.Count > 0 && nowMs - _failoverTickMs.Peek() >= (long)FailoverThrottleWindow.TotalMilliseconds)
                    _failoverTickMs.Dequeue();
                if (_failoverTickMs.Count >= (FailoverCapOverride ?? FailoverCapPerMin))
                    return;   // 按住不切：守卫泵下一拍重入
            }
        }
        // 备源补队：队列耗尽先回源池复核（读库快照可能已更新——探活/订阅刷新后新源生效）
        if (_sourceIndex + 1 >= _sources.Count)
        {
            try
            {
                var fresh = await _sourceReader.GetSourcesAsync(ChannelId, ct).ConfigureAwait(false);
                foreach (var s in fresh.OrderByDescending(s => s.QualityScore).ThenBy(s => s.Priority))
                    if (!_sources.Any(x => x.SourceId == s.SourceId))
                        _sources.Add(s);
            }
            catch (Exception _ex) { SessionTrace.Emit($"[会话] 复核失败按原队列走收口：{_ex.Message}"); }
        }
        if (_sourceIndex + 1 < _sources.Count)
        {
            var from = _currentSource;
            var alignBackMs = CaptureAlignBackMs();   // 对帧对准（对帧精度批）：换线前记旧播放深度
            _sourceIndex++;
            _retryCountOnCurrentSource = 0;
            _failoverCount++;
            lock (_failoverTickMs) { _failoverTickMs.Enqueue(nowMs); }   // 只记真实换线，被闸按住的尝试不占额度
            RaiseLineAdvanced(from, _sources[_sourceIndex], _failoverCount, reason);
            await _kernel.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await PlayCurrentSourceAsync(ct).ConfigureAwait(false);
            await SeekAlignedAsync(null, alignBackMs).ConfigureAwait(false);   // 对帧对准：回退旧水位续播
        }
        else
        {
            await FailAllSourcesAsync(reason).ConfigureAwait(false);
        }
    }

    /// <summary>手动重试（Shim RebuildSameSource 口径）：当前源原样重连，不推进队列。
    /// 对帧对准（对帧精度批，老板 2026-12-04 令「进来对准，秒内」）：重连后从直播边回退旧水位续播，
    /// 消除重连跳直播头的内容前跳；未出画/零帧重建读数不可靠跳过（防攒流期大水位倒回）。</summary>
    internal async Task RebuildSameSourceAsync(CancellationToken ct)
    {
        if (_stopped || _currentSource is null) return;
        _retryCountOnCurrentSource = 0;
        var alignBackMs = CaptureAlignBackMs();
        await _kernel.StopAsync(CancellationToken.None).ConfigureAwait(false);
        SetState(PlaybackState.Loading, "manual_retry");
        // 取票闸：同源重连也先换新票（死票重装同撞）；换不到按原地址走（直连源原样重连）
        var url = _currentSource.Url;
        if (_tickets is not null)
        {
            var resolved = await _tickets.ResolveAsync(_currentSource, ChannelId, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(resolved)) url = resolved;
        }
        _lastLoadedUrl = url;
        _lastHeaders = BuildLoadHeaders(_currentSource, url);
        _reissueCount = 0;
        _preloadedRoute = null;                     // 新装载即弃预热账（内核 Load 已释放预装载实例）
        _preDecodeActive = false;   // 按需解码账随清（预热路已弃）
        _chasing = false;
        var feedUrl = await ResolveFeedUrlAsync(_currentSource, url, ct).ConfigureAwait(false);
        await _kernel.LoadAsync(feedUrl, _lastHeaders, ct).ConfigureAwait(false);
        await _kernel.PlayAsync(ct).ConfigureAwait(false);
        await SeekAlignedAsync(null, alignBackMs).ConfigureAwait(false);   // 对帧对准：回退旧水位续播
    }

    /// <summary>手动换线（界面备源列表点选）：切到指定线重连。
    /// 对帧对准（对帧精度批）：换线后按旧播放位置回退续播（跨源尽力，PDT 对不上按水位口径）。</summary>
    internal async Task SwitchLineAsync(int lineIndex, CancellationToken ct, string reason = "手动换线")
    {
        if (_stopped || lineIndex < 0 || lineIndex >= _sources.Count) return;
        var from = _currentSource;
        var alignBackMs = CaptureAlignBackMs();
        _sourceIndex = lineIndex;
        _retryCountOnCurrentSource = 0;
        _failoverCount++;
        RaiseLineAdvanced(from, _sources[lineIndex], _failoverCount, reason);
        await _kernel.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await PlayCurrentSourceAsync(ct).ConfigureAwait(false);
        await SeekAlignedAsync(null, alignBackMs).ConfigureAwait(false);   // 对帧对准：回退旧水位续播
    }

    /// <summary>对帧回退量（对帧精度批）：出过画且水位读数可靠才给（旧水位+300ms 余量，上限 15 秒）；
    /// 未出画/攒流期读数不可靠返回 0（防大水位倒回重放）。</summary>
    private long CaptureAlignBackMs()
        => _everDrawn && Interlocked.Read(ref _bufferedStockMs) > 500
            ? Math.Min(Interlocked.Read(ref _bufferedStockMs) + 300, 15_000)
            : 0;

    /// <summary>按 URL 换线（老板令 12-02 19:2x 手动选源）：列表点选源行按地址定位，找不到不动。</summary>
    public async Task SwitchToUrlAsync(string url, CancellationToken ct)
    {
        var idx = _sources.FindIndex(s => string.Equals(s.Url, url, StringComparison.Ordinal));
        if (idx < 0 || idx == _sourceIndex) return;
        await SwitchLineAsync(idx, ct).ConfigureAwait(false);
    }

    private void RaiseLineAdvanced(SourceInfo? from, SourceInfo to, int attempt, string reason)
    {
        try { LineAdvanced?.Invoke(this, new FailoverNoticeEventArgs(from, to, attempt, reason)); }
        catch (Exception _ex) { SessionTrace.Emit($"[会话] 通知失败不拖垮换线：{_ex.Message}"); }
    }

    /// <summary>后台恢复（Shim ResumeAfterBackground 口径归位，对账清单#7）：后台超阈重接直播边缘，短后台直接续播。</summary>
    internal async Task ResumeAfterBackgroundAsync(long pausedMs, CancellationToken ct)
    {
        if (_stopped) return;
        if (pausedMs > ResumeRebuildThresholdMs)
        {
            await RebuildSameSourceAsync(ct).ConfigureAwait(false);   // 长后台：直播边缘已过，重接当前源
            return;
        }
        try { await _kernel.PlayAsync(ct).ConfigureAwait(false); }
        catch (Exception _ex) { SessionTrace.Emit($"[会话] 短后台续播失败交自救泵：{_ex.Message}"); }
    }

    /// <summary>弱灌检测（Shim CheckProactiveFailover 口径）：库存低于主动线且读数可靠→报弱灌。
    /// 主动线接端壳下发档（老板 2026-12-02 令「没接线的全部接线」）：覆盖档 ?? 出厂 1000ms。
    /// 三备弱灌判定口径（老板 12-02 令）：读数通道区分「未上报」与「上报真实 0」——未上报不判
    /// （防坏数据误报），上报真实 0 判弱灌（半死源不报错但没水，正是弱灌线该管的）。
    /// 探活版无感切回退役（三备定稿四）：换屏/补位由三备池接管，不再主动切回主源。</summary>
    internal async Task CheckProactiveFailoverAsync()
    {
        if (_stopped || _state != PlaybackState.Playing) return;
        try
        {
            var floorMs = WeakFillFloorOverride ?? MainSignalWaterFloorMs;
            var stats = await _kernel.GetBufferStatsAsync(CancellationToken.None).ConfigureAwait(false);
            if (!stats.HasReading || _currentSource is null) return;
            Interlocked.Exchange(ref _bufferedStockMs, stats.BufferedDurationMs);   // 每拍刷新深度账：换屏窗口对齐用最新读数
            // 变速追帧（拍板 C）：深落后（水位超深追线）1.1x 慢追，回带内回 1.0；短距不追不跳免顿挫
            await PumpChaseAsync(stats.BufferedDurationMs).ConfigureAwait(false);
            // 备路按需解码泵（卡屏审查高危批，老板 2026-12-06 令④）：进预警带才开解攒指纹，
            // 水位回健康带（≥3 秒）停手——预热期不空耗解码器
            await PumpPreloadDecodeAsync(stats.BufferedDurationMs).ConfigureAwait(false);
            // 弱灌双档（拍板 D）：预警带（<3 秒）先预热热备备好动作；真弱灌线（<1 秒）才换屏
            if (stats.BufferedDurationMs >= PreWarnFloorMs) return;
            if (stats.BufferedDurationMs < floorMs)
            {
                WeakFillDetected?.Invoke(this, _currentSource);
                // 弱灌双触发（方案三）：多源台→换屏到水最多的就绪热备（热备没出画不换，铁律 8）；
                // 单源台→重装载自己兜底（铁律 2，全方案唯一保留重试的场景），过防快切闸防连环重装
                if (_pool is not null)
                    _ = SwitchToStandbyAsync("weak_fill", CancellationToken.None);
                else if (TryTakeFailoverSlot(_clock.GetTimestampMs()))
                    _ = RebuildSameSourceAsync(CancellationToken.None);
            }
            else if (_pool is not null)
            {
                // 预警带：预热热备（拍板 D），换屏动作提前备好，真到线零等待
                var target = _pool.BestReadyStandby(_currentSource.SourceId);
                if (target is not null) _ = PrewarmStandbyAsync(target);
            }
        }
        catch (Exception _ex) { SessionTrace.Emit($"[会话] 读数失败不报弱灌：{_ex.Message}"); }
    }

    /// <summary>备路按需解码泵（卡屏审查高危批，老板 2026-12-06 令④）：预热实例备到首帧就停手，
    /// 进预警带（<3 秒）才开解攒指纹，水位回健康带（≥3 秒）停解。换屏比对中不扰（指纹在攒）；
    /// 预热路已弃时同步清账。异常落账不致命（激活沿有静音过渡+对准寻位兜底）。</summary>
    private async Task PumpPreloadDecodeAsync(long waterMs)
    {
        if (_kernel is not IPreloadDecodeControlKernel ctl) return;
        try
        {
            if (_preloadedRoute is null)
            {
                if (_preDecodeActive) { await ctl.PausePreloadDecodeAsync(CancellationToken.None).ConfigureAwait(false); _preDecodeActive = false; }
                return;
            }
            if (Volatile.Read(ref _failoverInFlight) != 0) return;   // 换屏比对中不扰：指纹正在攒
            if (waterMs < PreWarnFloorMs && !_preDecodeActive)
            {
                if (await ctl.ResumePreloadDecodeAsync(CancellationToken.None).ConfigureAwait(false))
                    _preDecodeActive = true;
            }
            else if (waterMs >= PreWarnFloorMs && _preDecodeActive)
            {
                await ctl.PausePreloadDecodeAsync(CancellationToken.None).ConfigureAwait(false);
                _preDecodeActive = false;
            }
        }
        catch (Exception _ex) { SessionTrace.Emit($"[会话] 按需解码泵异常不致命：{_ex.Message}"); }
    }

    /// <summary>变速追帧泵（拍板 C）：水位超深追线=深落后直播头，1.1x 慢追；回到带内回 1.0。
    /// 内核不支持变速记一次账后不再尝试（跳边兜底仍在）。</summary>
    private async Task PumpChaseAsync(long bufferedMs)
    {
        if (_kernel is not IPlaybackSpeedKernel speed || _speedUnsupported) return;
        try
        {
            if (!_chasing && bufferedMs > ChaseHighMs)
            {
                if (await speed.SetSpeedAsync(ChaseSpeed, CancellationToken.None).ConfigureAwait(false))
                    _chasing = true;
                else
                    _speedUnsupported = true;
            }
            else if (_chasing && bufferedMs <= ChaseRestoreMs)
            {
                // 回速失败不记「不支持」账（内核已在 1.1x 上，误记=永久快进不回原速，红2 审查项）：
                // 保持 _chasing=true 下拍重试，直到回速成功
                if (await speed.SetSpeedAsync(1.0f, CancellationToken.None).ConfigureAwait(false))
                    _chasing = false;
            }
        }
        catch { _speedUnsupported = true; }
    }

    private async Task FailAllSourcesAsync(string reason)
    {
        // 错误提示带码（老板 12-02 拍板②）：收口原因拼最近内核错误码与消息，经 Reason 到界面
        if (!string.IsNullOrEmpty(_lastErrorCode))
            reason = $"{reason}|last_error={_lastErrorCode}:{_lastErrorMessage}";
        // 判死改真（老板 2026-12-06 令）：内部渲染类归因随收口原因上屏——端壳失败终态沿据此
        // 跳过健康账红叉写穿（台没死，是本机内部问题，不冤标台）
        if (LastFaultInternal)
            reason = $"{reason}|internal_render";
        SetState(PlaybackState.Error, reason);
        _gate?.SetPlaybackActive(false);   // 收口即停播：资源闸回无播放口径
        try { await _kernel.StopAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception _ex) { SessionTrace.Emit($"[会话] 停止失败不阻断收口：{_ex.Message}"); }
    }

    private void OnFirstFrame(object? sender, FirstFrameEventArgs e)
    {
        if (_stopped) return;
        _everDrawn = true;   // 出画账先记再走状态机（重复首帧事件也保账）
        Interlocked.Exchange(ref _fatalErrorStreak, 0);   // 出画即清连击账：恢复播放重新计（拍板③口径）
        if (_state == PlaybackState.Playing) return;
        SetState(PlaybackState.Playing, "first_frame");
        _gate?.SetPlaybackActive(true);   // 出画即播放期：后台动作过水位闸
    }

    private void OnBufferingChanged(object? sender, BufferingEventArgs e)
    {
        if (_stopped) return;
        Interlocked.Exchange(ref _bufferedStockMs, e.Stats.BufferedDurationMs);   // 界面读数泵直读（Shim BufferedStockMs 口径）
        // 水位回报（老板 2026-12-02 令）：播放期水位进资源闸，中线以上放行后台；
        // 目标水位=持续播放水位档（与端壳下发内核的 OngoingWatermarkMs 同源口径）
        if (_state == PlaybackState.Playing)
            _gate?.SetPlaybackWaterMs(e.Stats.BufferedDurationMs, BufferConfigDefaults.OngoingWatermarkMs);
    }

    private void OnKernelError(object? sender, KernelErrorEventArgs e)
    {
        if (_stopped) return;
        _lastErrorCode = e.Code.ToString();               // 错误记账：收口提示带码（老板 12-02 拍板②）
        _lastErrorMessage = e.Message;                    // 契约非空默认空串，不写 ?? 保成员空状态干净
        LastFaultInternal = e.IsInternalRender;           // 归因记账：失败终态沿健康账红叉分诊用（判死改真）
        // 机型降级（方案档五.4）：解码实例创建失败自动再降一级——池容量减一并弃装水位最少的路
        //（在屏路正出画必保，只弃热备）
        if (e.IsDecoderCapabilityIssue) _pool?.Degrade(_currentSource?.SourceId);
        // 判死改真·分诊（老板 2026-12-06 令）：内部渲染类错误不进断联链——不记冷却账、不进致命连击账、
        // 不触发换屏/换线/换源自救（源没死有水，撞源=白撞风控）；交壳层零帧守卫按水位分诊兜底。
        if (e.IsInternalRender)
        {
            SessionTrace.Emit($"[会话] 内部渲染类错误不进断联链：{e.Message}");
            return;
        }
        // 弱网沿（解法4，老板 2026-12-06 令）：弱网期内核报错只留错误码/消息记账——不进冷却账、
        // 不进致命连击账、不触发换线；弱网下换源=白撞风控，等网络恢复由水位分诊自然续上
        if (_gate?.IsWeakNetwork == true)
        {
            SessionTrace.Emit($"[会话] 弱网期内核错误只记账不动作：{e.Message}");
            return;
        }
        _lastKernelErrorAtMs = _clock.GetTimestampMs();   // 冷却账：源已知断供起算（vc177 断粮快切输入）
        // 坏票轮换（vc165 口径归位，对账清单#1）：清单 4xx（票失效/防盗链拒绝）或直播流提前结束，
        // 先按播放地址反查换新票重装同源——换不动或超封顶才上抛交自救，不吃缓存死票硬撞。
        // vc10 排查补：直连源没有票可换（轮换账按播放地址反查必落空），跳过轮换直接交自救，省一轮空转
        if (IsReissueEligible(e.Message) && !IsDirectSource && _tickets is not null && _lastLoadedUrl is not null)
        {
            var attempt = Interlocked.Increment(ref _reissueCount);
            if (attempt <= MaxReissuePerPlay && Interlocked.CompareExchange(ref _reissueInFlight, 1, 0) == 0)
            {
                _ = ReissueAndReloadAsync();
                return; // 轮换中不上抛：自救让路
            }
            // 封顶上抛（vc187 口径）：消息带「坏票轮换封顶」明确标记，会话层凭出画账决定换线还是收口
            e = new KernelErrorEventArgs { Code = e.Code, Message = $"坏票轮换封顶（{e.Message}）@ {_lastLoadedUrl}" };
        }
        // 出过画的会话：断流自救升级换线不断链（12:47 云测实锤口径）
        if (_everDrawn)
        {
            // 断流硬上限（老板 12-02 拍板③）：出画后连续致命错误达 5 次，停止重试终态收口提示，
            // 不再走 ForceFailover 空转；首帧恢复出画即清零重计。
            // 老板 12-04 令：档位含「不限制」（哨兵 0）——0=永不判死，只计数不收口。
            var fatalCap = FatalErrorStreakCap;
            if (fatalCap > 0 && Interlocked.Increment(ref _fatalErrorStreak) >= fatalCap)
            {
                _ = Task.Run(async () =>
                {
                    try { await FailAllSourcesAsync("fatal_error_cap").ConfigureAwait(false); }
                    catch (Exception _ex) { SessionTrace.Emit($"[会话] 收口已走 Error 态事件，端壳按状态提示：{_ex.Message}"); }
                });
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    // 三备优先（铁律 1/8）：先换屏到水最多的就绪热备（对帧无感不黑屏）；
                    // 没有就绪热备退回顺序换线（冷装载兜底，不冻帧假活）
                    if (!await SwitchToStandbyAsync(e.Message, CancellationToken.None).ConfigureAwait(false))
                        await ForceFailoverAsync(e.Message, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception _ex) { SessionTrace.Emit($"[会话] 收口已走 Error 态事件，端壳按状态提示：{_ex.Message}"); }
            });
            return;
        }
        // 起播阶段（未出画）内核错误：换下一线再试（vc10 修「秒断」根子②，老板 12-02 真机令
        // 「问题大概率在链接过程和判断」）——12-01 令「直接报错」治的是同源死循环（同秒起播失败
        // →Failed→Buffering 原地打转），不是叫一台只错一线就整台收口；换线走既有单飞守卫+防快切闸，
        // 备源试尽才收口，界面上仍是失败终态不空转。
        // vc3 审查修 2026-12-02：原直调 AdvanceToNextSourceAsync 绕过单飞守卫——坏票轮换失败重入
        // OnKernelError 与原始错误沿并发时两路同时推进 _sourceIndex，源队列账目交叉；统一过 CAS 守卫。
        _ = Task.Run(async () =>
        {
            if (Interlocked.CompareExchange(ref _failoverInFlight, 1, 0) != 0) return;
            try { await AdvanceToNextSourceAsync("startup_error", CancellationToken.None).ConfigureAwait(false); }
            catch (Exception _ex) { SessionTrace.Emit($"[会话] 收口已走 Error 态事件，端壳按状态提示：{_ex.Message}"); }
            finally { Interlocked.Exchange(ref _failoverInFlight, 0); }
        });
    }

    /// <summary>坏票轮换资格：清单 4xx（票失效/防盗链拒绝）或直播流提前结束——都按「票死了」处理换新票。</summary>
    private static bool IsReissueEligible(string message)
        => message.Contains("BAD_HTTP_STATUS", StringComparison.OrdinalIgnoreCase)
           || message.Contains("live stream ended", StringComparison.OrdinalIgnoreCase);

    /// <summary>当前源是否直连（票种空或 direct，口径同供给侧「未登记按 direct」）：直连无票可换。</summary>
    private bool IsDirectSource
        => _currentSource is null
           || string.IsNullOrWhiteSpace(_currentSource.TicketKind)
           || _currentSource.TicketKind.Equals("direct", StringComparison.OrdinalIgnoreCase);

    /// <summary>换新票重装同源：换不到新票或重装再败则上抛交自救，绝不无限轮换。</summary>
    private async Task ReissueAndReloadAsync()
    {
        try
        {
            var newUrl = await _tickets!.ReissueAsync(_lastLoadedUrl!, CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrEmpty(newUrl) || _stopped)
            {
                Interlocked.Exchange(ref _reissueInFlight, 0);
                OnKernelError(this, new KernelErrorEventArgs { Code = ErrorCode.Internal, Message = "坏票轮换失败" });
                return;
            }
            _lastLoadedUrl = newUrl;
            _preloadedRoute = null;             // 新装载即弃预热账（内核 Load 已释放预装载实例）
            _preDecodeActive = false;   // 按需解码账随清（预热路已弃）
            _chasing = false;
            await _kernel.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await _kernel.LoadAsync(newUrl, _lastHeaders, CancellationToken.None).ConfigureAwait(false);
            await _kernel.PlayAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_stopped) return;
            OnKernelError(this, new KernelErrorEventArgs { Code = ErrorCode.Internal, Message = ex.Message });
        }
        finally { Interlocked.Exchange(ref _reissueInFlight, 0); }
    }

    private void SetState(PlaybackState newState, string reason)
    {
        PlaybackState old;
        lock (_stateLock)
        {
            if (_state == newState) return;
            old = _state;   // vc3 审查修 2026-12-02：前态先存再改账——原实现在锁外读 _state 构造事件，
            _state = newState;   // OldState 恒等于 NewState，L4 SourceSwitched 判前态永假（换源打点全断）
        }
        StateChanged?.Invoke(this, new SessionEventArgs { OldState = old, NewState = newState, Reason = reason });
    }

    internal async Task StopInternalAsync()
    {
        if (_stopped) return;
        _stopped = true;
        var watched = (int)Math.Clamp((_clock.GetTimestampMs() - _watchStartMs) / 1000, 0, int.MaxValue);
        if (_state is PlaybackState.Playing or PlaybackState.Recovering && watched > 0)
        {
            try { await _watchStats.RecordAsync(ChannelId, watched, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception _ex) { SessionTrace.Emit($"[会话] 习惯统计失败不拖垮播放：{_ex.Message}"); }
        }
        _gate?.SetPlaybackActive(false);   // 停播清水位：资源闸回无播放口径
        _preloadedRoute = null;            // 停机清预热账（内核 Stop 已释放预装载实例）
        _preDecodeActive = false;   // 按需解码账随清（预热路已弃）
        _chasing = false;
        try { await _kernel.StopAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception _ex) { SessionTrace.Emit($"[会话] 停止失败不阻断换台：{_ex.Message}"); }
        // 切台/停机弃装三路（方案档五.5）：幂等弃装全部攒水路与本地水服务，防快速连切实例累积
        await DisposeSharedProxyAsync().ConfigureAwait(false);   // 共享水代理随会话弃装（叠加取水口）
        var pool = _pool;
        _pool = null;
        if (pool is not null) await DisposePoolAsync(pool).ConfigureAwait(false);
        SetState(PlaybackState.Idle, "stop");
    }

    /// <summary>弃池助手（竞速静默重连与停机共用）：退订四事件+幂等弃装，失败不阻断调用方流程。</summary>
    private async Task DisposePoolAsync(TripleStandbyPool pool)
    {
        pool.WinnerReady -= OnRaceWinnerReady;
        pool.RaceTimedOut -= OnRaceTimedOut;
        pool.PoolExhausted -= OnPoolExhausted;
        pool.RouteDied -= OnPoolRouteDied;
        try { await pool.DisposeAsync().ConfigureAwait(false); }
        catch (Exception _ex) { SessionTrace.Emit($"[会话] 弃装失败不阻断停机：{_ex.Message}"); }
    }

    public async ValueTask DisposeAsync()
    {
        await StopInternalAsync().ConfigureAwait(false);
        _kernel.ErrorOccurred -= OnKernelError;
        _kernel.FirstFrameRendered -= OnFirstFrame;
        _kernel.BufferingChanged -= OnBufferingChanged;
    }

    /// <summary>同步释放：仅退订内核事件；停止流程由 SessionManager 先行调用 StopInternalAsync 负责。</summary>
    public void Dispose()
    {
        _kernel.ErrorOccurred -= OnKernelError;
        _kernel.FirstFrameRendered -= OnFirstFrame;
        _kernel.BufferingChanged -= OnBufferingChanged;
    }
}

/// <summary>缓冲档位出厂默认（与端壳 AdvancedTuning 下发值同源；会话层水位回报目标口径）。</summary>
internal static class BufferConfigDefaults
{
    public const long OngoingWatermarkMs = 30_000;
}

/// <summary>换线通知载荷（界面换源打点/黑屏埋点起点）：前后源与真实换线次数。</summary>
public sealed class FailoverNoticeEventArgs(SourceInfo? from, SourceInfo to, int attempt, string reason) : EventArgs
{
    public SourceInfo? From { get; } = from;
    public SourceInfo To { get; } = to;
    public int Attempt { get; } = attempt;
    public string Reason { get; } = reason;
}

internal static class TimeProviderExt
{
    public static long GetTimestampMs(this TimeProvider tp) => tp.GetTimestamp() / 1_000_000;
}
