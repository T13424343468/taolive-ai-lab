using TaoLive.Session;
using TaoLive.Model;
using Xunit;

namespace TaoLive.Tests;

/// <summary>
/// 页签口径批（760f141）回归护栏（审查 Y2，2026-12-03）：
/// 海外页签=海外台+专项台；卫视只留省台；地方台只留城市台/自有源；央视含 CGTN。
/// 断言先行（编码规范一.10）：什么输入、什么预期，逐条落明。
/// </summary>
public class ListTabFilterTests
{
    private static Channel Ch(int n, string name, ChannelCategory cat) => new()
    {
        Number = n, Name = name, Category = cat, SourceId = $"src{n}",
        SourceEndpoints = { new SourceEndpoint($"http://s{n}/live.m3u8", SourceKind.Cdn, 0) },
    };

    private static readonly Channel[] Sample =
    {
        Ch(1, "CCTV1综合", ChannelCategory.Cctv),
        Ch(2, "CGTN纪录", ChannelCategory.Cgtn),
        Ch(3, "CETV-1", ChannelCategory.Special),
        Ch(4, "浙江卫视", ChannelCategory.Provincial),
        Ch(5, "杭州综合", ChannelCategory.City),
        Ch(6, "我的自有台", ChannelCategory.UserSource),
        Ch(7, "TVBS", ChannelCategory.Overseas),
        Ch(8, "VoA TV China", ChannelCategory.Overseas),
        Ch(9, "CCTV风云剧场", ChannelCategory.Special), // 老板 12-03 23:2x 反馈：CCTV 开头专项台须归央视
    };

    private static bool Always(Channel _) => true;

    [Fact]
    public void Overseas_Tab_ContainsOverseasAndSpecial_Only()
    {
        var got = ListTabs.Filter(ListTabs.Tab.Overseas, Sample, Always);
        // 断言：海外页签=海外台+专项台（老板 12-03 20:1x 令「海外可以加，然后把专项也放进海外」）。
        // 组内排序由 23:1x 真机反馈令改为「真海外在前、专项缀后」，有专测覆盖，此处只比集合。
        Assert.Equal(
            new HashSet<string> { "CETV-1", "TVBS", "VoA TV China" },
            got.Select(c => c.Name).ToHashSet());
        // 断言：省台/城市台/央视不混入海外页签。
        Assert.DoesNotContain(got, c => c.Category is ChannelCategory.Provincial or ChannelCategory.City or ChannelCategory.Cctv);
    }

    [Fact]
    public void Overseas_Tab_ExcludesCctvNamedChannels_CctvTab_IncludesThem()
    {
        // 老板 2026-12-03 23:2x 真机反馈令：CCTV 开头的频道（风云剧场/第一剧场等央视专版）移出海外归央视。
        var overseas = ListTabs.Filter(ListTabs.Tab.Overseas, Sample, Always);
        // 断言：海外页签不含任何 CCTV 开头的台。
        Assert.DoesNotContain(overseas, c => c.Name.StartsWith("CCTV", StringComparison.OrdinalIgnoreCase));

        var cctv = ListTabs.Filter(ListTabs.Tab.Cctv, Sample, Always);
        // 断言：央视页签含 CCTV 开头的专项台（CCTV风云剧场），且排在本类央视台之后（按频道表原序缀后）。
        Assert.Contains("CCTV风云剧场", cctv.Select(c => c.Name));
        Assert.True(cctv.First(c => c.Name == "CCTV1综合").Number < cctv.First(c => c.Name == "CCTV风云剧场").Number);
    }

    [Fact]
    public void Overseas_Tab_TrueOverseasFirst_SpecialAfter()
    {
        // 老板 2026-12-03 23:1x 真机反馈令：海外页签内真海外排最上，专项（央视专版/剧集类）放下面。
        var got = ListTabs.Filter(ListTabs.Tab.Overseas, Sample, Always);
        // 断言：全部海外台（TVBS/VoA）排在全部专项台（CETV-1）之前，组间不混排。
        var overseasIdx = got.Select((c, i) => (c, i)).Where(x => x.c.Category == ChannelCategory.Overseas).Select(x => x.i);
        var specialIdx = got.Select((c, i) => (c, i)).Where(x => x.c.Category == ChannelCategory.Special).Select(x => x.i);
        Assert.All(overseasIdx, oi => Assert.All(specialIdx, si => Assert.True(oi < si, "真海外台必须排在专项台之前")));
        // 断言：组内保持频道表原序（TVBS 在 VoA 前）。
        Assert.True(got.First(c => c.Name == "TVBS").Number < got.First(c => c.Name == "VoA TV China").Number);
    }

    [Fact]
    public void Satellite_Tab_ProvincialOnly_Local_Tab_CityAndUserSource()
    {
        // 断言：卫视页签只留省台（专项/海外不再兜入）。
        var sat = ListTabs.Filter(ListTabs.Tab.Satellite, Sample, Always);
        Assert.Equal(["浙江卫视"], sat.Select(c => c.Name));

        // 断言：地方台页签只放真城市台+自有源（vc53 v22 第 7 项口径保持）。
        var local = ListTabs.Filter(ListTabs.Tab.Local, Sample, Always);
        Assert.Equal(["杭州综合", "我的自有台"], local.Select(c => c.Name));
    }

    [Fact]
    public void Cctv_Tab_IncludesCgtn_All_Tab_ReturnsEverything()
    {
        // 断言：央视页签含 CGTN（老板 12-03 20:0x 令「CGTN 归央视」）；
        // 23:2x 令后 CCTV 开头专项台（CCTV风云剧场）也归央视，缀在本类台后（原序）。
        var cctv = ListTabs.Filter(ListTabs.Tab.Cctv, Sample, Always);
        Assert.Equal(["CCTV1综合", "CGTN纪录", "CCTV风云剧场"], cctv.Select(c => c.Name));

        // 断言：全部页签原序全量返回。
        var all = ListTabs.Filter(ListTabs.Tab.All, Sample, Always);
        Assert.Equal(Sample.Length, all.Count);
    }

    [Fact]
    public void NextTab_Cycle_endsWithOverseas()
    {
        // 断言：页签循环顺序 全部→收藏→央视→卫视→地方台→海外（枚举序即行序），海外后回全部。
        Assert.Equal(ListTabs.Tab.Favorite, ListTabs.NextTab(ListTabs.Tab.All, rightward: true));
        Assert.Equal(ListTabs.Tab.Overseas, ListTabs.NextTab(ListTabs.Tab.Local, rightward: true));
        Assert.Equal(ListTabs.Tab.All, ListTabs.NextTab(ListTabs.Tab.Overseas, rightward: true));
    }
}
