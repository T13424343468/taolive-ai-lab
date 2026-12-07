using System.Collections.Concurrent;

namespace TaoLive.Session;

/// <summary>
/// 主机族判据（三备铁律 4「不同服务器」）：三路必须不同服务器（同服务器并发限制，0472.org 限频实证）。
/// 族=URL 主机（去端口、小写）；无主机按原串兜底。选源时在用三路族互斥，防同族并发撞限。
/// </summary>
public static class SourceHostFamily
{
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    /// <summary>取源主机族：URI 主机小写去端口；解析失败按原串（空串按空族，空族之间不互斥——无主机信息不硬拆）。</summary>
    public static string Of(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        return Cache.GetOrAdd(url, static u =>
        {
            try
            {
                if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return u;
                return uri.Host.ToLowerInvariant();
            }
            catch { return u; }
        });
    }

    /// <summary>候选里挑「族互斥」的前 n 个（评分序）：已在用族跳过，凑不满有多少要多少。</summary>
    public static IReadOnlyList<T> PickDistinct<T>(IEnumerable<T> ordered, Func<T, string> familyOf,
        IReadOnlyCollection<string> occupiedFamilies, int count)
    {
        var taken = new HashSet<string>(occupiedFamilies, StringComparer.Ordinal);
        var picked = new List<T>();
        foreach (var item in ordered)
        {
            if (picked.Count >= count) break;
            var family = familyOf(item);
            if (family.Length > 0 && !taken.Add(family)) continue;   // 同族已在用：跳过
            picked.Add(item);
        }
        return picked;
    }
}
