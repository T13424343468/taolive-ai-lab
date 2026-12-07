extern alias l3session;

using Xunit;
using L3Contracts = TaoLive.Contracts;
using L3Standby = l3session::TaoLive.Session.Standby;

namespace TaoLive.Tests;

/// <summary>
/// 多源叠加加速回归（定稿六条，老板 2026-12-03 拍板）：共享段库进水/取水/过期/总闸、
/// 跨源 PROGRAM-DATE-TIME 对齐取水、共享水代理清单改写与按序取水（URL 命中→PDT 对齐→按需回源）。
/// 抓取走脚本化假账（不真联网）；总闸账用 try/finally 还原，防串测试。
/// </summary>
public class MultiSourceBoostTests
{
    private static void UsingMaster(bool on, Action body)
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = on;
        try { body(); }
        finally { L3Standby.SharedSegmentLibrary.MasterEnabled = old; L3Standby.SharedSegmentLibrary.Shared.Clear(); }
    }

    private static L3Contracts.SourceInfo Src(string url) => new(
        SourceId: Random.Shared.NextInt64(1, long.MaxValue),
        Url: url,
        SourceType: "hls",
        Headers: null,
        Status: "ok",
        QualityScore: 100,
        Priority: 1);

    [Fact]
    public void Deposit_Take_SameUrlHit()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://x/seg1.ts", [1, 2, 3], 4_000);
            Assert.True(lib.TryTake("http://x/seg1.ts", out var data));
            Assert.Equal(3, data.Length);
            Assert.Equal(3, lib.ServedBytes);
            Assert.Equal(1, lib.ServedCount);
        });
    }

    [Fact]
    public void MasterOff_LibraryInert()
    {
        UsingMaster(false, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://x/seg1.ts", [1, 2, 3], 4_000);
            Assert.False(lib.TryTake("http://x/seg1.ts", out _));
            Assert.Equal(0, lib.DepositedBytes);   // 关=不进不出，回单链路
        });
    }

    [Fact]
    public void ExpiredEntries_NotServed()
    {
        UsingMaster(true, () =>
        {
            // 假钟：入库后拨过存活窗（90 秒）
            var clock = new FakeClock();
            var lib = new L3Standby.SharedSegmentLibrary(clock);
            lib.Deposit("http://x/seg1.ts", [1], 4_000);
            clock.AdvanceMs(L3Standby.SharedSegmentLibrary.EntryTtlMs + 1);
            Assert.False(lib.TryTake("http://x/seg1.ts", out _));
        });
    }

    [Fact]
    public void PdtTake_OverlapMajority_Serves()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            // 备道段：绝对时刻 1000s 起、长 4 秒
            lib.Deposit("http://b/seg.ts", [7, 7, 7], 4_000, pdtStartSec: 1000.0);
            // 主画面请求段：绝对时刻 1001s 起、长 4 秒（重叠 3 秒过半）→ 喂
            Assert.True(lib.TryTakeByPdt(1001.0, 4_000, out var data, out var from));
            Assert.Equal("http://b/seg.ts", from);
            Assert.Equal(3, data.Length);
        });
    }

    [Fact]
    public void PdtTake_Misaligned_Skipped()
    {
        UsingMaster(true, () =>
        {
            var lib = new L3Standby.SharedSegmentLibrary();
            lib.Deposit("http://b/seg.ts", [7], 4_000, pdtStartSec: 1000.0);
            // 请求段与库内段完全不搭（对不上的跳过，绝不硬凑）
            Assert.False(lib.TryTakeByPdt(2000.0, 4_000, out _, out _));
        });
    }

    [Fact]
    public void HlsParser_CapturesProgramDateTime()
    {
        var body = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" +
                   "#EXT-X-PROGRAM-DATE-TIME:2026-12-03T12:00:00.000+08:00\n#EXTINF:4.0,\nseg.ts\n";
        var segs = L3Standby.HlsParser.ParseSegments(body, new Uri("http://x/live.m3u8"));
        var seg = Assert.Single(segs);
        Assert.Equal(4_000, seg.DurationMs);
        Assert.NotNull(seg.PdtSec);
        var expected = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds() / 1000.0;
        Assert.Equal(expected, seg.PdtSec!.Value, 3);
    }

    [Fact]
    public async Task SharedProxy_RewritesManifest_ServesLibraryFirst()
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = true;
        try
        {
            var lib = L3Standby.SharedSegmentLibrary.Shared;
            var manifest = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg1.ts\n";
            var segBytes = new byte[] { 9, 9, 9 };
            var fetch = new ScriptedFetch(manifest, segBytes);
            var source = Src("http://main.example/live.m3u8");
            await using var proxy = new L3Standby.SharedWaterProxy(
                source.Url, null, lib, fetch.Delegate);
            await proxy.StartAsync(CancellationToken.None);
            Assert.NotNull(proxy.ProxyUrl);

            // 清单：分片地址改指本地，标签原样保留
            using var http = new HttpClient();
            var body = await http.GetStringAsync(proxy.ProxyUrl);
            Assert.Contains("#EXT-X-TARGETDURATION:4", body);
            Assert.DoesNotContain("seg1.ts", body);
            Assert.Contains("/seg/", body);

            // 备道先入库同清单段（URL 命中口径）：代理喂库内字节，不回源
            var segUrl = new Uri(new Uri(source.Url), "seg1.ts").ToString();
            lib.Deposit(segUrl, segBytes, 4_000);
            var seg = await http.GetByteArrayAsync(ProxiedSegUrl(proxy.ProxyUrl!, body));
            Assert.Equal(segBytes, seg);
            Assert.Equal(0, fetch.SegmentFetches);   // 库命中：零回源
        }
        finally
        {
            L3Standby.SharedSegmentLibrary.MasterEnabled = old;
            L3Standby.SharedSegmentLibrary.Shared.Clear();
        }
    }

    [Fact]
    public async Task SharedProxy_Miss_FallsBackToOrigin()
    {
        var old = L3Standby.SharedSegmentLibrary.MasterEnabled;
        L3Standby.SharedSegmentLibrary.MasterEnabled = true;
        try
        {
            var lib = L3Standby.SharedSegmentLibrary.Shared;
            var manifest = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\nseg1.ts\n";
            var segBytes = new byte[] { 5, 5 };
            var fetch = new ScriptedFetch(manifest, segBytes);
            var source = Src("http://main.example/live.m3u8");
            await using var proxy = new L3Standby.SharedWaterProxy(
                source.Url, null, lib, fetch.Delegate);
            await proxy.StartAsync(CancellationToken.None);
            using var http = new HttpClient();
            var body = await http.GetStringAsync(proxy.ProxyUrl!);
            var seg = await http.GetByteArrayAsync(ProxiedSegUrl(proxy.ProxyUrl!, body));
            Assert.Equal(segBytes, seg);
            Assert.Equal(1, fetch.SegmentFetches);   // 未命中：按需回源（单链路口径），拉到顺手入库
            Assert.True(lib.TryTake(new Uri(new Uri(source.Url), "seg1.ts").ToString(), out _));
        }
        finally
        {
            L3Standby.SharedSegmentLibrary.MasterEnabled = old;
            L3Standby.SharedSegmentLibrary.Shared.Clear();
        }
    }

    private static string ProxiedSegUrl(string proxyUrl, string manifestBody)
    {
        var authority = new Uri(proxyUrl).GetLeftPart(UriPartial.Authority);
        foreach (var raw in manifestBody.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length > 0 && !line.StartsWith('#')) return authority + line;
        }
        throw new InvalidOperationException("清单里没有分片行");
    }

    private sealed class FakeClock : TimeProvider
    {
        private long _ms;
        public void AdvanceMs(long ms) => Interlocked.Add(ref _ms, ms);
        public override long GetTimestamp() => Interlocked.Read(ref _ms) * 1_000_000;
    }

    /// <summary>脚本化抓取账：清单返回固定体，段返回固定字节并计数。</summary>
    private sealed class ScriptedFetch(string manifest, byte[] segment)
    {
        public int SegmentFetches;

        public L3Standby.SegmentFetcher Delegate => Fetch;

        private Task<byte[]> Fetch(Uri url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            if (url.ToString().EndsWith(".m3u8", StringComparison.Ordinal))
                return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(manifest));
            Interlocked.Increment(ref SegmentFetches);
            return Task.FromResult(segment);
        }
    }
}
