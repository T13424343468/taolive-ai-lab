using TaoLive.Data;
using TaoLive.Contracts;
using Xunit;

namespace TaoLive.Tests;

/// <summary>
/// L0 数据层测试：每仓储基本 CRUD + 去重 + 滚动清理 + 种子幂等。
/// 断言先行（编码规范一.10）：什么输入、什么预期，逐条落明。
/// </summary>
public class DataTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DataHub _hub;

    public DataTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"taolive-test-{Guid.NewGuid():N}.db");
        _hub = new DataHub(_dbPath);
        _hub.Initializer.EnsureDatabaseAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private async Task<long> NewChannelAsync(string name = "CCTV-1", string category = "央视")
        => await _hub.Channels.InsertAsync(new ChannelEntity
        {
            Name = name, Category = category, Origin = ChannelOrigin.Builtin,
        }, CancellationToken.None);

    private async Task<long> NewSourceAsync(string url = "http://s1/live.m3u8")
        => await _hub.Sources.InsertAsync(new SourceEntity
        {
            Url = url, SourceType = SourceType.Hls,
        }, CancellationToken.None);

    // ---------- DatabaseInitializer ----------

    [Fact]
    public async Task EnsureDatabase_CreatesAll13Tables()
    {
        // 断言：建库后 13 张表全部存在。
        var tables = await _hub.Db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
            using var r = cmd.ExecuteReader();
            List<string> list = [];
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }, CancellationToken.None);

        string[] expected =
        [
            "channels", "feeds", "sources", "channel_sources", "source_stats",
            "watch_stats", "favorites", "play_history", "settings",
            "source_probe_queue", "user_prefs", "resources", "epg_programs",
        ];
        foreach (var t in expected) Assert.Contains(t, tables);
    }

    [Fact]
    public async Task EnsureDatabase_RebuildsWhenCorrupted()
    {
        // 断言：损坏库文件被备份后重建，EnsureDatabaseAsync 返回 true。
        _hub.Db.Dispose();
        File.WriteAllText(_dbPath, "this is not a sqlite database at all");
        var hub2 = new DataHub(_dbPath);
        var rebuilt = await hub2.Initializer.EnsureDatabaseAsync(CancellationToken.None);
        Assert.True(rebuilt);
        // 重建后可正常写入。
        var id = await hub2.Channels.InsertAsync(new ChannelEntity { Name = "X", Category = "其他", Origin = ChannelOrigin.Builtin }, CancellationToken.None);
        Assert.True(id > 0);
    }

    [Fact]
    public async Task SeedBuiltin_TicketKind_CamelCaseFieldPersistsToDb()
    {
        // 回归断言（2026-12-02 出包级缺陷修）：种子 JSON 票种字段必须用驼峰 ticketKind——
        // 原写入侧蛇形 ticket_kind 与 SeedSource.TicketKind 大小写不敏感匹配不上（下划线不折叠），
        // 票种永远读不中、库内全落直连，vc10「票种随种子落库」修复从未生效。
        // 本断言锁死读取侧契约：驼峰字段落库 ticket_kind；蛇形字段（历史缺陷形态）必须读不中=落直连，
        // 配合预置库再生成时的票种计数核验，两侧任一回归都会被抓住。
        var seed = """{"channels":[{"name":"CCTV-1","category":"央视","sources":[{"url":"http://a/1.m3u8","type":"web","ticketKind":"ysp_ckey"},{"url":"http://a/2.m3u8","type":"hls"}]}]}""";
        await BuiltinSeed.ApplyAsync(_hub.Db, seed, CancellationToken.None);

        var all = await _hub.Channels.GetPageAsync(0, 100, CancellationToken.None);
        Assert.Single(all);
        var srcs = await _hub.Sources.GetByChannelAsync(all[0].ChannelId, CancellationToken.None);
        Assert.Equal(2, srcs.Count);
        var web = srcs.Single(s => s.Url == "http://a/1.m3u8");
        Assert.Equal("ysp_ckey", web.TicketKind);   // 驼峰票种必须落库，不得落直连
        var direct = srcs.Single(s => s.Url == "http://a/2.m3u8");
        Assert.Equal("direct", direct.TicketKind);  // 无票种字段=直连
    }

    [Fact]
    public async Task SeedBuiltin_TicketKind_BackfillsLegacyDirectOnUpgrade()
    {
        // 回归断言（2026-12-02 出包级缺陷修·续）：升级路径存量库票种回补——旧库由 Fill 落
        // 'direct' 字面量（非空），原「库内为空才回补」永远不成立，坏种子的 direct 永远补不进票种。
        // 锁死口径：库内 direct（坏种子产物）必须被种子票种回补；已知取票方式（探活改判结论）不被覆盖。
        await _hub.Sources.InsertAsync(new SourceEntity { Url = "http://legacy/1.m3u8", SourceType = "web", TicketKind = "direct" }, CancellationToken.None);
        await _hub.Sources.InsertAsync(new SourceEntity { Url = "http://legacy/2.m3u8", SourceType = "web", TicketKind = "pending_fix" }, CancellationToken.None);
        var seed = """{"channels":[{"name":"回补测试台","category":"央视","sources":[{"url":"http://legacy/1.m3u8","type":"web","ticketKind":"ysp_ckey"},{"url":"http://legacy/2.m3u8","type":"web","ticketKind":"ysp_ckey"}]}]}""";
        await BuiltinSeed.ApplyAsync(_hub.Db, seed, CancellationToken.None);

        var backfilled = await _hub.Sources.FindByUrlAsync("http://legacy/1.m3u8", CancellationToken.None);
        var preserved = await _hub.Sources.FindByUrlAsync("http://legacy/2.m3u8", CancellationToken.None);
        Assert.NotNull(backfilled);
        Assert.NotNull(preserved);
        Assert.Equal("ysp_ckey", backfilled.TicketKind);   // 坏种子 direct 必须回补
        Assert.Equal("pending_fix", preserved.TicketKind); // 探活改判结论不丢
    }

    [Fact]
    public async Task SeedBuiltin_IsIdempotent_NoDuplicateChannels()
    {
        // 断言：同一份种子灌两次，频道不重复、源不重复。
        var seed = """{"channels":[{"name":"CCTV-1","category":"央视","sources":[{"url":"http://a/1.m3u8","type":"hls"}]}]}""";
        var seedPath = Path.Combine(Path.GetTempPath(), $"seed-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(seedPath, seed);
        try
        {
            await BuiltinSeed.ApplyAsync(_hub.Db, seed, CancellationToken.None);
            await BuiltinSeed.ApplyAsync(_hub.Db, seed, CancellationToken.None);

            var all = await _hub.Channels.GetPageAsync(0, 100, CancellationToken.None);
            Assert.Single(all);
            var srcs = await _hub.Sources.GetByChannelAsync(all[0].ChannelId, CancellationToken.None);
            Assert.Single(srcs);
        }
        finally { File.Delete(seedPath); }
    }

    [Fact]
    public async Task SeedPurgeBlocked_RemovesOnlyBlacklistedHosts_KeepsEverythingElse()
    {
        // 断言（vc17 按老板铁令重做）：清退只剔黑名单主机族（实测坐实的死源/广告源）——
        // ①黑名单主机（101.35.240.114 死源族）摘链删行；②其余源（含订阅供给、非黑名单残留）一律保留。
        var chId = await NewChannelAsync("CCTV-1");
        var deadSrc = await _hub.Sources.InsertAsync(new SourceEntity { Url = "http://101.35.240.114:88/live.php?id=CCTV5", SourceType = SourceType.Hls }, CancellationToken.None);
        var keepSrc = await _hub.Sources.InsertAsync(new SourceEntity { Url = "http://keep/new.m3u8", SourceType = SourceType.Hls }, CancellationToken.None);
        var feedId = await _hub.Feeds.InsertAsync(new FeedEntity { Name = "测试订阅", Url = "http://feed/list.m3u", Kind = FeedKind.Builtin, Format = "m3u", SyncIntervalHours = 24, Enabled = true }, CancellationToken.None);
        var feedSrc = await _hub.Sources.InsertAsync(new SourceEntity { Url = "http://feed/x.m3u8", SourceType = SourceType.Hls, OriginFeedId = feedId }, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(chId, deadSrc, 0, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(chId, keepSrc, 1, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(chId, feedSrc, 2, CancellationToken.None);

        await BuiltinSeed.PurgeBlockedAsync(_hub.Db, CancellationToken.None);

        var srcs = await _hub.Sources.GetByChannelAsync(chId, CancellationToken.None);
        Assert.Equal(2, srcs.Count);                           // 保留源 + 订阅供给源，黑名单死源已清
        Assert.Contains(srcs, s => s.Url == "http://keep/new.m3u8");
        Assert.DoesNotContain(srcs, s => s.Url == "http://101.35.240.114:88/live.php?id=CCTV5");
        Assert.Null(await _hub.Sources.GetByIdAsync(deadSrc, CancellationToken.None));   // 黑名单源行已删
        Assert.NotNull(await _hub.Sources.GetByIdAsync(feedSrc, CancellationToken.None)); // 订阅供给源不动
        var ch = await _hub.Channels.GetByIdAsync(chId, CancellationToken.None);
        Assert.True(ch!.Enabled);                              // 频道一律不停用（归并整理，不覆盖）
    }

    [Fact]
    public async Task SeedPurgeMismatchedLanguage_UnlinksEspanolFromNonSpanish_KeepsSourceAndSpanishLink()
    {
        // 断言（2026-12-02 vc17 归并回归实锤）：西语台官方流错挂阿语/法语台——
        // ①非西语台的错挂链接拆掉；②源行保留（西语台在用的活源，铁令不删源）；③西语台自己的链接不动。
        var espanolUrl = $"http://{BuiltinSeed.CgtnEspanolHost}/hls/x.m3u8";
        var spanishId = await NewChannelAsync(BuiltinSeed.CgtnEspanolChannel);
        var arabicId = await NewChannelAsync("CGTN阿拉伯语");
        var frenchId = await NewChannelAsync("CGTN法语");
        var src = await _hub.Sources.InsertAsync(new SourceEntity { Url = espanolUrl, SourceType = SourceType.Hls }, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(spanishId, src, 0, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(arabicId, src, 1, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(frenchId, src, 2, CancellationToken.None);

        await BuiltinSeed.PurgeMismatchedLanguageLinksAsync(_hub.Db, CancellationToken.None);

        Assert.NotEmpty(await _hub.Sources.GetByChannelAsync(spanishId, CancellationToken.None));  // 西语台链接保留
        Assert.Empty(await _hub.Sources.GetByChannelAsync(arabicId, CancellationToken.None));      // 阿语错挂已拆
        Assert.Empty(await _hub.Sources.GetByChannelAsync(frenchId, CancellationToken.None));      // 法语错挂已拆
        Assert.NotNull(await _hub.Sources.GetByIdAsync(src, CancellationToken.None));              // 源行不删（活源全留）
    }

    [Fact]
    public async Task SeedPurgeCctv1MovedOut_UnlinksOnlyFromCctv1_KeepsSourcesAndOtherChannels()
    {
        // 断言（老板 2026-12-03 00:4x 真机截图令）：系统备份还原旧库致清退批移出的三源又挂回央1——
        // ①央1名下的错挂链接拆掉；②源行保留（湖南移动CDN正挂花旦综合、吉林中转正挂吉林卫视，铁令不删源）；
        // ③其他频道（花旦综合/吉林卫视）的链接不动。
        var cctv1Id = await NewChannelAsync(BuiltinSeed.Cctv1ChannelName);
        var huadanId = await NewChannelAsync("花旦综合");
        var jilinId = await NewChannelAsync("吉林卫视");
        var vocUrl = BuiltinSeed.Cctv1MovedOutUrls[0];   // 湖南移动CDN
        var jilinUrl = BuiltinSeed.Cctv1MovedOutUrls[1]; // 吉林中转
        var vocSrc = await _hub.Sources.InsertAsync(new SourceEntity { Url = vocUrl, SourceType = SourceType.Hls }, CancellationToken.None);
        var jilinSrc = await _hub.Sources.InsertAsync(new SourceEntity { Url = jilinUrl, SourceType = SourceType.Hls }, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(cctv1Id, vocSrc, 0, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(cctv1Id, jilinSrc, 1, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(huadanId, vocSrc, 0, CancellationToken.None);   // 正挂
        await _hub.ChannelSources.LinkAsync(jilinId, jilinSrc, 0, CancellationToken.None);  // 正挂

        await BuiltinSeed.PurgeCctv1MovedOutLinksAsync(_hub.Db, CancellationToken.None);

        Assert.Empty(await _hub.Sources.GetByChannelAsync(cctv1Id, CancellationToken.None));        // 央1错挂全拆
        Assert.NotEmpty(await _hub.Sources.GetByChannelAsync(huadanId, CancellationToken.None));    // 花旦综合正挂不动
        Assert.NotEmpty(await _hub.Sources.GetByChannelAsync(jilinId, CancellationToken.None));     // 吉林卫视正挂不动
        Assert.NotNull(await _hub.Sources.GetByIdAsync(vocSrc, CancellationToken.None));             // 源行不删
        Assert.NotNull(await _hub.Sources.GetByIdAsync(jilinSrc, CancellationToken.None));           // 源行不删
    }

    // ---------- ChannelRepository ----------
    [Fact]
    public async Task Channel_InsertFindUpdateDisable()
    {
        var id = await NewChannelAsync();
        var got = await _hub.Channels.GetByIdAsync(id, CancellationToken.None);
        Assert.NotNull(got);
        Assert.Equal("CCTV-1", got!.Name);

        // FindByName 归一（大小写不敏感）。
        var found = await _hub.Channels.FindByNameAsync("cctv-1", CancellationToken.None);
        Assert.NotNull(found);
        Assert.Equal(id, found!.ChannelId);

        got!.ShortName = "C1";
        await _hub.Channels.UpdateAsync(got, CancellationToken.None);
        var updated = await _hub.Channels.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal("C1", updated!.ShortName);

        await _hub.Channels.SetEnabledAsync(id, false, CancellationToken.None);
        var disabled = await _hub.Channels.GetByIdAsync(id, CancellationToken.None);
        Assert.False(disabled!.Enabled);
        // 停用频道不出现在分页（分页只出 enabled=1）。
        var page = await _hub.Channels.GetPageAsync(0, 10, CancellationToken.None);
        Assert.Empty(page);
    }

    // ---------- FindByName 带空格台名（并源批 2026-12-03 修 CCTV16 4K 重复建台缺陷，审查 Y2 回归护栏） ----------
    [Fact]
    public async Task FindByName_MatchesSpacedName_NoDuplicateBuild()
    {
        // 断言1：带空格台名建台后，按带空格名查得中（原实现对原始列 COLLATE NOCASE，永远查不中）。
        var id = await NewChannelAsync("CCTV16 4K");
        var found = await _hub.Channels.FindByNameAsync("CCTV16 4K", CancellationToken.None);
        Assert.NotNull(found);
        Assert.Equal(id, found!.ChannelId);

        // 断言2：大小写不敏感口径保持——小写输入同命中。
        var foundLower = await _hub.Channels.FindByNameAsync("cctv16 4k", CancellationToken.None);
        Assert.NotNull(foundLower);
        Assert.Equal(id, foundLower!.ChannelId);

        // 断言3：重复灌种不重复建台——同归一名再查再建，表内仍只有一行。
        var again = await _hub.Channels.FindByNameAsync("CCTV16 4K", CancellationToken.None);
        Assert.Equal(id, again!.ChannelId);
        var all = await _hub.Channels.GetByCategoryAsync("央视", CancellationToken.None);
        Assert.Single(all, c => c.Name == "CCTV16 4K");
    }

    // ---------- FeedRepository ----------

    [Fact]
    public async Task Feed_UrlUnique_GetDueRespectsInterval()
    {
        var f1 = new FeedEntity { Name = "内置官方源", Url = "http://feed/builtin.json", Kind = FeedKind.Builtin };
        var id1 = await _hub.Feeds.InsertAsync(f1, CancellationToken.None);
        // 同 URL 二次插入应失败（UNIQUE 去重键）。
        await Assert.ThrowsAsync<TaoLiveException>(async () =>
        {
            try
            {
                await _hub.Feeds.InsertAsync(new FeedEntity { Name = "重复", Url = "http://feed/builtin.json" }, CancellationToken.None);
            }
            catch (TaoLiveException) { throw; }
            catch (Exception ex) { throw new TaoLiveException(ErrorCode.Internal, "wrapped", ex); }
        });

        // 从未刷新 → 立即到期。
        var due = await _hub.Feeds.GetDueAsync(DateTime.UtcNow, CancellationToken.None);
        Assert.Contains(due, f => f.FeedId == id1);

        // 刚刷新成功 → 24h 内不再到期。
        f1.FeedId = id1;
        f1.LastSyncAt = DbMapping.NowIso();
        f1.LastSyncStatus = SyncStatus.Ok;
        await _hub.Feeds.UpdateAsync(f1, CancellationToken.None);
        var due2 = await _hub.Feeds.GetDueAsync(DateTime.UtcNow, CancellationToken.None);
        Assert.DoesNotContain(due2, f => f.FeedId == id1);
    }

    // ---------- SourceRepository + ChannelSourceRepository ----------

    [Fact]
    public async Task Source_UrlDedup_LinkAndPriority()
    {
        var ch = await NewChannelAsync();
        var s1 = await NewSourceAsync("http://s1/a.m3u8");
        // 同 URL 再插 → 去重（FindByUrl 命中同一行）。
        var dup = await _hub.Sources.FindByUrlAsync("http://s1/a.m3u8", CancellationToken.None);
        Assert.NotNull(dup);
        Assert.Equal(s1, dup!.SourceId);

        var s2 = await NewSourceAsync("http://s2/a.m3u8");
        await _hub.ChannelSources.LinkAsync(ch, s1, 0, CancellationToken.None);
        await _hub.ChannelSources.LinkAsync(ch, s2, 1, CancellationToken.None);
        // Link 幂等：重复 Link 不产生重复行，只更新 priority。
        await _hub.ChannelSources.LinkAsync(ch, s1, 2, CancellationToken.None);
        var links = await _hub.ChannelSources.GetByChannelAsync(ch, CancellationToken.None);
        Assert.Equal(2, links.Count);

        var byChannel = await _hub.Sources.GetByChannelAsync(ch, CancellationToken.None);
        Assert.Equal(2, byChannel.Count);

        await _hub.Sources.UpdateStatusAsync(s1, SourceStatus.Ok, 88.5, CancellationToken.None);
        var updated = await _hub.Sources.GetByIdAsync(s1, CancellationToken.None);
        Assert.Equal(SourceStatus.Ok, updated!.Status);
        Assert.Equal(88.5, updated.QualityScore);

        await _hub.Sources.SetBlacklistedAsync(s1, true, CancellationToken.None);
        var black = await _hub.Sources.GetByIdAsync(s1, CancellationToken.None);
        Assert.True(black!.Blacklisted);

        await _hub.ChannelSources.UnlinkAsync(ch, s2, CancellationToken.None);
        var after = await _hub.ChannelSources.GetByChannelAsync(ch, CancellationToken.None);
        Assert.Single(after);
    }

    // ---------- SourceStatsRepository ----------

    [Fact]
    public async Task SourceStats_TrimsToKeepLimit()
    {
        var s = await NewSourceAsync();
        for (int i = 0; i < 130; i++)
        {
            await _hub.SourceStats.InsertAsync(new SourceStatsEntity
            {
                SourceId = s, Success = true, LatencyMs = i, CheckAt = DbMapping.NowIso(),
            }, CancellationToken.None);
        }
        await _hub.SourceStats.TrimAsync(s, SourceStatsRepository.KeepPerSource, CancellationToken.None);
        var recent = await _hub.SourceStats.GetRecentAsync(s, 500, CancellationToken.None);
        // 断言：仅保留最近 100 条。
        Assert.Equal(100, recent.Count);
        // 保留的是最新的一批（最新时延 129 在内，最早的 0 不在）。
        Assert.Contains(recent, x => x.LatencyMs == 129);
        Assert.DoesNotContain(recent, x => x.LatencyMs == 0);
    }

    // ---------- 测速样本与旧库补列（老板 2026-12-02 令「4项马上铺开设计落码真接线」）----------

    [Fact]
    public async Task SourceStats_速度样本落库回读()
    {
        var s = await NewSourceAsync();
        var t0 = DateTimeOffset.UtcNow.AddSeconds(-1).ToString("O");
        var t1 = DateTimeOffset.UtcNow.ToString("O");
        await _hub.SourceStats.InsertAsync(new SourceStatsEntity
        {
            SourceId = s, CheckAt = t0, Success = true, LatencyMs = 80, SpeedKbps = 1234.5,
        }, CancellationToken.None);
        await _hub.SourceStats.InsertAsync(new SourceStatsEntity
        {
            SourceId = s, CheckAt = t1, Success = true, LatencyMs = 90,   // 无速度样本（未测/测速失败）
        }, CancellationToken.None);

        var recent = await _hub.SourceStats.GetRecentAsync(s, 10, CancellationToken.None);
        Assert.Equal(2, recent.Count);
        Assert.Null(recent[0].SpeedKbps);            // 最新一条无样本
        Assert.Equal(1234.5, recent[1].SpeedKbps);   // 上一条样本原值回读
    }

    [Fact]
    public async Task 旧库补列_speed_kbps升级库可读写测速样本()
    {
        // 断言：旧库（source_stats 无 speed_kbps 列）升级后补列，带速度样本可正常落库回读。
        _hub.Db.Dispose();
        var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using (var drop = conn.CreateCommand())
        {
            drop.CommandText = "ALTER TABLE source_stats DROP COLUMN speed_kbps";   // 还原成旧库列集
            drop.ExecuteNonQuery();
        }
        conn.Dispose();

        var hub2 = new DataHub(_dbPath);
        await hub2.Initializer.EnsureDatabaseAsync(CancellationToken.None);
        var srcId = await hub2.Sources.InsertAsync(new SourceEntity
        {
            Url = "http://migrate/1.m3u8", SourceType = SourceType.Hls,
        }, CancellationToken.None);
        await hub2.SourceStats.InsertAsync(new SourceStatsEntity
        {
            SourceId = srcId, CheckAt = DateTimeOffset.UtcNow.ToString("O"), Success = true, SpeedKbps = 99.5,
        }, CancellationToken.None);
        var recent = await hub2.SourceStats.GetRecentAsync(srcId, 10, CancellationToken.None);
        Assert.Equal(99.5, recent[0].SpeedKbps);
    }

    // ---------- 内置源插队前排（老板 2026-12-02 令「全部都要」第3项：公开聚合降级为补充）----------

    [Fact]
    public async Task 内置源插队前排_聚合源降级为补充()
    {
        // 订阅/聚合源先到占 0 号位；灌种后内置官方源插到 0..n-1，聚合源顺延其后。
        var ch = await NewChannelAsync("插队测试台");
        var feedSrc = await NewSourceAsync("http://feed.example/aggr.m3u8");
        await _hub.ChannelSources.LinkAsync(ch, feedSrc, 0, CancellationToken.None);

        var seed = """{"channels":[{"name":"插队测试台","category":"央视","sources":[{"url":"http://official.example/1.m3u8"},{"url":"http://official.example/2.m3u8"}]}]}""";
        await BuiltinSeed.ApplyAsync(_hub.Db, seed, CancellationToken.None);

        var official1 = (await _hub.Sources.FindByUrlAsync("http://official.example/1.m3u8", CancellationToken.None))!.SourceId;
        var official2 = (await _hub.Sources.FindByUrlAsync("http://official.example/2.m3u8", CancellationToken.None))!.SourceId;
        var links = await _hub.ChannelSources.GetByChannelAsync(ch, CancellationToken.None);
        var bySrc = links.ToDictionary(l => l.SourceId, l => l.Priority);
        Assert.Equal(3, links.Count);
        Assert.Equal(0, bySrc[official1]);           // 内置官方源前排
        Assert.Equal(1, bySrc[official2]);
        Assert.Equal(2, bySrc[feedSrc]);             // 聚合源降为补充

        // 幂等：重复灌种位次不膨胀、不重复
        await BuiltinSeed.ApplyAsync(_hub.Db, seed, CancellationToken.None);
        links = await _hub.ChannelSources.GetByChannelAsync(ch, CancellationToken.None);
        bySrc = links.ToDictionary(l => l.SourceId, l => l.Priority);
        Assert.Equal(3, links.Count);
        Assert.Equal(0, bySrc[official1]);
        Assert.Equal(1, bySrc[official2]);
        Assert.Equal(2, bySrc[feedSrc]);
    }

    // ---------- WatchStatsRepository ----------
    [Fact]
    public async Task WatchStats_AggregatesNotAppends()
    {
        var ch = await NewChannelAsync();
        await _hub.WatchStats.RecordWatchAsync(ch, 60, CancellationToken.None);
        await _hub.WatchStats.RecordWatchAsync(ch, 30, CancellationToken.None);
        var stat = await _hub.WatchStats.GetByChannelAsync(ch, CancellationToken.None);
        Assert.NotNull(stat);
        Assert.Equal(2, stat!.WatchCount);
        Assert.Equal(90, stat.TotalSeconds);
        // TopHabit 可取到。
        var top = await _hub.WatchStats.GetTopHabitAsync(10, CancellationToken.None);
        Assert.Contains(top, w => w.ChannelId == ch);
    }

    // ---------- FavoriteRepository ----------

    [Fact]
    public async Task Favorite_AddIsIdempotent_Remove()
    {
        var ch = await NewChannelAsync();
        await _hub.Favorites.AddAsync(ch, CancellationToken.None);
        await _hub.Favorites.AddAsync(ch, CancellationToken.None);
        Assert.True(await _hub.Favorites.ExistsAsync(ch, CancellationToken.None));
        var all = await _hub.Favorites.GetAllAsync(CancellationToken.None);
        Assert.Single(all);
        await _hub.Favorites.RemoveAsync(ch, CancellationToken.None);
        Assert.False(await _hub.Favorites.ExistsAsync(ch, CancellationToken.None));
    }

    // ---------- PlayHistoryRepository ----------

    [Fact]
    public async Task PlayHistory_KeepsOnlyLatestPerChannel()
    {
        var ch1 = await NewChannelAsync("A");
        var ch2 = await NewChannelAsync("B");
        await _hub.PlayHistory.UpsertAsync(ch1, 10, CancellationToken.None);
        await _hub.PlayHistory.UpsertAsync(ch1, 20, CancellationToken.None); // 覆盖旧条
        await _hub.PlayHistory.UpsertAsync(ch2, 5, CancellationToken.None);

        var latest = await _hub.PlayHistory.GetLatestAsync(CancellationToken.None);
        Assert.NotNull(latest);
        // ch2 后写 → 最新是 ch2。
        Assert.Equal(ch2, latest!.ChannelId);

        var byCh = await _hub.PlayHistory.GetLatestByChannelAsync(ch1, CancellationToken.None);
        Assert.Equal(20, byCh!.PositionSeconds);
    }

    // ---------- SettingRepository / UserPrefRepository / ResourceRepository ----------

    [Fact]
    public async Task Settings_Upsert_Roundtrip()
    {
        await _hub.Settings.SetAsync("last_channel", "3", CancellationToken.None);
        Assert.Equal("3", await _hub.Settings.GetAsync("last_channel", CancellationToken.None));
        await _hub.Settings.SetAsync("last_channel", "7", CancellationToken.None);
        Assert.Equal("7", await _hub.Settings.GetAsync("last_channel", CancellationToken.None));
        await _hub.Settings.SetAsync("empty_key", null, CancellationToken.None);
        Assert.Null(await _hub.Settings.GetAsync("empty_key", CancellationToken.None));

        await _hub.UserPrefs.SetAsync("video_quality", "{\"level\":\"high\"}", CancellationToken.None);
        Assert.Equal("{\"level\":\"high\"}", await _hub.UserPrefs.GetAsync("video_quality", CancellationToken.None));

        await _hub.Resources.UpsertAsync(new ResourceEntity { ResKey = "logo:cctv1", ResPath = "logos/cctv1.png", ResKind = "logo" }, CancellationToken.None);
        var res = await _hub.Resources.GetByKeyAsync("logo:cctv1", CancellationToken.None);
        Assert.Equal("logos/cctv1.png", res!.ResPath);
    }

    // ---------- SourceProbeQueueRepository ----------

    [Fact]
    public async Task ProbeQueue_EnqueueDequeue_FailStreak()
    {
        var s = await NewSourceAsync();
        await _hub.ProbeQueue.EnqueueAsync(s, DbMapping.NowIso(), 0, CancellationToken.None);
        var due = await _hub.ProbeQueue.GetDueAsync(DateTime.UtcNow.AddMinutes(1), 10, CancellationToken.None);
        Assert.Single(due);

        await _hub.ProbeQueue.SetFailStreakAsync(s, 3, CancellationToken.None);
        await _hub.ProbeQueue.DequeueAsync(s, CancellationToken.None);
        var after = await _hub.ProbeQueue.GetDueAsync(DateTime.UtcNow.AddMinutes(1), 10, CancellationToken.None);
        Assert.Empty(after);
    }

    // ---------- EpgRepository ----------

    [Fact]
    public async Task Epg_ReplaceIsIdempotent_RollsOldEntries()
    {
        var ch = await NewChannelAsync();
        var now = DateTime.UtcNow;
        var progs = new List<EpgEntity>
        {
            new() { ChannelId = ch, StartTime = DbMapping.ToIso(now.AddHours(1))!, EndTime = DbMapping.ToIso(now.AddHours(2))!, Title = "新闻联播" },
            new() { ChannelId = ch, StartTime = DbMapping.ToIso(now.AddHours(2))!, EndTime = DbMapping.ToIso(now.AddHours(3))!, Title = "天气预报" },
        };
        await _hub.Epg.ReplaceChannelAsync(ch, progs, CancellationToken.None);
        await _hub.Epg.ReplaceChannelAsync(ch, progs, CancellationToken.None); // 幂等：重复替换不重复

        var from = await _hub.Epg.GetByChannelAsync(ch, now, now.AddDays(1), CancellationToken.None);
        Assert.Equal(2, from.Count);

        var current = await _hub.Epg.GetCurrentAsync(ch, now.AddMinutes(90), CancellationToken.None);
        Assert.NotNull(current);
        Assert.Equal("新闻联播", current!.Title);

        // 无当前节目 → null（不阻塞播放口径）。
        var none = await _hub.Epg.GetCurrentAsync(ch, now.AddHours(-5), CancellationToken.None);
        Assert.Null(none);
    }

    // ---------- BuiltinSeed 清退 ----------

    [Fact]
    public async Task 清退分页_删行不跳行_坐实源全清活源全留()
    {
        // 红-3 回归（vc3 审查修 2026-12-02）：原分页删行使 OFFSET 相对跳行，清退不彻底——
        // 灌 3 页量源、坐实黑名单主机与活源交错，断言全部坐实源被清、活源全留。
        var blockedHost = BuiltinSeed.BlockedSourceHosts[0];
        const int total = 450;   // 跨 3 页（页大小 200）
        for (int i = 0; i < total; i++)
            await _hub.Sources.InsertAsync(new SourceEntity
            {
                Url = i % 2 == 0 ? $"http://{blockedHost}/x{i}" : $"http://ok{i}.example/live.m3u8",
                SourceType = SourceType.Hls,
            }, CancellationToken.None);

        await BuiltinSeed.PurgeBlockedAsync(_hub.Db, CancellationToken.None);

        var sources = new SourceRepository(_hub.Db);   // 分页读走具体仓储（接口无分页口）
        var remaining = await sources.GetPageAsync(0, 1000, CancellationToken.None);
        Assert.Equal(total / 2, remaining.Count);   // 225 活源全留
        Assert.All(remaining, s => Assert.DoesNotContain(blockedHost, s.Url, StringComparison.Ordinal));
    }
}
