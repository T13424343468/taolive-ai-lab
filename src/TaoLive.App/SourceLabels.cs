// 源名字兜底推导（老板令 12-02 19:2x「源能不能取名字」）：库内 label 为空时按主机族/取票方式
// 推导人读名字（官方源/湖南CDN 等），种子灌库时由 SeedBuilder 落正式名，此处只作显示兜底。
using TaoLive.Model;

namespace TaoLive.App;

public static class SourceLabels
{
    /// <summary>源显示名：label 优先；空则按主机族推导；再兜底主机名。endpoint 版（界面台单快照用）。</summary>
    public static string Of(SourceEndpoint ep)
        => !string.IsNullOrWhiteSpace(ep.Label) ? ep.Label! : Derive(ep.Url, ep.Ticket);

    /// <summary>源显示名（URL+取票方式版）。</summary>
    public static string Derive(string url, SourceTicketKind ticket = SourceTicketKind.Direct)
    {
        var host = HostOf(url);
        // 主机族关键词优先（覆盖用户自加源与旧库无 label 行）
        foreach (var (kw, name) in FamilyTable)
            if (host.Contains(kw, StringComparison.OrdinalIgnoreCase)) return name;
        // 取票方式兜底（主机改版后仍能归类）
        return ticket switch
        {
            SourceTicketKind.YspCkey => "官方源",
            SourceTicketKind.CztvPage => "浙江广电",
            SourceTicketKind.GzstvReferer => "贵州广电",
            SourceTicketKind.KankanSign => "上海广电",
            SourceTicketKind.NmtvTable => "内蒙古广电",
            SourceTicketKind.GxtvTable => "广西广电",
            SourceTicketKind.JstvSign => "江苏广电",
            _ => host,
        };
    }

    /// <summary>主机族关键词 → 人读名（与 SeedBuilder 落名同表口径；SeedBuilder 引用本表保证一致）。</summary>
    internal static readonly (string Kw, string Name)[] FamilyTable =
    [
        ("cztv", "浙江广电"),
        ("gzstv", "贵州广电"),
        ("kankan", "上海广电"),
        ("nmtv", "内蒙古广电"),
        ("gxtv", "广西广电"),
        ("jstv", "江苏广电"),
        ("voc", "湖南移动CDN"),
        ("ysp", "官方源"),
        ("cctv", "官方源"),
    ];

    private static string HostOf(string url)
    {
        try { return new Uri(url, UriKind.Absolute).Host; }
        catch { return url.Length > 32 ? url[..32] : url; }
    }
}
