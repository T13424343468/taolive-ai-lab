using System.Text.Json;
using System.Xml.Linq;
using TaoLive.Contracts;

namespace TaoLive.Services;

/// <summary>清单解析出的单条频道条目。</summary>
public sealed record FeedEntry(string Name, string Url, string? Logo, string? EpgTitle);

/// <summary>XMLTV 节目条目：带频道名归属（归一后匹配本地频道）。</summary>
public sealed record XmltvProgram(string ChannelName, EpgProgram Program);

/// <summary>清单解析结果：频道条目 + 节目单（XMLTV）。</summary>
public sealed record FeedParseResult(IReadOnlyList<FeedEntry> Channels, IReadOnlyList<XmltvProgram> Programs);

/// <summary>
/// 订阅清单解析（设计书 4.1）：auto / txt / m3u / json / xmltv。
/// txt 每行「名称,URL」；m3u 解析 #EXTINF；JSON 数组 [{name,url,logo}]；XMLTV 解析节目单。
/// </summary>
public static class FeedParser
{
    public static FeedParseResult Parse(string content, string format)
    {
        var effective = format == "auto" ? Detect(content) : format;
        return effective switch
        {
            "m3u" => ParseM3U(content),
            "json" => ParseJson(content),
            "xmltv" => ParseXmltv(content),
            _ => ParseTxt(content),
        };
    }

    private static string Detect(string content)
    {
        var t = content.TrimStart();
        if (t.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase) || t.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            return "m3u";
        if (t.StartsWith("{") || t.StartsWith("["))
            return "json";
        if (t.StartsWith("<?xml") || t.StartsWith("<tv", StringComparison.OrdinalIgnoreCase))
            return "xmltv";
        return "txt";
    }

    private static FeedParseResult ParseTxt(string content)
    {
        var list = new List<FeedEntry>();
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#"))
                continue;
            var parts = line.Split(new[] { ',', '|', '\t' }, 2);
            if (parts.Length != 2)
                continue;
            var name = parts[0].Trim();
            var url = parts[1].Trim();
            if (name.Length > 0 && Uri.TryCreate(url, UriKind.Absolute, out _))
                list.Add(new FeedEntry(name, url, null, null));
        }
        return new FeedParseResult(list, Array.Empty<XmltvProgram>());
    }

    private static FeedParseResult ParseM3U(string content)
    {
        var list = new List<FeedEntry>();
        string? pendingName = null;
        string? pendingLogo = null;
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                pendingName = null;
                pendingLogo = null;
                var commaIdx = line.IndexOf(',');
                if (commaIdx >= 0)
                    pendingName = line[(commaIdx + 1)..].Trim();
                var logoIdx = line.IndexOf("tvg-logo=", StringComparison.OrdinalIgnoreCase);
                if (logoIdx >= 0)
                {
                    var rest = line[(logoIdx + "tvg-logo=".Length)..].TrimStart('"');
                    var endQuote = rest.IndexOf('"');
                    if (endQuote > 0)
                        pendingLogo = rest[..endQuote];
                }
            }
            else if (line.Length > 0 && !line.StartsWith("#"))
            {
                if (pendingName is not null && Uri.TryCreate(line, UriKind.Absolute, out _))
                    list.Add(new FeedEntry(pendingName, line, pendingLogo, null));
                pendingName = null;
                pendingLogo = null;
            }
        }
        return new FeedParseResult(list, Array.Empty<XmltvProgram>());
    }

    private static FeedParseResult ParseJson(string content)
    {
        var list = new List<FeedEntry>();
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var url = item.TryGetProperty("url", out var u) ? u.GetString() : null;
                    var logo = item.TryGetProperty("logo", out var l) ? l.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(url) &&
                        Uri.TryCreate(url, UriKind.Absolute, out _))
                        list.Add(new FeedEntry(name!, url!, logo, null));
                }
            }
        }
        catch (JsonException)
        {
            // 非法 JSON 按空清单处理，不覆盖本地（防误清）
        }
        return new FeedParseResult(list, Array.Empty<XmltvProgram>());
    }

    /// <summary>XMLTV 节目单：channel display-name 归一匹配本地频道；programme 入节目单。</summary>
    private static FeedParseResult ParseXmltv(string content)
    {
        var programs = new List<XmltvProgram>();
        try
        {
            var doc = XDocument.Parse(content);
            var channelNames = new Dictionary<string, string>();
            foreach (var ch in doc.Descendants("channel"))
            {
                var id = (string?)ch.Attribute("id");
                var display = ch.Element("display-name")?.Value;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(display))
                    channelNames[id] = display;
            }
            foreach (var p in doc.Descendants("programme"))
            {
                var channelId = (string?)p.Attribute("channel");
                if (channelId is null || !channelNames.TryGetValue(channelId, out var name))
                    continue;
                var start = ParseXmltvTime((string?)p.Attribute("start"));
                var stop = ParseXmltvTime((string?)p.Attribute("stop"));
                var title = p.Element("title")?.Value;
                if (start.HasValue && stop.HasValue && !string.IsNullOrWhiteSpace(title))
                    programs.Add(new XmltvProgram(name,
                        new EpgProgram(0, start.Value, stop.Value, title!, p.Element("desc")?.Value)));
            }
        }
        catch (System.Xml.XmlException)
        {
            // 非法 XML 按空节目单处理
        }
        return new FeedParseResult(Array.Empty<FeedEntry>(), programs);
    }

    /// <summary>XMLTV 时间格式：YYYYMMDDHHmmss [±HHMM]。</summary>
    private static DateTime? ParseXmltvTime(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length < 14)
            return null;
        try
        {
            var y = int.Parse(s[..4]);
            var mo = int.Parse(s[4..6]);
            var d = int.Parse(s[6..8]);
            var h = int.Parse(s[8..10]);
            var mi = int.Parse(s[10..12]);
            var sec = int.Parse(s[12..14]);
            var tail = s[14..].TrimStart();   // 兼容 "20261201120000 +0800" 的空格分隔
            if (tail.Length >= 5 && (tail[0] == '+' || tail[0] == '-'))
            {
                var oh = int.Parse(tail.Substring(1, 2));
                var om = int.Parse(tail.Substring(3, 2));
                var offset = new TimeSpan(oh, om, 0);
                if (tail[0] == '-')
                    offset = -offset;
                return new DateTimeOffset(y, mo, d, h, mi, sec, offset).UtcDateTime;
            }
            return new DateTime(y, mo, d, h, mi, sec, DateTimeKind.Utc);
        }
        catch (FormatException)
        {
            return null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
