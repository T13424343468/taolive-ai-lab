using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TaoLive.Contracts;
using TaoLive.Services;

namespace TaoLive.Win;

/// <summary>
/// 轻量档取帧识别·电脑端服务（老板 2026-12-04 15:4x 拍板「原生解码取帧」；电视端同款移植）。
///
/// 链路：探活批次收尾 → 喂活源 → 本服务串行后台队列逐源取帧（taoframe.dll 原生独立读流通道，
/// 与播放管线零共享）→ 台标形状匹配（MarkMatcher）→ 两帧命中同一模板才确认 →
/// 确认后把该源挂到正台下面（新增挂链，幂等）。
///
/// 底线（老板 2026-12-04 令，逐条落死，与电视端同口径）：
/// - 不加分类不改页面结构：本服务纯后台，界面零新增元素；
/// - 不改表结构：判定记账走缓存文件 frame_probe_cache.json，库表一个字段不动；
/// - 只增不减：确认命中只做「新增挂链」一种动作，不删台不删源不删链不改名，散台原样保留；
/// - 宁缺毋滥：未命中/取帧失败/超时一律不动，不判死不判错不归并；死活只由探活判定；
///   每源无论成败 7 天冷却，不反复折腾。
/// </summary>
public static class FrameProbeService
{
    /// <summary>取帧整体超时：到点放弃，绝不挂死队列（原生件网络卡死只挂本调用）。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);
    /// <summary>冷却周期：无论成败 7 天内不重试同一源。</summary>
    private static readonly TimeSpan Cooldown = TimeSpan.FromDays(7);
    /// <summary>每轮批次最多处理源数：限速让路，不抢播放资源。</summary>
    private const int BatchLimit = 20;
    /// <summary>源间间隔（毫秒）：串行慢走。</summary>
    private const int GapBetweenSourcesMs = 5000;
    /// <summary>帧归一宽度：缩到 640 宽再匹配，控算量。</summary>
    private const int FrameWidth = 640;

    private static readonly ConcurrentQueue<string> _queue = new();
    private static readonly object _cacheLock = new();
    private static Dictionary<string, (long T, string? Ok)> _cache = new();
    private static string _cachePath = "";
    private static Task? _loop;
    private static readonly List<Tpl> _templates = new();
    private static bool _templatesBuilt;

    /// <summary>喂活源：探活批次收尾调用。库内 ok/slow 活源，过冷却过滤后入队。</summary>
    public static void EnqueueAliveSources()
    {
        try
        {
            var hub = TaoLive.App.AppHost.Hub;
            var known = LoadCache();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long cooldownMs = (long)Cooldown.TotalMilliseconds;
            _ = Task.Run(async () =>
            {
                try
                {
                    // 活源口径：状态 ok 或 slow（探活判活）；dead/unknown 不喂（宁缺毋滥）
                    var alive = await hub.Sources.GetDueForProbeAsync(DateTimeOffset.UtcNow.AddDays(1).DateTime, 500,
                        CancellationToken.None).ConfigureAwait(false);
                    int fed = 0;
                    foreach (var s in alive)
                    {
                        if (fed >= BatchLimit) break;
                        if (s.Status != SourceStatus.Ok && s.Status != SourceStatus.Slow) continue;
                        if (known.TryGetValue(s.Url, out var c) && now - c.T < cooldownMs) continue; // 冷却内不重试
                        if (_queue.Contains(s.Url)) continue;
                        _queue.Enqueue(s.Url);
                        fed++;
                    }
                    EnsureLoop();
                }
                catch { /* 喂源失败不挡探活：下批次再喂 */ }
            });
        }
        catch { /* 库未就绪等：静默，下批次再喂 */ }
    }

    /// <summary>确保后台循环在跑（幂等）。</summary>
    private static void EnsureLoop()
    {
        if (_loop is { IsCompleted: false }) return;
        _loop = Task.Run(RunLoopAsync);
    }

    private static async Task RunLoopAsync()
    {
        while (_queue.TryDequeue(out var url))
        {
            try
            {
                var confirmed = await ProbeUrlAsync(url).ConfigureAwait(false);
                Record(url, confirmed);
                if (confirmed is not null) await LinkSourceToChannelAsync(url, confirmed).ConfigureAwait(false);
            }
            catch { Record(url, null); } // 任何异常按未命中记账，绝不挡队列
            await Task.Delay(GapBetweenSourcesMs).ConfigureAwait(false);
        }
    }

    /// <summary>取两帧+匹配：返回确认的正台名（模板 key），未确认返回 null。
    /// 双帧由原生件内定（第二帧时间戳 ≥ 第一帧 +1 秒，格式跳变弃 B 宁缺毋滥）。</summary>
    private static async Task<string?> ProbeUrlAsync(string url)
    {
        return await Task.Run(() =>
        {
            BuildTemplatesIfNeeded();
            if (_templates.Count == 0) return null;
            var grab = MediaFrameGrabber.GrabTwoFrames(url);
            if (grab is null) return null; // 取不到帧：不动（宁缺毋滥）
            var hit1 = MatchFrame(grab.PixelsA, grab.Width, grab.Height);
            if (!hit1.Hit) return null;
            var hit2 = MatchFrame(grab.PixelsB, grab.Width, grab.Height);
            // 双帧须命中同一模板：防转场/广告画面误判（判定口径第 4 条）
            if (!hit2.Hit || hit2.TemplateIndex != hit1.TemplateIndex) return null;
            return _templates[hit1.TemplateIndex].ChannelName;
        }).WaitAsync(ProbeTimeout).ConfigureAwait(false);
    }

