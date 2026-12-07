using TaoLive.Catalog;
using TaoLive.Contracts;
using TaoLive.Data;
using TaoLive.Model;
using TaoLive.Services;
using Xunit;

namespace TaoLive.Tests;

/// <summary>
/// 取票方式归类与行为复核测试（2026-12-01 落码配套）：
/// 收录归类按主机族命中；探活行为复核按内容类型改判；待修档不放行取票也不直喂内核。
/// </summary>
public class TicketKindTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DataHub _hub;

    public TicketKindTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"taolive-test-{Guid.NewGuid():N}.db");
        _hub = new DataHub(_dbPath);
        _hub.Initializer.EnsureDatabaseAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    // ---------- 收录归类（主机族 → 取票方式字符串） ----------

    [Theory]
    [InlineData("https://bkliveinfo.ysp.cctv.cn/?cnlid=2024078201", "ysp_ckey")]
    [InlineData("https://zlive-das.cztv.com/xxx.m3u8", "cztv_page")]
    [InlineData("https://api.gzstv.com/live/1", "gzstv_referer")]
    [InlineData("https://kapi.kankanews.com/live/1.m3u8", "kankan_sign")]
    [InlineData("https://api-bt.nmtv.cn/table", "nmtv_table")]
    [InlineData("https://api2019.gxtv.cn/table", "gxtv_table")]
    [InlineData("https://lived.jstv.com/live/1.m3u8", "jstv_sign")]
    public void Classify_hits_known_host_family(string url, string expect)
        => Assert.Equal(expect, TicketKindClassifier.Classify(url));

    [Theory]
    [InlineData("https://satellitepull.cnr.cn/live.m3u8")]   // 直连候选：未命中家族
    [InlineData("not a url")]                                 // 非法地址兜底
    [InlineData("")]                                          // 空串兜底
    public void Classify_unknown_or_invalid_returns_direct(string url)
        => Assert.Equal("direct", TicketKindClassifier.Classify(url));

    // ---------- 探活行为复核改判（仓储落库口径） ----------

    [Fact]
    public async Task SetTicketKindAsync_persists_kind()
    {
        var sourceId = await _hub.Sources.InsertAsync(new SourceEntity
        {
            Url = "https://api.example.com/live", SourceType = SourceType.Hls,
        }, CancellationToken.None);

        await _hub.Sources.SetTicketKindAsync(sourceId, "pending_fix", CancellationToken.None);
        var after = await _hub.Sources.GetByIdAsync(sourceId, CancellationToken.None);

        Assert.NotNull(after);
        Assert.Equal("pending_fix", after!.TicketKind);
    }

    [Fact]
    public async Task InsertAsync_defaults_ticket_kind_direct()
    {
        var sourceId = await _hub.Sources.InsertAsync(new SourceEntity
        {
            Url = "https://satellitepull.cnr.cn/live.m3u8", SourceType = SourceType.Hls,
        }, CancellationToken.None);
        var after = await _hub.Sources.GetByIdAsync(sourceId, CancellationToken.None);

        Assert.NotNull(after);
        Assert.Equal("direct", after!.TicketKind);
    }

    // ---------- 取票分发口径（离线可测：直连放行、待修不放行） ----------

    [Fact]
    public async Task Resolve_direct_passthrough_without_network()
    {
        var desk = new WebTicketDesk();
        const string url = "https://satellitepull.cnr.cn/live.m3u8";
        var got = await desk.ResolveAsync(new SourceEndpoint(url, SourceKind.Web, 0, SourceTicketKind.Direct), "ch", "测试台");
        Assert.Equal(url, got); // 直连端点原样放行，零网络零缓存
    }

    [Fact]
    public async Task Resolve_pending_fix_returns_null_without_feeding_kernel()
    {
        var desk = new WebTicketDesk();
        var got = await desk.ResolveAsync(
            new SourceEndpoint("https://api.unknown-family.tv/live", SourceKind.Web, 0, SourceTicketKind.PendingFix),
            "ch", "测试台");
        Assert.Null(got); // 待修档：不放行取票也不直喂内核
    }
}
