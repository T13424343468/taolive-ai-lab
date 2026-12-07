using System.Collections.Concurrent;

namespace TaoLive.Session.Standby;

/// <summary>
/// 共享段库（多源叠加加速定稿六条·条 6，老板 2026-12-03 拍板）：三备与蜂窝辅助拉到的分片按
/// 频道入库，主画面经共享水代理按段序取水——几路进水叠起来喂主画面。
/// 一期务实口径（方案书定稿）：同清单 URL 的段直接按 URL 命中；跨源按 PROGRAM-DATE-TIME
/// 尽力对齐（时间戳对不上的跳过，绝不硬凑）。总闸关=库不进不出，回单链路。
/// 直播口径：段是滚动的，过期账（超存活窗）即弃；字节顶到上限从最旧逐出。
/// </summary>
public sealed class SharedSegmentLibrary
{
    /// <summary>段存活窗（毫秒）：直播段滚出窗口即无喂水价值，读账时顺带清。</summary>
    public const long EntryTtlMs = 90_000;
    /// <summary>字节上限（出厂 48MB）：约两路热备 30 秒窗口的两倍余量，超限从最旧逐出。</summary>
    public const long MaxBytes = 48 * 1024 * 1024;

    private sealed record Entry(byte[] Data, long DurationMs, double? PdtStartSec, long DepositedAtMs);

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _segments = new(StringComparer.Ordinal);   // 段 URL → 账
    private readonly Dictionary<string, (double StartSec, long DurationMs)> _pdtMap = new(StringComparer.Ordinal); // 段 URL → 绝对时刻账（清单观察）
    private readonly TimeProvider _clock;
    private long _bytes;
    private long _depositedBytes;                                  // 用量可见（定稿条 3）：累计入库字节
    private long _servedBytes;                                     // 用量可见：库喂给主画面的累计字节
    private long _servedCount;                                     // 命中笔数（诊断读数）

    /// <summary>总闸（设置页「多源叠加加速」开关，即时生效）：关=不进不出，读账一律未命中。</summary>
    public static bool MasterEnabled { get; set; }

    /// <summary>累计入库字节（用量读数）。</summary>
    public long DepositedBytes => Interlocked.Read(ref _depositedBytes);
    /// <summary>库喂给主画面的累计字节（用量读数）。</summary>
    public long ServedBytes => Interlocked.Read(ref _servedBytes);
    /// <summary>库命中笔数（诊断读数）。</summary>
    public long ServedCount => Interlocked.Read(ref _servedCount);

