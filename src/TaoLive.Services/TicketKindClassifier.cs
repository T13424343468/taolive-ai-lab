namespace TaoLive.Services;

/// <summary>
/// 取票方式归类器（收录归类口径，2026-12-01 老板令「都要落的」）：订阅新源落库时按主机族
/// 判定取票方式字符串，与 sources.ticket_kind 枚举字符串口径一致
/// （direct/ysp_ckey/cztv_page/gzstv_referer/kankan_sign/nmtv_table/gxtv_table/jstv_sign/pending_fix）。
/// Services 层不能引用 Shim（依赖方向：Services→Contracts/Data），故用字符串而非枚举；
/// 枚举映射由 Shim 适配桥负责（SourceEntity.TicketKind → SourceTicketKind）。
/// 未命中已知主机族返回 direct（探活按行为复核，见 ProbeScheduler）。
/// </summary>
public static class TicketKindClassifier
{
    /// <summary>主机族 → 取票方式字符串（后缀匹配主机，按已知取票签名法登记）。</summary>
    private static readonly (string HostSuffix, string Kind)[] KnownFamilies =
    [
        (".ysp.cctv.cn", "ysp_ckey"),       // 央视频 cKey 本地签名
        ("zlive-das.cztv.com", "cztv_page"), // 浙江 cztv 入口页抓流
        ("api.gzstv.com", "gzstv_referer"),  // 贵州 Referer 防盗链
        ("kapi.kankanews.com", "kankan_sign"),// 上海 kankan MD5 签名
        ("api-bt.nmtv.cn", "nmtv_table"),    // 内蒙古 XXTEA 整表
        ("api2019.gxtv.cn", "gxtv_table"),   // 广西整表定位
        ("lived.jstv.com", "jstv_sign"),     // 江苏腾讯云防盗链签名
    ];

    /// <summary>收录归类：命中已知主机族返回对应取票方式；未命中返回 direct（直连候选，探活复核）。</summary>
    public static string Classify(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "direct";
        var host = uri.Host.ToLowerInvariant();
        foreach (var (suffix, kind) in KnownFamilies)
            if (host == suffix || host.EndsWith(suffix, StringComparison.Ordinal))
                return kind;
        return "direct";
    }
}
