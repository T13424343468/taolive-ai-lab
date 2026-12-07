using TaoLive.Contracts;

namespace TaoLive.Services;

/// <summary>
/// 统一发令处（老板 2026-12-02 拍板；2026-12-06 令并发量+道序+后台档落码）：
/// 后台网络请求收归四条优先车道——后台取票 &gt; 预取 &gt; 探活 &gt; 订阅（道序调整令：预取提到探活前）。
/// 并发量定稿（老板 04:4x 令「同意」）：前台档总并发闸 1（后台活串行，互相不踩）；
/// 后台档总并发闸 3，道内上限取票 3、预取 1、探活 2、订阅 1；道内同服务器排队、跨服务器并发
/// （同源锁按 origin 主机排队，与取票并发化同口径）。
/// 播放不入队：换源/升档/切台等播放链路请求随要随插，后台无条件避让——
/// 播放活跃且水位低于中线（ResourceGate.PlaybackHealthy 口径）或弱网时，四道全部挂起等待。
/// 车道内顺序各自保留：取票冷却账、探活库队列+同源间隔、预热台序错峰、订阅指数退避
/// 均在各自调用方，本处只管「什么时候轮到谁」。
/// 饥饿防护：低道等待超阈值提升到最高后台道参与竞争（阈值端壳旋钮可调）。
/// 后台档切换（RunProfile.SetBackground）：重建闸组，旧闸不 Dispose 只替换——在途租约照旧
/// 释放旧闸，不炸 ObjectDisposedException；新请求按新档走。
/// </summary>
public sealed class OutboundScheduler
{
    /// <summary>后台车道优先级：值越小越优先（道序调整令 2026-12-06：预取提到探活前）。</summary>
    public enum Lane
    {
        /// <summary>后台取票（预热焐票等；播放链路取票直通不经此）。</summary>
        Ticket = 0,
        /// <summary>预热/预取。</summary>
        Preheat = 1,
        /// <summary>探活。</summary>
        Probe = 2,
        /// <summary>订阅同步。</summary>
        Feed = 3,
    }

    private readonly IResourceGate _gate;
    private readonly TimeProvider _clock;

    /// <summary>各车道当前等待者数（严格优先级判据：高道有人排队，低道让位）。</summary>
    private readonly int[] _waiting = new int[4];

    /// <summary>饥饿提升阈值（毫秒）：探活道与预热/订阅道分开可调（端壳旋钮下发）。
    /// 道序调整令对调：预取道 60 秒、探活道 120 秒。</summary>
    public int StarveProbeMs { get; set; } = 120_000;
    public int StarvePreheatMs { get; set; } = 60_000;

    /// <summary>闸组（前台/后台两档）：总闸+道内闸。切档整体替换，旧闸不 Dispose（在途租约照旧释放）。</summary>
    private sealed record GateSet(SemaphoreSlim Global, SemaphoreSlim[] Lane);

    private GateSet _gates = CreateGates(false);

    /// <summary>同源锁（并发量定稿：道内同服务器排队、跨服务器并发）：origin 主机 → 信号量(1,1)。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _originLocks = new(StringComparer.Ordinal);

    public OutboundScheduler(IResourceGate gate, TimeProvider? clock = null)
    {
        _gate = gate;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>闸组出厂：前台档总闸 1 道内全 1；后台档总闸 3、道内取票 3/预取 1/探活 2/订阅 1。</summary>
    private static GateSet CreateGates(bool background)
    {
        if (!background)
        {
            return new GateSet(new SemaphoreSlim(1, 1),
            [
                new SemaphoreSlim(1, 1),   // Ticket
                new SemaphoreSlim(1, 1),   // Preheat
                new SemaphoreSlim(1, 1),   // Probe
                new SemaphoreSlim(1, 1),   // Feed
            ]);
        }
        return new GateSet(new SemaphoreSlim(3, 3),
        [
            new SemaphoreSlim(3, 3),   // Ticket（后台档道内上限 3）
            new SemaphoreSlim(1, 1),   // Preheat
            new SemaphoreSlim(2, 2),   // Probe（后台档道内上限 2）
            new SemaphoreSlim(1, 1),   // Feed
        ]);
    }

    /// <summary>后台档切换（RunProfile 装配口调用）：重建闸组。旧闸不 Dispose 只替换——
    /// 在途租约持有旧闸引用照旧 Release，不炸 ObjectDisposedException；新请求按新档走。</summary>
    public void SetBackground(bool background)
        => Volatile.Write(ref _gates, CreateGates(background));

    /// <summary>过闸取号：拿到槽才算轮到。播放避让与严格优先级在等待循环内逐拍重判，
    /// 播放一来高道立即插队（后台让路），播放一停后台按道序续跑。
    /// 并发量定稿（老板 04:4x 令）：获取顺序 道内闸 → 同源锁 → 总闸（锁序固定防死锁）；
    /// originKey 非空时同 origin 请求排队、跨 origin 并发（与取票并发化同口径）。
    /// 可选参数缺省 null：既有调用零改动兼容（不设同源锁）。</summary>
    public async Task<IDisposable> AcquireAsync(Lane lane, CancellationToken ct, string? originKey = null)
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
                var gates = Volatile.Read(ref _gates);
                // 道内闸（并发量定稿：后台档道内上限 取票3/预取1/探活2/订阅1）
                if (!await gates.Lane[laneIdx].WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }
                // 同源锁（道内同服务器排队、跨服务器并发）：拿不到同源锁放回道内闸稍候重试
                SemaphoreSlim? originLock = originKey is null ? null : _originLocks.GetOrAdd(originKey, _ => new SemaphoreSlim(1, 1));
                if (originLock is not null && !await originLock.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
                {
                    gates.Lane[laneIdx].Release();
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }
                // 总闸（前台 1/后台 3）：拿不到放回同源锁与道内闸稍候重试
                if (!await gates.Global.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
                {
                    originLock?.Release();
                    gates.Lane[laneIdx].Release();
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }
                return new Lease(gates.Global, originLock, gates.Lane[laneIdx]);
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

    /// <summary>租约：释放顺序 总闸 → 同源锁 → 道内闸（获取逆序，防锁序倒挂）；幂等（重复释放只放一次）。</summary>
    private sealed class Lease(SemaphoreSlim global, SemaphoreSlim? originLock, SemaphoreSlim lane) : IDisposable
    {
        private SemaphoreSlim? _global = global;
        private SemaphoreSlim? _origin = originLock;
        private SemaphoreSlim? _lane = lane;
        public void Dispose()
        {
            Interlocked.Exchange(ref _global, null)?.Release();
            Interlocked.Exchange(ref _origin, null)?.Release();
            Interlocked.Exchange(ref _lane, null)?.Release();
        }
    }
}
