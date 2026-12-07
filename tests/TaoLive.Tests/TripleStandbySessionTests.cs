extern alias l3session;

using TaoLive.Contracts;
using Xunit;
using L3Session = l3session::TaoLive.Session;
using L3PlaybackSession = l3session::TaoLive.Session.PlaybackSession;
using L3TripleStandbyPool = l3session::TaoLive.Session.Standby.TripleStandbyPool;
using L3StandbyWaterOptions = l3session::TaoLive.Session.Standby.StandbyWaterOptions;
using L3SegmentFetcher = l3session::TaoLive.Session.Standby.SegmentFetcher;

namespace TaoLive.Tests;

/// <summary>
/// 三备热备回归（方案档八口径，2026-12-02 落码班）：起播竞速、对帧换屏、补位、保水、
/// 弱灌双触发、旧源转热备、单源台重装载、竞速超时、补位池耗尽、机型降级、切台清理、主机族选源。
/// 热备抓取走脚本化假账（不真联网）；攒水旋钮注入短窗（50ms 轮询）保测试时序稳定。
/// </summary>
public class TripleStandbySessionTests
{
    private sealed class FakeWatchStats : IWatchStatsService
    {
        public Task RecordAsync(long channelId, int watchSeconds, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<long>> GetTopHabitChannelsAsync(int topN, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<long>>([]);
    }

    private sealed class FakeSourceService : ISourceService
    {
        public List<SourceInfo> Rows = [];
        public Task<IReadOnlyList<SourceInfo>> GetSourcesAsync(long channelId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceInfo>>(Rows);
        public Task<SourceInfo> AddSourceAsync(long channelId, string url, string sourceType, CancellationToken ct)
            => throw new NotImplementedException();
        public Task RemoveSourceAsync(long channelId, long sourceId, CancellationToken ct) => Task.CompletedTask;
        public Task ProbeAsync(long sourceId, CancellationToken ct) => Task.CompletedTask;
        public Task SetPriorityAsync(long channelId, long sourceId, int priority, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>脚本化抓取账：按 URL 前缀放行/判死/断水；HLS 清单给 4 秒分片（一片即达就绪线 1200ms）。</summary>
    private sealed class ScriptedFetcher
    {
        public readonly HashSet<string> DeadPrefixes = new(StringComparer.Ordinal);
        public readonly HashSet<string> WaterlessPrefixes = new(StringComparer.Ordinal);   // 清单通但无分片：不死也不出水
        public int ManifestHits;

        public L3SegmentFetcher Delegate => Fetch;

        private Task<byte[]> Fetch(Uri url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            var raw = url.ToString();
            if (DeadPrefixes.Any(raw.StartsWith))
                throw new IOException($"scripted dead: {raw}");
            if (raw.EndsWith(".m3u8", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref ManifestHits);
                var body = WaterlessPrefixes.Any(raw.StartsWith)
                    ? "#EXTM3U\n#EXT-X-TARGETDURATION:4\n"
                    : "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg.ts\n";
                return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(body));
            }
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }
    }

    private static SourceInfo Src(long id, string host) =>
        new(id, $"http://{host}/live.m3u8", SourceType.Hls, null, SourceStatus.Ok, 50, 0);

    private static L3StandbyWaterOptions FastOptions(TimeSpan? raceTimeout = null) => new()
    {
        PollIntervalMs = 50,
        ReadyWaterMs = 1_200,
        RaceTimeout = raceTimeout ?? TimeSpan.FromSeconds(15),
    };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 20000)   // 云机负载实锤（run 47916182747/47930047839 两度5s窗超时）：放宽到20s，快机不受影响
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                return;   // 超时放行，交给断言给出实际值
            await Task.Delay(10);
        }
    }

    private static (L3PlaybackSession Session, Playback.FakeKernel Kernel, FakeSourceService Sources, ScriptedFetcher Fetcher)
        MakeSession(long channelId, FakeWatchStats stats, params SourceInfo[] sources)
    {
        var kernel = new Playback.FakeKernel();
        var sources_ = new FakeSourceService { Rows = [.. sources] };
        var fetcher = new ScriptedFetcher();
        var session = new L3PlaybackSession(channelId, kernel, sources_, stats, TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions());
        return (session, kernel, sources_, fetcher);
    }