    /// <summary>整帧 ARGB → 缩到 640 宽（最近邻）→ 匹配。</summary>
    private static MarkMatcher.MarkMatch MatchFrame(int[] pixels, int srcW, int srcH)
    {
        if (srcW <= 0 || srcH <= 0) return default;
        int w = Math.Min(FrameWidth, srcW);
        int h = (int)Math.Round(w * (double)srcH / srcW);
        if (h <= 0) return default;
        var scaled = new int[w * h];
        for (int y = 0; y < h; y++)
        {
            int sy = (int)((long)y * srcH / h);
            if (sy >= srcH) sy = srcH - 1;
            for (int x = 0; x < w; x++)
            {
                int sx = (int)((long)x * srcW / w);
                if (sx >= srcW) sx = srcW - 1;
                scaled[y * w + x] = pixels[sy * srcW + sx];
            }
        }
        return MarkMatcher.Match(scaled, w, h, _templates.Select(t => t.Norm).ToList());
    }

    private static void Record(string url, string? ok)
    {
        lock (_cacheLock)
        {
            LoadCacheLocked();
            _cache[url] = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ok);
            SaveCacheLocked();
        }
    }

    private static Dictionary<string, (long T, string? Ok)> LoadCache()
    {
        lock (_cacheLock) { LoadCacheLocked(); return new Dictionary<string, (long, string?)>(_cache); }
    }

    /// <summary>缓存路径：%LOCALAPPDATA%/TaoLive/frame_probe_cache.json（不改表结构口径）。</summary>
    private static string CachePath()
    {
        if (_cachePath.Length == 0)
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _cachePath = Path.Combine(localAppData, "TaoLive", "frame_probe_cache.json");
        }
        return _cachePath;
    }

    private static void LoadCacheLocked()
    {
        if (_cache.Count > 0) return;
        try
        {
            string path = CachePath();
            if (File.Exists(path))
            {
                var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, (long T, string? Ok)>>(
                    File.ReadAllText(path));
                if (json is not null) _cache = json;
            }
        }
        catch { _cache = new(); } // 缓存坏按空账跑：大不了重试一遍
    }

    private static void SaveCacheLocked()
    {
        try
        {
            string path = CachePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(_cache));
        }
        catch { /* 写盘失败下轮再写 */ }
    }

    /// <summary>确认挂链：源挂到正台下面（新增挂链，幂等；只增不减——不删不改名）。</summary>
    private static async Task LinkSourceToChannelAsync(string url, string channelName)
    {
        try
        {
            var hub = TaoLive.App.AppHost.Hub;
            var channel = await hub.Channels.FindByNameAsync(
                ChannelNormalizer.NormalizeKey(channelName), CancellationToken.None).ConfigureAwait(false);
            if (channel is null) return; // 正台不在库：不动（不建台不猜）
            var source = await hub.Sources.FindByUrlAsync(url, CancellationToken.None).ConfigureAwait(false);
            if (source is null) return;
            var links = await hub.ChannelSources.GetByChannelAsync(channel.ChannelId, CancellationToken.None)
                .ConfigureAwait(false);
            if (links.Any(l => l.SourceId == source.SourceId)) return; // 已挂：幂等
            await hub.ChannelSources.LinkAsync(channel.ChannelId, source.SourceId, links.Count,
                CancellationToken.None).ConfigureAwait(false); // 挂链尾：优先级排现有之后
        }
        catch { /* 挂链失败不挡队列：缓存已记确认，冷却后不再重试（挂链下次收录自然补） */ }
    }

    // —— 模板库：内置台标 PNG 懒加载归一（252 枚，零网络依赖） ——

    private sealed class Tpl
    {
        public string ChannelName = "";
        public MarkMatcher.NormTemplate Norm = new();
    }

    private static void BuildTemplatesIfNeeded()
    {
        if (_templatesBuilt) return;
        try
        {
            int idx = 0;
            foreach (var (name, file) in ChannelLogoMap.AllLogos())
            {
                var px = DecodeLogo(file);
                if (px is not { } logo) continue;
                var norm = MarkMatcher.BuildTemplate(logo.Pixels, logo.Width, logo.Height, idx);
                if (norm.Aspect <= 0) continue;
                _templates.Add(new Tpl { ChannelName = name, Norm = norm });
                idx++;
            }
        }
        catch { /* 模板构建失败：本轮不识别，下进程再建 */ }
        _templatesBuilt = true;
    }

    /// <summary>解码台标 PNG（部署副本 logos/*.png）：WinRT BitmapDecoder 出 Bgra8，按小端 int32 读即 ARGB。</summary>
    private static (int[] Pixels, int Width, int Height)? DecodeLogo(string relativePath)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, relativePath);
            if (!File.Exists(path)) return null;
            var decoded = Task.Run(async () =>
            {
                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read);
                var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(fs.AsRandomAccessStream());
                var provider = await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                    new Windows.Graphics.Imaging.BitmapTransform(), // 原样：模板按原始尺寸建
                    Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                    Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
                return (provider.DetachPixelData(), (int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
            }).GetAwaiter().GetResult();
            var (bgra, w, h) = decoded;
            if (w <= 0 || h <= 0 || bgra.Length < w * h * 4) return null;
            var pixels = new int[w * h];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = BitConverter.ToInt32(bgra, i * 4); // B,G,R,A 小端读 = 0xAARRGGBB
            return (pixels, w, h);
        }
        catch { return null; }
    }
}
