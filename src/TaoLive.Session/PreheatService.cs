using TaoLive.Contracts;

namespace TaoLive.Session;

/// <summary>
/// 习惯预热（4.3）：常看分 Top N 为第一梯队，邻台只作次级候选。
/// 预热不抢播放：受播放优先资源闸约束，弱网/播放高峰自动暂停。
/// </summary>
public sealed class PreheatService : IPreheatService
{
    private readonly IWatchStatsService _watchStats;
    private readonly IResourceGate _gate;
    private readonly Func<IReadOnlyList<long>, CancellationToken, Task> _warmupAction;
    private readonly HashSet<long> _warmed = [];
    private readonly TaoLive.Services.OutboundScheduler? _scheduler;

    public PreheatService(IWatchStatsService watchStats, IResourceGate gate,
        Func<IReadOnlyList<long>, CancellationToken, Task> warmupAction,
        TaoLive.Services.OutboundScheduler? scheduler = null)
    {
        _watchStats = watchStats;
        _gate = gate;
        _warmupAction = warmupAction;
        _scheduler = scheduler;
    }

    /// <summary>常看 Top N 预热：空闲时段预建播放会话、预连接、预取首屏数据。
    /// 统一发令处（老板 2026-12-02 拍板）：预热进 Preheat 道排队，播放优先；台序与错峰原样保留。</summary>
    public async Task WarmupAsync(IReadOnlyList<long> channelIds, CancellationToken ct)
    {
        foreach (var id in channelIds)
        {
            if (ct.IsCancellationRequested || _warmed.Contains(id)) return;
            IDisposable lease;
            if (_scheduler is { } sched)
                lease = await sched.AcquireAsync(TaoLive.Services.OutboundScheduler.Lane.Preheat, ct).ConfigureAwait(false);
            else if (!_gate.TryAcquire("preheat", out var l)) return;   // 播放高峰让路（未装配发令处按旧闸走）
            else lease = l;
            using (lease)
            {
                await _warmupAction([id], ct).ConfigureAwait(false);
                _warmed.Add(id);
            }
        }
    }

    /// <summary>取常看 Top N 并预热（邻台次级候选由调用方补充）。</summary>
    public async Task WarmupTopHabitAsync(int topN, CancellationToken ct)
    {
        var ids = await _watchStats.GetTopHabitChannelsAsync(topN, ct).ConfigureAwait(false);
        await WarmupAsync(ids, ct).ConfigureAwait(false);
    }

    /// <summary>频道数据变更后失效预热缓存。</summary>
    public Task InvalidateAsync(long channelId, CancellationToken ct)
    {
        _warmed.Remove(channelId);
        return Task.CompletedTask;
    }
}
