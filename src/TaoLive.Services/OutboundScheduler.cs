using TaoLive.Contracts;

namespace TaoLive.Services;

/// <summary>
/// 统一发令处（老板 2026-12-02 拍板）：后台网络请求收归四条优先车道——
/// 后台取票 &gt; 探活 &gt; 预热 &gt; 订阅；全局并发 1（后台活串行，互相不踩）。
/// 播放不入队：换源/升档/切台等播放链路请求随要随插，后台无条件避让——
/// 播放活跃且水位低于中线（ResourceGate.PlaybackHealthy 口径）或弱网时，四道全部挂起等待。
/// 车道内顺序各自保留：取票冷却账、探活库队列+同源间隔、预热台序错峰、订阅指数退避
/// 均在各自调用方，本处只管「什么时候轮到谁」。
/// 饥饿防护：低道等待超阈值提升到最高后台道参与竞争（阈值端壳旋钮可调）。
/// </summary>
public sealed class OutboundScheduler
{
    /// <summary>后台车道优先级：值越小越优先。</summary>
    public enum Lane
    {
        /// <summary>后台取票（预热焐票等；播放链路取票直通不经此）。</summary>
        Ticket = 0,
        /// <summary>探活。</summary>
        Probe = 1,
        /// <summary>预热/预取。</summary>
        Preheat = 2,
        /// <summary>订阅同步。</summary>
        Feed = 3,
    }

    private readonly IResourceGate _gate;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _slot = new(1, 1);

    /// <summary>各车道当前等待者数（严格优先级判据：高道有人排队，低道让位）。</summary>
    private readonly int[] _waiting = new int[4];

    /// <summary>饥饿提升阈值（毫秒）：探活道与预热/订阅道分开可调（端壳旋钮下发）。</summary>
    public int StarveProbeMs { get; set; } = 60_000;
    public int StarvePreheatMs { get; set; } = 120_000;

    public OutboundScheduler(IResourceGate gate, TimeProvider? clock = null)
    {
        _gate = gate;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>过闸取号：拿到槽才算轮到。播放避让与严格优先级在等待循环内逐拍重判，
    /// 播放一来高道立即插队（后台让路），播放一停后台按道序续跑。</summary>
    public async Task<IDisposable> AcquireAsync(Lane lane, CancellationToken ct)
    {
        int laneIdx = (int)lane;
        long enteredMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        Interlocked.Increment(ref _waiting[laneIdx]);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // 播放避让（无条件）：播放中水位不健康或弱网，后台全道挂起——播放链路请求直通不受此限
                if (_gate.IsWeakNetwork || !_gate.PlaybackHealthy)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    continue;
                }
                // 饥饿提升：等待超阈值的低道请求按最高后台道参与竞争（防高道常满饿死低道）
                bool promoted = WaitedMs(enteredMs) >= StarveThresholdOf(lane);
                // 严格优先级：未被提升时，更高优先级车道有等待者则让位
                if (!promoted)
                {
                    bool higherWaiting = false;
                    for (int i = 0; i < laneIdx; i++)
                        if (Volatile.Read(ref _waiting[i]) > 0) { higherWaiting = true; break; }
                    if (higherWaiting)
                    {
                        await Task.Delay(200, ct).ConfigureAwait(false);
                        continue;
                    }
                }
                // 抢全局槽（并发 1）：抢不到稍候重试（持有者多为探活单请求，毫秒级让出）
                if (await _slot.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
                    return new Lease(_slot);
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // 等待者计数只计排队者：拿到槽即摘名（在跑占槽本身已挡住低道抢槽）
            Interlocked.Decrement(ref _waiting[laneIdx]);
        }
    }

    private long WaitedMs(long enteredMs) => _clock.GetUtcNow().ToUnixTimeMilliseconds() - enteredMs;

    private int StarveThresholdOf(Lane lane) => lane switch
    {
        Lane.Probe => StarveProbeMs,
        _ => StarvePreheatMs,
    };

    private sealed class Lease(SemaphoreSlim slot) : IDisposable
    {
        private SemaphoreSlim? _slot = slot;
        public void Dispose() => Interlocked.Exchange(ref _slot, null)?.Release();
    }
}