    private static string ReasonOf(L3PlaybackSession session, List<string> reasons) => reasons.Count > 0 ? reasons[^1] : "";

    // ============ 1. 起播竞速：冠军就绪即上屏，本地水整包喂内核 ============

    [Fact]
    public async Task 起播竞速_冠军就绪装载本地水上屏()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);

        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        Assert.Equal(PlaybackState.Playing, session.State);
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 本地水服务整包喂入
        Assert.NotNull(session.CurrentSource);
        Assert.NotNull(session.Pool);
        Assert.Equal(2, session.Pool!.Routes.Count);                    // 两路全起跑（cap=3）
    }

    // ============ 2. 对帧换屏：弱灌触发，装载水最多就绪热备 ============

    [Fact]
    public async Task 弱灌_换屏到水最多的就绪热备()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        var before = session.CurrentSource!.SourceId;

        // 先等热备攒够就绪水再触发（铁律 8「热备没出画不换」是生产前置条件，全量并发下热备抓取有延迟）
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.IsReady && r.Source.SourceId != before));
        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };   // 上报真实 0
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.Equal(2, kernel.LoadCount);
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 换屏装载热备本地水
        Assert.NotEqual(before, session.CurrentSource!.SourceId);
        Assert.Equal(1, session.FailoverCount);                         // 换屏计真实换线账
    }

    // ============ 3. 热备掉线静默补位：死槽从剩余候选晋升 ============

    [Fact]
    public async Task 热备掉线_静默补位晋升剩余候选()
    {
        var (session, kernel, _, fetcher) = MakeSession(1, new FakeWatchStats(),
            Src(1, "a.example"), Src(2, "b.example"), Src(3, "c.example"), Src(4, "d.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        Assert.Equal(3, session.Pool!.Routes.Count);                    // 三路全起跑

        fetcher.DeadPrefixes.Add("http://b.example/");                  // 杀一路热备
        await WaitUntilAsync(() => session.Pool.Routes.Any(r => r.Source.SourceId == 4), 8000);

        Assert.Equal(3, session.Pool.Routes.Count);                     // 补位后池仍满编
        Assert.DoesNotContain(session.Pool.Routes, r => r.Source.SourceId == 2);
    }

    // ============ 4. 保水：在屏播放期热备持续攒水 ============

    [Fact]
    public async Task 在屏播放_热备路持续攒水()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.Source.SourceId != session.CurrentSource!.SourceId && r.WaterMs > 0));
        var standby = session.Pool!.Routes.First(r => r.Source.SourceId != session.CurrentSource!.SourceId);
        Assert.True(standby.WaterMs >= 1_200);   // 就绪线以上（对齐主路起播水位）
        Assert.True(standby.IsReady);
    }

    // ============ 5. 弱灌双触发①：在屏路掉线→换屏到就绪热备 ============

    [Fact]
    public async Task 在屏路掉线_优先换屏就绪热备不冷换线()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        var before = session.CurrentSource!.SourceId;

        kernel.SimulateError("stream broken");   // 在屏路掉线（出过画）
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 换屏装载热备水，非冷换线原址
        Assert.NotEqual(before, session.CurrentSource!.SourceId);
        Assert.Equal(PlaybackState.Playing, session.State);
    }

    // ============ 6. 旧源转热备：手动换线后弱灌换屏，旧在屏源收编入池 ============

    [Fact]
    public async Task 换屏后_旧在屏源转热备收编入池()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        await session.SwitchLineAsync(1, CancellationToken.None);       // 手动换到线 2（直连装载，非池路）
        await WaitUntilAsync(() => kernel.LoadCount >= 2);
        Assert.Equal(2, session.CurrentSource!.SourceId);

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.LoadCount >= 3);

        // 旧在屏源（线 2，非池路）活着→转热备收编入池（铁律 9）
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.Source.SourceId == 2));
        Assert.Contains(session.Pool!.Routes, r => r.Source.SourceId == 2);
    }

    // ============ 7. 单源台重装载：弱灌重装载自己兜底（铁律 2） ============

    [Fact]
    public async Task 单源台弱灌_重装载自己兜底()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        Assert.Null(session.Pool);   // 单源台不建池

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.Equal(2, kernel.LoadCount);                              // 重装载自己
        Assert.Equal(1, session.CurrentSource!.SourceId);               // 不推进队列
    }

    // ============ 8. 竞速超时：报「频道暂不可用」，池后台继续，补就绪仍可上屏 ============

    [Fact]
    public async Task 竞速超时_报频道暂不可用_后台补就绪仍上屏()
    {
        var kernel = new Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        fetcher.WaterlessPrefixes.Add("http://a.example/");   // 断水：三路 300ms 均未就绪→竞速超时
        fetcher.WaterlessPrefixes.Add("http://b.example/");
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate,
            standbyOptions: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200, RaceTimeout = TimeSpan.FromMilliseconds(300) });
        var reasons = new List<string>();
        session.StateChanged += (_, e) => reasons.Add(e.Reason);

        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => session.State == PlaybackState.Error, 3000);

        Assert.Contains("race_timeout", ReasonOf(session, reasons), StringComparison.Ordinal);
        Assert.Equal(0, kernel.LoadCount);                              // 超时未装载任何冠军

        fetcher.WaterlessPrefixes.Clear();                              // 后台恢复：网络回来，水攒起来
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing, 8000);
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 补就绪冠军仍可上屏
    }

    // ============ 9. 补位池耗尽：竞速未出画回退顺序装载，不空转等死 ============

    [Fact]
    public async Task 补位池耗尽_竞速未出画回退顺序装载()
    {
        var kernel = new Playback.FakeKernel { DecoderInstanceCap = 1 };   // 单路档：池只装 1 路
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        fetcher.DeadPrefixes.Add("http://a.example/");
        fetcher.DeadPrefixes.Add("http://b.example/");
        var session = new L3PlaybackSession(1, kernel, sources, new FakeWatchStats(), TimeProvider.System,
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions());

        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing, 15000);

        Assert.Equal(1, kernel.LoadCount);
        Assert.Equal("http://a.example/live.m3u8", kernel.LastLoadedUrl);   // 回退顺序装载第一线（直连原址）
        Assert.Equal(PlaybackState.Playing, session.State);
    }

    // ============ 10. 机型降级：解码实例失败自动再降一级 ============

    [Fact]
    public async Task 解码实例失败_池自动降级弃装最弱路()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"), Src(3, "c.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        Assert.Equal(3, session.Pool!.Cap);

        kernel.SimulateError("decoder init failed", decoderIssue: true);
        await WaitUntilAsync(() => session.Pool!.Cap == 2);

        Assert.Equal(2, session.Pool!.Cap);
        Assert.Equal(2, session.Pool!.Routes.Count);                    // 弃装水位最少的路
    }

    // ============ 11. 切台清理：旧会话停机幂等弃装三路 ============

    [Fact]
    public async Task 切台_旧会话弃装三路新台竞速()
    {
        var kernel = new Playback.FakeKernel();
        var sources = new FakeSourceService { Rows = [Src(1, "a.example"), Src(2, "b.example")] };
        var fetcher = new ScriptedFetcher();
        var manager = new L3Session.SessionManager(sources, kernel, new FakeWatchStats(),
            fetcherFactory: _ => fetcher.Delegate, standbyOptions: FastOptions());
        var old = await manager.StartOrSwitchAsync(1, CancellationToken.None);
        await WaitUntilAsync(() => old.State == PlaybackState.Playing);
        Assert.NotNull(((L3PlaybackSession)old).Pool);

        var next = await manager.StartOrSwitchAsync(2, CancellationToken.None);
        await WaitUntilAsync(() => next.State == PlaybackState.Playing);

        Assert.Null(((L3PlaybackSession)old).Pool);                     // 旧会话三路已弃装
        Assert.NotSame(old, next);
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 新台竞速冠军上屏
    }

    // ============ 12. 主机族选源：同族候选只取一路（铁律 4 不同服务器） ============

    [Fact]
    public async Task 同主机族候选_池只取一路()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(),
            Src(1, "a.example"), Src(2, "a.example"), Src(3, "a.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        Assert.Single(session.Pool!.Routes);                    // 同族互斥：三候选只装一路
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);
    }

    // ============ 13. 防快切闸：滑窗内换屏达上限按住不切（方案四计换屏） ============

    [Fact]
    public async Task 防快切闸_滑窗内换屏达上限按住()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        // 闸上限 6：串行直呼换屏 6 次（两路来回换），第 7 次被按住（弱灌→换屏接线另测，此处专验闸）
        for (var i = 0; i < 6; i++)
            Assert.True(await session.SwitchToStandbyAsync("weak_fill", CancellationToken.None));
        var loadsAtCap = kernel.LoadCount;

        Assert.False(await session.SwitchToStandbyAsync("weak_fill", CancellationToken.None));   // 闸按住不切
        Assert.Equal(loadsAtCap, kernel.LoadCount);   // 第 7 次换屏被闸按住，不再装载
        Assert.Equal(6, session.FailoverCount);       // 被按住的尝试不计换线账
    }

    // ============ 14. 对帧原子切换（拍板 A）：预装载激活零停装，旧画面播到激活沿 ============

    [Fact]
    public async Task 弱灌换屏_预装载激活走原子切换不停装()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        kernel.PreloadCapable = true;
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        var before = session.CurrentSource!.SourceId;

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.ActivateCount >= 1);

        Assert.Equal(1, kernel.ActivateCount);                          // 激活换屏
        Assert.Equal(1, kernel.LoadCount);                              // 不走先停后建（Load 不涨）
        Assert.Equal(0, kernel.StopCount);                              // 不停旧实例（旧画面播到激活沿）
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);   // 激活的是预装载的本地水
        Assert.NotEqual(before, session.CurrentSource!.SourceId);
        Assert.Equal(1, session.FailoverCount);
    }

    // ============ 15. 降级路（拍板 A）：内核不支持预装载走先停后建 ============

    [Fact]
    public async Task 弱灌换屏_内核不支持预装载走先停后建降级()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        await session.StartAsync(CancellationToken.None);   // PreloadCapable 默认 false=不支持
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.LoadCount >= 2);

        Assert.Equal(2, kernel.LoadCount);                              // 降级：先停后建
        Assert.Equal(0, kernel.ActivateCount);                          // 未走激活
        Assert.Equal(1, kernel.DiscardCount);                           // 预装载失败即弃
        Assert.StartsWith("http://127.0.0.1:", kernel.LastLoadedUrl);
    }

    // ============ 16. 预热命中（拍板 D）：预警带预热，真弱灌激活零预装载等待 ============

    [Fact]
    public async Task 预警带预热_真弱灌激活零预装载等待()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"), Src(2, "b.example"));
        kernel.PreloadCapable = true;
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);
        await WaitUntilAsync(() => session.Pool!.Routes.Any(r => r.IsReady && r.Source.SourceId != session.CurrentSource!.SourceId));

        kernel.Stats = new BufferStats { BufferedDurationMs = 2_000, HasReading = true };   // 预警带
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.PreloadCount >= 1);
        await Task.Delay(50);                                           // 预热账落定（fire-and-forget 收尾）

        Assert.Equal(1, kernel.PreloadCount);                           // 预热一次
        Assert.Equal(0, kernel.ActivateCount);                          // 未换屏
        Assert.Equal(1, kernel.LoadCount);                              // 在屏路不动

        kernel.Stats = new BufferStats { BufferedDurationMs = 0, HasReading = true };       // 真弱灌
        await session.CheckProactiveFailoverAsync();
        await WaitUntilAsync(() => kernel.ActivateCount >= 1);

        Assert.Equal(1, kernel.ActivateCount);                          // 预热命中直接激活
        Assert.Equal(1, kernel.PreloadCount);                           // 不再现场预装载
        Assert.Equal(1, kernel.LoadCount);                              // 不走降级
    }

    // ============ 17. 变速追帧（拍板 C）：深落后升速，回带内降速，不支持记账不重试 ============

    [Fact]
    public async Task 变速追帧_深落后升速回带内降速()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        kernel.Stats = new BufferStats { BufferedDurationMs = 25_000, HasReading = true };  // 深落后
        await session.CheckProactiveFailoverAsync();
        Assert.Contains(L3PlaybackSession.ChaseSpeed, kernel.SpeedLog);

        kernel.Stats = new BufferStats { BufferedDurationMs = 5_000, HasReading = true };   // 回带内
        await session.CheckProactiveFailoverAsync();
        Assert.Contains(1.0f, kernel.SpeedLog);
    }

    [Fact]
    public async Task 变速不支持_记一次账后不再尝试()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"));
        kernel.SpeedSupported = false;
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        kernel.Stats = new BufferStats { BufferedDurationMs = 25_000, HasReading = true };
        await session.CheckProactiveFailoverAsync();
        kernel.Stats = new BufferStats { BufferedDurationMs = 30_000, HasReading = true };
        await session.CheckProactiveFailoverAsync();

        Assert.Empty(kernel.SpeedLog);                                  // 不支持：不产生调用流水
        Assert.Equal(30_000, session.BufferedStockMs);                  // 深度账照常随每拍刷新（跳边兜底仍在）
    }

    // ============ 18. 喂水滑动窗口（拍板 B）：清单按窗口重建，起播位置可控 ============

    /// <summary>滚动清单账：每次清单命中滚出新分片（10 秒/片），窗口裁剪断言用确定性分片长。</summary>
    private sealed class RollingFetcher
    {
        private int _manifestHits;
        public L3SegmentFetcher Delegate => Fetch;
        private Task<byte[]> Fetch(Uri url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            if (url.ToString().EndsWith(".m3u8", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref _manifestHits);
                var sb = new System.Text.StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:10\n");
                for (var i = 0; i < n; i++) sb.Append("#EXTINF:10.0,\n").Append("seg").Append(i).Append(".ts\n");
                return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
            }
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }
    }

    private static async Task<string> FetchManifestAsync(string url)
    {
        using var http = new HttpClient();
        return await http.GetStringAsync(url);
    }

    private static int CountExtinf(string manifest) => manifest.Split('\n').Count(l => l.StartsWith("#EXTINF", StringComparison.Ordinal));

    [Fact]
    public async Task 喂水清单_出厂窗口恒收窄到窗口内()
    {
        var fetcher = new RollingFetcher();
        var water = new L3Session.Standby.StandbyWater(Src(1, "a.example"), fetcher.Delegate,
            options: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200 });
        await water.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => water.IsReady && water.WaterMs >= 30_000, 8000);

        var manifest = await FetchManifestAsync(water.ProxyUrl!);
        Assert.StartsWith("#EXTM3U", manifest.TrimStart());            // 清单重建口径
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:", manifest, StringComparison.Ordinal);
        Assert.Equal(1, CountExtinf(manifest));                        // 10 秒片+8 秒窗：恒 1 片在窗
        Assert.Contains("/standby/seg", manifest, StringComparison.Ordinal);   // 分片指向本地代理
    }

    [Fact]
    public async Task 喂水清单_窗口放宽多片在窗()
    {
        var fetcher = new RollingFetcher();
        var water = new L3Session.Standby.StandbyWater(Src(1, "a.example"), fetcher.Delegate,
            options: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200 });
        water.SetFeedWindowMs(15_000);                                  // 夹到上限 12 秒：恒 2 片在窗
        await water.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => water.IsReady && water.WaterMs >= 30_000, 8000);

        var manifest = await FetchManifestAsync(water.ProxyUrl!);
        Assert.Equal(2, CountExtinf(manifest));
        var seqLine = manifest.Split('\n').First(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE", StringComparison.Ordinal));
        Assert.True(long.TryParse(seqLine.Split(':')[1], out var seq) && seq >= 1, seqLine);   // 窗口头已淘汰至少一片
        Assert.Contains("/standby/seg", manifest, StringComparison.Ordinal);
    }

    // ============ 19. 起播竞争上岗修复：冠军装载失败退账重竞选，超时判据改装载确认账 ============

    [Fact]
    public async Task 冠军装载失败_就绪路重新竞选再宣布()
    {
        var fetcher = new ScriptedFetcher();
        var pool = new L3TripleStandbyPool([Src(1, "a.example"), Src(2, "b.example")], [], 3,
            _ => fetcher.Delegate, options: FastOptions());
        var winners = new List<L3Session.Standby.StandbyWater>();
        pool.WinnerReady += (_, r) => winners.Add(r);

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => winners.Count >= 1);
        Assert.Single(winners);                                     // 冠军宣布一次

        pool.NotifyWinnerLoadFailed();                              // 冠军装载失败：退宣布账重竞选
        await WaitUntilAsync(() => winners.Count >= 2);

        Assert.Equal(2, winners.Count);                             // 就绪路重新宣布，不全池哑火
    }

    [Fact]
    public async Task 冠军装载失败_无就绪路_后续就绪沿放行()
    {
        var fetcher = new ScriptedFetcher();
        fetcher.WaterlessPrefixes.Add("http://b.example/");         // b 暂时断水：失败沿无就绪路可重宣布
        var pool = new L3TripleStandbyPool([Src(1, "a.example"), Src(2, "b.example")], [], 3,
            _ => fetcher.Delegate, options: FastOptions());
        var winners = new List<L3Session.Standby.StandbyWater>();
        pool.WinnerReady += (_, r) => winners.Add(r);

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => winners.Count >= 1);
        Assert.Equal(1, winners[0].Source.SourceId);                // 冠军=a

        fetcher.DeadPrefixes.Add("http://a.example/");              // 冠军路死：池内再无就绪路
        await WaitUntilAsync(() => pool.Routes.All(r => r.Source.SourceId != 1), 8000);

        pool.NotifyWinnerLoadFailed();                              // 无就绪路：只退账不重宣布
        Assert.Single(winners);

        fetcher.WaterlessPrefixes.Clear();                          // b 水回来：就绪沿必须放行（不被旧宣布账挡死）
        await WaitUntilAsync(() => winners.Count >= 2, 8000);

        Assert.Equal(2, winners[1].Source.SourceId);                // 后续就绪路照常上岗
    }

    [Fact]
    public async Task 竞速超时判据_冠军宣布未确认装载照报超时()
    {
        var fetcher = new ScriptedFetcher();
        var pool = new L3TripleStandbyPool([Src(1, "a.example")], [], 3,
            _ => fetcher.Delegate,
            options: new L3StandbyWaterOptions { PollIntervalMs = 50, ReadyWaterMs = 1_200, RaceTimeout = TimeSpan.FromMilliseconds(300) });
        var winnerFired = false;
        var timedOut = false;
        pool.WinnerReady += (_, _) => winnerFired = true;
        pool.RaceTimedOut += (_, _) => timedOut = true;

        await pool.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => winnerFired);
        await WaitUntilAsync(() => timedOut, 3000);

        Assert.True(timedOut);   // 宣布了没确认装载：超时照报不哑火（旧缺陷判宣布账会静默）
    }

    // ============ 20. 深度账对齐（拍板 B 输入口）：换屏前旧播放深度喂窗口 ============

    [Fact]
    public async Task 弱灌泵_深度账随每拍读数刷新()
    {
        var (session, kernel, _, _) = MakeSession(1, new FakeWatchStats(), Src(1, "a.example"));
        await session.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => kernel.LoadCount >= 1 && session.State == PlaybackState.Playing);

        kernel.Stats = new BufferStats { BufferedDurationMs = 7_500, HasReading = true };
        await session.CheckProactiveFailoverAsync();

        Assert.Equal(7_500, session.BufferedStockMs);                   // 换屏窗口对齐吃最新读数
    }
}