    public SharedSegmentLibrary(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    /// <summary>进程级共享库（主画面取水、三备进水、蜂窝辅助进水同吃一本账）：段按 URL 记账
    /// 跨频道不串水（URL 全局唯一），过期账 90 秒自清。</summary>
    public static SharedSegmentLibrary Shared { get; } = new();

    /// <summary>入库（备道/蜂窝辅助抓到段即入）：总闸关或空账不进；超限从最旧逐出。</summary>
    public void Deposit(string url, byte[] data, long durationMs, double? pdtStartSec = null)
    {
        if (!MasterEnabled || data.Length == 0) return;
        var nowMs = _clock.GetTimestampMs();
        lock (_lock)
        {
            if (_segments.TryGetValue(url, out var old))
            {
                _bytes -= old.Data.Length;   // 同段重抓（直播头重叠）：覆盖旧账不重复计
                _bytes += data.Length;
                _segments[url] = new Entry(data, durationMs, pdtStartSec ?? old.PdtStartSec, nowMs);
            }
            else
            {
                _segments[url] = new Entry(data, durationMs, pdtStartSec, nowMs);
                _bytes += data.Length;
            }
            Interlocked.Add(ref _depositedBytes, data.Length);
            EvictLocked(nowMs);
        }
    }

    /// <summary>清单观察（共享水代理解析主清单时记 URL→绝对时刻账）：跨源对齐的取水依据。</summary>
    public void NotePdt(string url, double? pdtStartSec, long durationMs)
    {
        if (pdtStartSec is not { } pdt) return;
        lock (_lock) _pdtMap[url] = (pdt, durationMs);
    }

    /// <summary>按 URL 取水（同清单命中口径）：命中返回字节；总闸关/未命中/过期=未命中。</summary>
    public bool TryTake(string url, out byte[] data)
    {
        data = [];
        if (!MasterEnabled) return false;
        var nowMs = _clock.GetTimestampMs();
        lock (_lock)
        {
            if (!_segments.TryGetValue(url, out var e)) return false;
            if (nowMs - e.DepositedAtMs > EntryTtlMs) { DropLocked(url); return false; }
            data = e.Data;
            Interlocked.Add(ref _servedBytes, data.Length);
            Interlocked.Increment(ref _servedCount);
            return true;
        }
    }

    /// <summary>按绝对时刻取水（跨源对齐口径，方案书「尽力对齐」）：请求段 [start,start+dur) 与
    /// 库内段重叠过半才喂——对不上的跳过，绝不硬凑。命中返回字节与来源 URL。</summary>
    public bool TryTakeByPdt(double startSec, long durationMs, out byte[] data, out string? sourceUrl)
    {
        data = [];
        sourceUrl = null;
        if (!MasterEnabled || durationMs <= 0) return false;
        var nowMs = _clock.GetTimestampMs();
        lock (_lock)
        {
            string? best = null;
            double bestOverlap = 0;
            foreach (var (url, e) in _segments)
            {
                if (e.PdtStartSec is not { } pdt) continue;
                if (nowMs - e.DepositedAtMs > EntryTtlMs) continue;
                var endSec = pdt + e.DurationMs / 1000.0;
                var reqEnd = startSec + durationMs / 1000.0;
                var overlap = Math.Min(endSec, reqEnd) - Math.Max(pdt, startSec);
                if (overlap <= 0) continue;
                if (overlap * 2 < durationMs / 1000.0) continue;   // 重叠不过半：对不上，跳过
                if (overlap > bestOverlap) { bestOverlap = overlap; best = url; }
            }
            if (best is null) return false;
            var entry = _segments[best];
            if (nowMs - entry.DepositedAtMs > EntryTtlMs) { DropLocked(best); return false; }
            data = entry.Data;
            sourceUrl = best;
            Interlocked.Add(ref _servedBytes, data.Length);
            Interlocked.Increment(ref _servedCount);
            return true;
        }
    }

    /// <summary>查段绝对时刻账（共享水代理用：主清单段的 URL→PDT）。</summary>
    public bool TryGetPdt(string url, out double startSec, out long durationMs)
    {
        startSec = 0;
        durationMs = 0;
        lock (_lock)
        {
            if (!_pdtMap.TryGetValue(url, out var m)) return false;
            startSec = m.StartSec;
            durationMs = m.DurationMs;
            return true;
        }
    }

    /// <summary>清库（总闸关沿/换台沿）：账清零，回单链路一点不多拉。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _segments.Clear();
            _pdtMap.Clear();
            _bytes = 0;
        }
    }

    /// <summary>逐出（锁内）：字节超限从最旧逐出。</summary>
    private void EvictLocked(long nowMs)
    {
        while (_bytes > MaxBytes)
        {
            string? oldest = null;
            var oldestAt = long.MaxValue;
            foreach (var (url, e) in _segments)
                if (e.DepositedAtMs < oldestAt) { oldestAt = e.DepositedAtMs; oldest = url; }
            if (oldest is null) break;
            DropLocked(oldest);
        }
        // 过期账顺带清（直播段滚出窗口即无喂水价值）
        foreach (var url in _segments.Where(kv => nowMs - kv.Value.DepositedAtMs > EntryTtlMs).Select(kv => kv.Key).ToList())
            DropLocked(url);
    }

    private void DropLocked(string url)
    {
        if (!_segments.Remove(url, out var e)) return;
        _bytes -= e.Data.Length;
        _pdtMap.Remove(url);
    }
}
