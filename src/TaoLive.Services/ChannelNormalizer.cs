using System.Text;

namespace TaoLive.Services;

/// <summary>
/// 频道名称归一（设计书 4.1）：去空格、统一大小写、常见别名表。
/// 归一键用于合并去重；规范名用于展示与检索。
/// </summary>
public static class ChannelNormalizer
{
    /// <summary>常见别名 → 规范名（展示用）。</summary>
    private static readonly Dictionary<string, string> AliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CCTV1"] = "CCTV-1", ["CCTV2"] = "CCTV-2", ["CCTV3"] = "CCTV-3",
        ["CCTV4"] = "CCTV-4", ["CCTV5"] = "CCTV-5", ["CCTV6"] = "CCTV-6",
        ["CCTV7"] = "CCTV-7", ["CCTV8"] = "CCTV-8", ["CCTV9"] = "CCTV-9",
        ["CCTV10"] = "CCTV-10", ["CCTV11"] = "CCTV-11", ["CCTV12"] = "CCTV-12",
        ["CCTV13"] = "CCTV-13", ["CCTV14"] = "CCTV-14", ["CCTV15"] = "CCTV-15",
        ["CCTV16"] = "CCTV-16", ["CCTV17"] = "CCTV-17",
    };

    /// <summary>归一键：去空格/连字符/下划线，统一大写。用于同名频道合并去重。</summary>
    public static string NormalizeKey(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            if (ch is ' ' or '-' or '_' or '　')
                continue;
            sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }

    /// <summary>规范名：别名表归位（如 cctv1 → CCTV-1），其余返回去首尾空白的原名。</summary>
    public static string CanonicalName(string name)
    {
        var trimmed = name.Trim();
        var key = NormalizeKey(trimmed);
        return AliasMap.TryGetValue(key, out var canonical) ? canonical : trimmed;
    }

    /// <summary>按台名猜分类：央视 / 卫视 / 地方 / 其他。</summary>
    public static string GuessCategory(string name)
    {
        var upper = name.ToUpperInvariant();
        if (upper.Contains("CCTV") || upper.Contains("CGTN") || name.Contains("央视"))
            return "央视";
        if (name.Contains("卫视"))
            return "卫视";
        return "地方";
    }
}
