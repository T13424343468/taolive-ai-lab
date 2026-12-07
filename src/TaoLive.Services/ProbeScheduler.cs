using System.Net.Http.Headers;
using TaoLive.Contracts;

namespace TaoLive.Services;

/// <summary>
/// 探活调度（设计书 4.2/4.3 供血）。
/// 判死：连续 N 次失败且永久类（404/format）→ 拉黑；可自愈类降频重探；慢源降权不拉黑；
/// 拉黑源 7 天低频复活重探，活了自动解黑。全部经播放优先资源闸让路。
/// </summary>
public sealed class ProbeScheduler : IProbeScheduler
{
    /// <summary>判死阈值：连续失败次数（起步值，可配）。</summary>
    public int DeathStreak { get; set; } = 3;
    /// <summary>慢源阈值（毫秒）。</summary>
    public int SlowLatencyMs { get; set; } = 3000;
    /// <summary>拉黑源复活重探周期。</summary>
    public TimeSpan ResurrectInterval { get; set; } = TimeSpan.FromDays(7);
    /// <summary>单轮处理上限。</summary>
    public int BatchLimit { get; set; } = 50;
    /// <summary>同源探活最小间隔（老板 2026-12-02 令：同源台间 ≥30 秒，拉开不齐射）。</summary>
    public TimeSpan MinGapPerOrigin { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>活源复探周期（老板 2026-12-02 令：活源 5 分钟复探，不探一次就丢；后台档 2.5 分钟）。</summary>
    public TimeSpan HealthyReprobeInterval { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>复探时刻抖动上限（毫秒）：打散同源同拍齐射（后台档 15 秒）。</summary>
    public int JitterMaxMs { get; set; } = 30_000;
    /// <summary>失败退避起步（分钟，后台运行档旋钮）：翻倍封顶 24h 不动；前台 5、后台 2.5。</summary>
    public double FailBackoffBaseMin { get; set; } = 5;
    /// <summary>测速复测间隔（老板 2026-12-02 令「4项马上铺开设计落码真接线」）：
    /// 窗口内已有新鲜速度样本不重复实拉，控流量；过期再测，速度跟手不陈旧。</summary>
    public TimeSpan SpeedRecheckInterval { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>单次测速实拉字节封顶（防大流量）。</summary>
    public long SpeedSampleBytes { get; set; } = 256 * 1024;
    /// <summary>单次测速超时（让路不阻塞探活节奏）。</summary>
    public TimeSpan SpeedProbeTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, long> _lastProbeMsByOrigin = new();
    private readonly object _paceLock = new();

    /// <summary>探活批次完成通知（vc8 旧预检链退役接位）：每轮 RunDueAsync 收尾触发一次，
    /// 端壳健康板凭此从库刷新读数。无订阅者零开销。</summary>
    public event Action? BatchCompleted;

    /// <summary>网络采样通知（断网监测数据源）：每次探活回执 success+时延；
    /// 端壳断网守卫凭此判网络恢复沿，替代退役的壳层探活喂点。</summary>
    public event Action<bool, int>? NetworkSample;

    /// <summary>正播让路钩子（老板 2026-12-06 令「正播不判死」）：端壳装配——入参源 URL，
    /// 命中=该源属正播中的台。命中源本轮探活让路：重排队 +2 分钟跳过，不计失败不进退避账。
    /// 未装配（null）按原节奏走。</summary>
    public static Func<string, bool>? PlayingChannelUrlGuard;

    private readonly ISourceRepository _sources;
    private readonly ISourceProbeQueueRepository _queue;
    private readonly ISourceStatsRepository _stats;
    private readonly IResourceGate _gate;
    private readonly HttpClient _http;
    private readonly IProbeNetworkReporter? _reporter;
    private readonly OutboundScheduler? _scheduler;
    private readonly TimeProvider _clock;

    /// <summary>探活结果回报（资源闸弱网检测的数据来源）。</summary>
    public interface IProbeNetworkReporter
    {
        void Report(bool success, int latencyMs);
    }

    public ProbeScheduler(
        ISourceRepository sources,
        ISourceProbeQueueRepository queue,
        ISourceStatsRepository stats,
        IResourceGate gate,
        HttpClient http,
        IProbeNetworkReporter? reporter = null,
        TimeProvider? clock = null,
        OutboundScheduler? scheduler = null)
    {
        _sources = sources;
        _queue = queue;
        _stats = stats;
        _gate = gate;
        _http = http;
        _reporter = reporter;
        _clock = clock ?? TimeProvider.System;
        _scheduler = scheduler;
    }

    /// <summary>后台运行档落档（老板 2026-12-06 令）：探活活源复探 5min→2.5min、抖动 30s→15s、
    /// 失败退避起步 5min→2.5min（翻倍封顶 24h 不动）；同源最小间隔 30s 与测速复测 30min 保留不动。
    /// 由 AppHost 经 RunProfile.Subscribe 装配，前后台切换零重启。</summary>
    public void ApplyRunProfile(bool background)
    {
        HealthyReprobeInterval = background ? TimeSpan.FromMinutes(2.5) : TimeSpan.FromMinutes(5);
        JitterMaxMs = background ? 15_000 : 30_000;
        FailBackoffBaseMin = background ? 2.5 : 5;
    }

    public async Task RunDueAsync(CancellationToken ct)
    {
        try
        {
            var due = await _queue.GetDueAsync(Now().UtcDateTime, BatchLimit, ct);
            foreach (var item in due)
            {
                ct.ThrowIfCancellationRequested();
                // 同源拉开（老板 2026-12-02 令）：同一 origin（主机）探活间隔 ≥ MinGapPerOrigin，
                // 不齐射；本轮跳过的源队列原样保留，下轮（60 秒拍）再探
                var source = await _sources.GetByIdAsync(item.SourceId, ct);
                if (source is null)
                {
                    await _queue.DequeueAsync(item.SourceId, ct);
                    continue;
                }
                if (OriginProbedTooSoon(source.Url))
                    continue;
                // 正播让路缓判（老板 2026-12-06 令「正播不判死」）：正播中的台探活让路——
                // 重排队 +2 分钟跳过本轮，不计失败不进退避账；端壳装配 guard（正播台源 URL 集合），未装配按原节奏走
                if (PlayingChannelUrlGuard?.Invoke(source.Url) == true)
                {
                    await _queue.DequeueAsync(item.SourceId, ct);
                    await _queue.EnqueueAsync(item.SourceId, Now().AddMinutes(2).ToString("O"), 0, ct);
                    continue;
                }
                // 统一发令处（老板 2026-12-02 拍板）：探活进 Probe 道排队，播放优先、严格道序；
                // 车道内顺序（库队列+优先级+同源间隔+抖动）原样保留。未装配发令处按旧闸走（测试桩兼容）。
                IDisposable lease;
                if (_scheduler is { } sched)
                    lease = await sched.AcquireAsync(OutboundScheduler.Lane.Probe, ct, OriginKey(source.Url)).ConfigureAwait(false);
                else if (!_gate.TryAcquire("probe", out var l)) return;
                else lease = l;
                using (lease)
                {
                    MarkOriginProbed(source.Url);
                    await ProbeOneAsync(item.SourceId, item.FailStreak, ct);
                }
            }
        }
        finally
        {
            BatchCompleted?.Invoke();
        }
    }

    /// <summary>同源节奏判定：该 origin 距上次探活不足最小间隔=太近，本轮让路。</summary>
    private bool OriginProbedTooSoon(string url)
    {
        var origin = OriginKey(url);
        if (origin is null) return false;   // 解析不出主机不设限，按原节奏走
        long nowMs = Now().ToUnixTimeMilliseconds();
        lock (_paceLock)
        {
            return _lastProbeMsByOrigin.TryGetValue(origin, out var last)
                && nowMs - last < (long)MinGapPerOrigin.TotalMilliseconds;
        }
    }

    private void MarkOriginProbed(string url)
    {
        var origin = OriginKey(url);
        if (origin is null) return;
        lock (_paceLock)
        {
            _lastProbeMsByOrigin[origin] = Now().ToUnixTimeMilliseconds();
        }
    }

    /// <summary>origin 键：URL 主机（同主机=同源，含端口差异忽略——同站不同端口也拉开）。
    /// internal：统一发令处同源锁按 origin 排队（并发量定稿，探活道传 origin）。</summary>
    internal static string? OriginKey(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Length > 0
            ? u.Host.ToLowerInvariant()
            : null;
    }

    /// <summary>复探时刻抖动：0~JitterMaxMs 随机，打散同源同拍。</summary>
    private TimeSpan Jitter() => TimeSpan.FromMilliseconds(Random.Shared.Next(JitterMaxMs + 1));

    public async Task EnqueueAsync(long sourceId, bool priority, CancellationToken ct)
    {
        var due = priority ? Now() : Now().AddMinutes(5);
        await _queue.EnqueueAsync(sourceId, due.ToString("O"), priority ? 1 : 0, ct);
    }

    public async Task ResurrectAsync(long sourceId, CancellationToken ct)
    {
        // 拉黑源低频复活重探；探活成功后自动解黑（ProbeOneAsync 内）
        await _queue.EnqueueAsync(sourceId, Now().Add(ResurrectInterval).ToString("O"), 0, ct);
    }

    private async Task ProbeOneAsync(long sourceId, int failStreak, CancellationToken ct)
    {
        var source = await _sources.GetByIdAsync(sourceId, ct);
        if (source is null)
        {
            await _queue.DequeueAsync(sourceId, ct);
            return;
        }

        var (success, latencyMs, failReason, contentType) = await ProbeHttpAsync(source, ct);
        _reporter?.Report(success, latencyMs ?? SlowLatencyMs);
        NetworkSample?.Invoke(success, latencyMs ?? SlowLatencyMs);

        // 真直播判定（老板 2026-12-02 竞品机制拍板）：清单带 #EXT-X-ENDLIST = 点播伪装直播
        // （测试卡/影片），连通再好也不算活源——改判永久类失败走判死拉黑清退；
        // 清单取不到（网络抖动）不妄判，维持原判
        if (success && IsPlaylistUrl(source.Url) && await IsFakeLivePlaylistAsync(source, ct))
        {
            success = false;
            failReason = FailReason.FakeLive;
        }

        // 分片实拉测速（老板 2026-12-02 令「4项马上铺开设计落码真接线」）：探活只证「通」，
        // 测速才证「快」——成功源抽样实拉首分片计吞吐，落库进质量分；节流控流量，失败只缺样本不改判死活
        double? speedKbps = null;
        if (success && await ShouldMeasureSpeedAsync(sourceId, ct))
            speedKbps = await MeasureSpeedAsync(source, ct);

        var stat = new SourceStatsEntity
        {
            SourceId = sourceId,
            CheckAt = NowText(),
            Success = success,
            LatencyMs = latencyMs,
            FailReason = failReason,
            NetClass = _gate.IsWeakNetwork ? NetClass.Weak : NetClass.Normal,
            SpeedKbps = speedKbps,
        };
        await _stats.InsertAsync(stat, ct);
        await _stats.TrimAsync(sourceId, 100, ct);

        var recent = await _stats.GetRecentAsync(sourceId, 10, ct);
        var score = ComputeQualityScore(recent);

        if (success)
        {
            // 行为复核改判（2026-12-01 落码）：按响应内容类型复核取票方式，不把 API 地址当死源拉黑
            await ReclassifyByBehaviorAsync(source, contentType, ct);
            var slow = IsConsistentlySlow(recent);
            await _sources.UpdateStatusAsync(sourceId, slow ? SourceStatus.Slow : SourceStatus.Ok, score, ct);
            if (source.Blacklisted)
                await _sources.SetBlacklistedAsync(sourceId, false, ct);   // 复活成功自动解黑
            await _queue.DequeueAsync(sourceId, ct);
            // 活源复探（老板 2026-12-02 令）：活源 5 分钟复探+抖动，不探一次就丢；
            // 探活队列常备活源，备源池读数始终新鲜
            await _queue.EnqueueAsync(sourceId,
                Now().Add(HealthyReprobeInterval).Add(Jitter()).ToString("O"), 0, ct);
            return;
        }

        // 失败路径（老板 2026-12-06 令「探活不拉黑」）：只记 Dead+指数退避重探，永不写拉黑——
        // 存量拉黑源走既有复活重探自然洗白（探活成功自动解黑）；种子内置假源/广告页拉黑
        // （BuiltinSeed 坐实名单）非探活所为，保留不动
        var newStreak = failStreak + 1;
        await _sources.UpdateStatusAsync(sourceId, SourceStatus.Dead, score, ct);

        // 失败源插队重探：首次失败 priority=1 尽快确认死活，其后指数退避（起步走运行档旋钮：
        // 前台 5min、后台 2.5min，翻倍封顶 24h 不动——老板 12-06 令「封顶 24h 不动」）
        var backoff = TimeSpan.FromMinutes(Math.Min(FailBackoffBaseMin * Math.Pow(2, newStreak - 1), 24 * 60));
        await _queue.DequeueAsync(sourceId, ct);
        await _queue.EnqueueAsync(sourceId, Now().Add(backoff).ToString("O"), newStreak == 1 ? 1 : 0, ct);
        await _queue.SetFailStreakAsync(sourceId, newStreak, ct);
    }

    private async Task<(bool Success, int? LatencyMs, string? FailReason, string? ContentType)> ProbeHttpAsync(SourceEntity source, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var req = new HttpRequestMessage(HttpMethod.Head, source.Url);
            if (!string.IsNullOrWhiteSpace(source.Headers))
                ApplyHeaders(req, source.Headers);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (resp.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed ||
                resp.StatusCode == System.Net.HttpStatusCode.NotImplemented)
            {
                // HEAD 不支持则改用短 GET（Range 0-1）
                using var getReq = new HttpRequestMessage(HttpMethod.Get, source.Url);
                getReq.Headers.Range = new RangeHeaderValue(0, 1);
                if (!string.IsNullOrWhiteSpace(source.Headers))
                    ApplyHeaders(getReq, source.Headers);
                using var getResp = await _http.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                sw.Stop();
                return (IsSuccess(getResp.StatusCode), (int)sw.ElapsedMilliseconds, null, getResp.Content.Headers.ContentType?.ToString());
            }
            sw.Stop();
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return (false, (int)sw.ElapsedMilliseconds, FailReason.NotFound, resp.Content.Headers.ContentType?.ToString());
            return (IsSuccess(resp.StatusCode), (int)sw.ElapsedMilliseconds, null, resp.Content.Headers.ContentType?.ToString());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, FailReason.Timeout, null);
        }
        catch (HttpRequestException ex)
        {
            var reason = ex.Message.Contains("404") ? FailReason.NotFound : FailReason.Other;
            return (false, null, reason, null);
        }
    }

    /// <summary>测速节流判定：最近一条成功流水已带新鲜速度样本（未超复测间隔）= 不重复实拉。
    /// 样本缺失或过期（含上轮测速失败）都重测，速度跟手不陈旧。</summary>
    private async Task<bool> ShouldMeasureSpeedAsync(long sourceId, CancellationToken ct)
    {
        var recent = await _stats.GetRecentAsync(sourceId, 1, ct);
        var last = recent.FirstOrDefault();
        return last is not { Success: true, SpeedKbps: not null }
            || !DateTimeOffset.TryParse(last.CheckAt, out var at)
            || Now() - at >= SpeedRecheckInterval;
    }

    /// <summary>
    /// 分片实拉测速（老板 2026-12-02 令「4项马上铺开设计落码真接线」）：
    /// GET 实拉至字节封顶（HLS 清单先取清单再取首分片——清单本身只有几 KB，测不出带宽），
    /// 吞吐 = 实收字节 / 1024 / 秒。封顶字节防大流量，超时让路不阻塞探活节奏；
    /// 测速失败只缺速度样本，不改判源死活、不抛出中断探活。
    /// </summary>
    private async Task<double?> MeasureSpeedAsync(SourceEntity source, CancellationToken ct)
    {
        try
        {
            // 播放让路（老板 2026-12-02 令「不能影响播放」）：开拉前再核一次闸，
            // 拿租约到开拉之间有间隙，播放水位掉下去就不实拉，只缺样本
            if (_gate.IsWeakNetwork || !_gate.PlaybackHealthy)
                return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(SpeedProbeTimeout);
            var url = source.Url;
            if (IsPlaylistUrl(url))
            {
                using var plReq = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(source.Headers))
                    ApplyHeaders(plReq, source.Headers);
                using var plResp = await _http.SendAsync(plReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!IsSuccess(plResp.StatusCode))
                    return null;
                var playlist = await plResp.Content.ReadAsStringAsync(cts.Token);
                var segment = FirstSegmentUrl(url, playlist);
                if (segment is null)
                    return null;
                url = segment;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, SpeedSampleBytes - 1);
            if (!string.IsNullOrWhiteSpace(source.Headers))
                ApplyHeaders(req, source.Headers);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!IsSuccess(resp.StatusCode))
                return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            long total = 0;
            var buffer = new byte[8192];
            while (total < SpeedSampleBytes)
            {
                // 播放让路（老板 2026-12-02 令「不能影响播放」）：逐块核闸，
                // 实拉中途播放水位掉下去/弱网立即收手，带宽还给播放，只缺样本
                if (_gate.IsWeakNetwork || !_gate.PlaybackHealthy)
                    return null;
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, SpeedSampleBytes - total)), cts.Token);
                if (read == 0) break;
                total += read;
            }
            sw.Stop();
            var seconds = sw.Elapsed.TotalSeconds;
            if (total == 0 || seconds <= 0)
                return null;
            return total / 1024.0 / seconds;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // 测速超时让路，只缺样本
        }
        catch (Exception)
        {
            return null; // 测速失败不改判死活、不中断探活
        }
    }

    /// <summary>HLS 清单判定：路径以 .m3u8/.m3u 结尾（大小写不敏感）。</summary>
    private static bool IsPlaylistUrl(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsolutePath : url.Split('?')[0];
        return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 假直播判定（老板 2026-12-02 竞品机制拍板）：GET 清单正文，含 #EXT-X-ENDLIST =
    /// 点播伪装直播（测试卡/影片），返回 true 清退；清单取不到/超时/非清单内容返回 false
    /// 不妄判——只清退坐实的假直播，不错杀网络抖动的真直播。
    /// </summary>
    private async Task<bool> IsFakeLivePlaylistAsync(SourceEntity source, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, source.Url);
            if (!string.IsNullOrWhiteSpace(source.Headers))
                ApplyHeaders(req, source.Headers);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!IsSuccess(resp.StatusCode))
                return false;
            var playlist = await resp.Content.ReadAsStringAsync(cts.Token);
            return playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false; // 清单拉取超时不妄判
        }
        catch (Exception)
        {
            return false; // 清单拉取失败不妄判
        }
    }

    /// <summary>清单首分片地址：跳过注释与空行取首个实体行；相对地址按清单 URL 归一。</summary>
    internal static string? FirstSegmentUrl(string playlistUrl, string playlist)
    {
        Uri? baseUri = Uri.TryCreate(playlistUrl, UriKind.Absolute, out var b) ? b : null;
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            if (Uri.TryCreate(line, UriKind.Absolute, out var abs))
                return abs.ToString();
            if (baseUri is not null && Uri.TryCreate(baseUri, line, out var rel))
                return rel.ToString();
            return null;
        }
        return null;
    }

    /// <summary>
    /// 行为复核改判（2026-12-01 落码）：探活拿到 2xx 后按响应内容类型复核取票方式——
    /// 流类型（mpegurl/video/mp2t/octet-stream）= 直连实锤，纠正误判的家族归类；
    /// JSON/HTML = API/页面地址：已知主机族改判对应取票方式，未知家族改判 pending_fix
    /// （不放行取票也不直喂内核，更不当死源拉黑）。
    /// </summary>
    private async Task ReclassifyByBehaviorAsync(SourceEntity source, string? contentType, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return;
        var ctLower = contentType.ToLowerInvariant();
        string kind;
        if (ctLower.Contains("mpegurl") || ctLower.Contains("video/") ||
            ctLower.Contains("mp2t") || ctLower.Contains("octet-stream"))
        {
            if (source.TicketKind == "direct")
                return; // 已按直连放行，无需改判
            kind = "direct"; // 流内容=直连实锤
        }
        else if (ctLower.Contains("json") || ctLower.Contains("html") ||
                 ctLower.Contains("xml"))
        {
            var byHost = TicketKindClassifier.Classify(source.Url);
            if (byHost != "direct")
                kind = byHost; // 已知主机族：改判对应取票方式
            else if (source.TicketKind == "pending_fix")
                return; // 已是待修，不动
            else
                kind = "pending_fix"; // 未知家族的 API/页面：待修，不直喂内核
        }
        else
        {
            return; // 其他内容类型不妄判，维持原归类
        }
        if (kind != source.TicketKind)
            await _sources.SetTicketKindAsync(source.SourceId, kind, ct);
    }

    private static void ApplyHeaders(HttpRequestMessage req, string headersJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(headersJson);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var value = p.Value.GetString();
                if (value is null)
                    continue;
                if (p.Name.Equals("Referer", StringComparison.OrdinalIgnoreCase))
                    req.Headers.Referrer = new Uri(value);
                else if (p.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    req.Headers.UserAgent.ParseAdd(value);
                else
                    req.Headers.TryAddWithoutValidation(p.Name, value);
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // 头配置损坏按无头处理，不阻塞探活
        }
    }

    private static bool IsSuccess(System.Net.HttpStatusCode code) =>
        (int)code is >= 200 and < 400;

    /// <summary>
    /// 质量分：近 N 次滑动窗口 = 成功率 60 分 + 速度分 40 分。
    /// 速度分（老板 2026-12-02 令「4项马上铺开设计落码真接线」）：窗口内有实测吞吐样本时
    /// 时延分与吞吐分各占一半（吞吐 0ms 起步、≥FullSpeedKbps 满分）；无样本维持原时延口径，
    /// 老库/未测速源评分不回退。
    /// </summary>
    public static double ComputeQualityScore(IReadOnlyList<SourceStatsEntity> recent)
    {
        if (recent.Count == 0)
            return 0;
        var successes = recent.Count(s => s.Success);
        var successRate = (double)successes / recent.Count;
        var latencies = recent.Where(s => s.Success && s.LatencyMs.HasValue)
            .Select(s => s.LatencyMs!.Value).ToList();
        var avgLatency = latencies.Count > 0 ? latencies.Average() : SlowLatencyMsDefault;
        var latencyScore = Math.Clamp(1 - avgLatency / 3000.0, 0, 1);
        var speeds = recent.Where(s => s.Success && s.SpeedKbps.HasValue)
            .Select(s => s.SpeedKbps!.Value).ToList();
        double speedScore;
        if (speeds.Count > 0)
        {
            var throughputScore = Math.Clamp(speeds.Average() / FullSpeedKbps, 0, 1);
            speedScore = 0.5 * latencyScore + 0.5 * throughputScore;
        }
        else
        {
            speedScore = latencyScore;
        }
        return Math.Clamp(successRate * 60 + speedScore * 40, 0, 100);
    }

    private const double SlowLatencyMsDefault = 3000;
    /// <summary>吞吐满分阈值（KB/s）：2.5MB/s 以上视为满速直播源。</summary>
    private const double FullSpeedKbps = 2500;

    /// <summary>慢源判定：最近 3 次全部成功且时延持续超阈 → slow 降权不拉黑。</summary>
    private static bool IsConsistentlySlow(IReadOnlyList<SourceStatsEntity> recent)
    {
        var last3 = recent.Take(3).ToList();
        return last3.Count == 3 && last3.All(s => s.Success && (s.LatencyMs ?? 0) > 3000);
    }

    private DateTimeOffset Now() => _clock.GetUtcNow();
    private string NowText() => Now().ToString("O");
}
