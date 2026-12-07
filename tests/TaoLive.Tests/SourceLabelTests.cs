extern alias l3session;
extern alias app;

using TaoLive.Contracts;
using TaoLive.Data;
using Xunit;
using L3PlaybackSession = l3session::TaoLive.Session.PlaybackSession;
using SourceLabels = app::TaoLive.App.SourceLabels;
using ShimModel = TaoLive.Model;

namespace TaoLive.Tests;

/// <summary>
/// 源取名+展开选源批回归（老板令 12-02 19:2x）：种子 label 落库与回补（不覆盖用户名）、
/// pinUrl 指定源起播定位、按 URL 换线、源名兜底推导。
/// </summary>
public class SourceLabelTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DataHub _hub;

    public SourceLabelTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"taolive-test-{Guid.NewGuid():N}.db");
        _hub = new DataHub(_dbPath);
        _hub.Initializer.EnsureDatabaseAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private static string SeedJson(string label) =>
        $$"""{"channels":[{"name":"CCTV-1","category":"央视","sources":[{"url":"http://seed.example/a.m3u8","type":"hls","label":"{{label}}"}]}]}""";

    // ---------- 种子 label 落库 ----------

    [Fact]
    public async Task SeedBuiltin_Label_PersistsToDb()
    {
        // 断言：种子带 label → 新源落库带名。
        await BuiltinSeed.ApplyAsync(_hub.Db, SeedJson("官方源"), CancellationToken.None);
        var src = await _hub.Sources.FindByUrlAsync("http://seed.example/a.m3u8", CancellationToken.None);
        Assert.NotNull(src);
        Assert.Equal("官方源", src!.Label);
    }

    [Fact]
    public async Task SeedBuiltin_Label_DoesNotOverwriteUserLabel()
    {
        // 断言：库内已有名（用户改过名）→ 种子同名源不覆盖用户名。
        var sourceId = await _hub.Sources.InsertAsync(new SourceEntity
        {
            Url = "http://seed.example/a.m3u8", SourceType = SourceType.Hls, Label = "用户自名",
        }, CancellationToken.None);
        await BuiltinSeed.ApplyAsync(_hub.Db, SeedJson("官方源"), CancellationToken.None);
        var src = await _hub.Sources.FindByUrlAsync("http://seed.example/a.m3u8", CancellationToken.None);
        Assert.NotNull(src);
        Assert.Equal(sourceId, src!.SourceId);
        Assert.Equal("用户自名", src.Label);
    }

    [Fact]
    public async Task SeedBuiltin_Label_BackfillsWhenEmpty()
    {
        // 断言：库内未取名 → 种子带名回补。
        await _hub.Sources.InsertAsync(new SourceEntity
        {
            Url = "http://seed.example/a.m3u8", SourceType = SourceType.Hls,
        }, CancellationToken.None);
        await BuiltinSeed.ApplyAsync(_hub.Db, SeedJson("湖南移动CDN"), CancellationToken.None);
        var src = await _hub.Sources.FindByUrlAsync("http://seed.example/a.m3u8", CancellationToken.None);
        Assert.NotNull(src);
        Assert.Equal("湖南移动CDN", src!.Label);
    }

    // ---------- pinUrl 指定源起播 ----------

    [Fact]
    public async Task StartAsync_PinUrl_LocatesSource()
    {
        // 断言：pinUrl 命中第 2 路 → 起播定位第 2 路，不从头轮。
        var (session, kernel, _) = MakeSession("http://s.example/a", "http://s.example/b", "http://s.example/c");
        await session.StartAsync(CancellationToken.None, "http://s.example/c");

        Assert.Equal(1, kernel.LoadCount);
        Assert.Equal("http://s.example/c", session.CurrentSource?.Url);
    }

    [Fact]
    public async Task StartAsync_PinUrlUnknown_FallsBackToFirst()
    {
        // 断言：pinUrl 不在源列表 → 按评分序从头起播（第 1 路），不空转。
        var (session, kernel, _) = MakeSession("http://s.example/a", "http://s.example/b");
        await session.StartAsync(CancellationToken.None, "http://s.example/none");

        Assert.Equal(1, kernel.LoadCount);
        Assert.Equal("http://s.example/a", session.CurrentSource?.Url);
    }

    // ---------- 按 URL 换线 ----------

    [Fact]
    public async Task SwitchToUrl_SwitchesToMatchingSource()
    {
        // 断言：按 URL 换线命中第 2 路 → 当前源切到第 2 路。
        var (session, kernel, _) = MakeSession("http://s.example/a", "http://s.example/b");
        await session.StartAsync(CancellationToken.None, "http://s.example/a");
        await session.SwitchToUrlAsync("http://s.example/b", CancellationToken.None);

        Assert.Equal("http://s.example/b", session.CurrentSource?.Url);
    }

    [Fact]
    public async Task SwitchToUrl_UnknownUrl_NoOp()
    {
        // 断言：URL 不在源列表 → 不动当前源，不重装载。
        var (session, kernel, _) = MakeSession("http://s.example/a", "http://s.example/b");
        await session.StartAsync(CancellationToken.None, "http://s.example/a");
        await session.SwitchToUrlAsync("http://s.example/none", CancellationToken.None);

        Assert.Equal(1, kernel.LoadCount);
        Assert.Equal("http://s.example/a", session.CurrentSource?.Url);
    }

    // ---------- 源名兜底推导 ----------

    [Fact]
    public void SourceLabels_LabelFirst()
    {
        // 断言：label 非空 → 直接用 label，不走推导。
        var ep = new ShimModel.SourceEndpoint("http://host.example/a.m3u8", ShimModel.SourceKind.Cdn, 50, Label: "浙江广电");
        Assert.Equal("浙江广电", SourceLabels.Of(ep));
    }

    [Theory]
    [InlineData("http://cztv.example/live.m3u8", ShimModel.SourceTicketKind.Direct, "浙江广电")]
    [InlineData("http://voc.example/live.m3u8", ShimModel.SourceTicketKind.Direct, "湖南移动CDN")]
    [InlineData("http://whatever.example/live.m3u8", ShimModel.SourceTicketKind.YspCkey, "官方源")]
    [InlineData("http://whatever.example/live.m3u8", ShimModel.SourceTicketKind.CztvPage, "浙江广电")]
    public void SourceLabels_FamilyThenTicketFallback(string url, ShimModel.SourceTicketKind ticket, string expected)
    {
        // 断言：无 label → 主机族关键词优先，再按取票方式兜底。
        var ep = new ShimModel.SourceEndpoint(url, ShimModel.SourceKind.Cdn, 50, Ticket: ticket, Label: null);
        Assert.Equal(expected, SourceLabels.Of(ep));
    }

    private static (L3PlaybackSession Session, FakeKernelInLabelTests Kernel, int _) MakeSession(params string[] urls)
    {
        var kernel = new FakeKernelInLabelTests();
        var sources = new FakeSourceServiceInLabelTests();
        for (var i = 0; i < urls.Length; i++)
            sources.Rows.Add(new SourceInfo(i + 1, urls[i], SourceType.Hls, null, SourceStatus.Ok, 50, 0));
        var session = new L3PlaybackSession(42, kernel, sources, new FakeWatchStatsInLabelTests(), TimeProvider.System);
        return (session, kernel, 0);
    }

    private sealed class FakeKernelInLabelTests : IPlayerKernel
    {
        public int LoadCount;
        public event EventHandler<FirstFrameEventArgs>? FirstFrameRendered;
        public event EventHandler<KernelErrorEventArgs>? ErrorOccurred;
#pragma warning disable CS0067 // 测试替身不触发：缓冲事件保契约形状
        public event EventHandler<BufferingEventArgs>? BufferingChanged;
#pragma warning restore CS0067

        public Task LoadAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        { LoadCount++; return Task.CompletedTask; }
        public Task PlayAsync(CancellationToken ct) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<KernelState> GetStateAsync(CancellationToken ct) => Task.FromResult(KernelState.Idle);
        public Task<BufferStats> GetBufferStatsAsync(CancellationToken ct) => Task.FromResult(new BufferStats());

        public void EmitFirstFrame() => FirstFrameRendered?.Invoke(this, new FirstFrameEventArgs { RenderLatencyMs = 100 });
        public void EmitError(string message) => ErrorOccurred?.Invoke(this, new KernelErrorEventArgs { Code = ErrorCode.Internal, Message = message });
    }

    private sealed class FakeSourceServiceInLabelTests : ISourceService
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

    private sealed class FakeWatchStatsInLabelTests : IWatchStatsService
    {
        public Task RecordAsync(long channelId, int watchSeconds, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<long>> GetTopHabitChannelsAsync(int topN, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<long>>([]);
    }
}
