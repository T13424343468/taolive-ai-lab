// 适配层（新写，2026-12-01 加速令）：旧调度器界面触点 → 新底层。
// 调度语义（档位升序、同档最久未跑优先、轮次串行、幂等登记、OneShot 退役、TriggerNow 插队）
// 按vc183 口径重写，执行口子由壳层注入（直调，不再包车道）。
namespace TaoLive.Scheduler;

public sealed class BackgroundScheduler
{
    public enum ScheduleTier { Rescue = 0, Standard = 1, Scout = 2 }

    public sealed class Job
    {
        public required string Name { get; init; }
        public required TimeSpan Interval { get; init; }
        public ScheduleTier Tier { get; init; } = ScheduleTier.Standard;
        public required Func<CancellationToken, Task> Work { get; init; }
        public bool OneShot { get; init; }
    }

    private sealed class RunSlot
    {
        public required Job Job;
        public long? LastRunMs;
        public bool Done;   // OneShot 跑完置位
        public bool Triggered;
    }

    private readonly Func<ScheduleTier, Func<CancellationToken, Task>, CancellationToken, Task> _executor;
    private readonly Func<long> _nowMs;
    private readonly int _pollMs;
    private readonly object _lock = new();
    private readonly Dictionary<string, RunSlot> _jobs = new(StringComparer.Ordinal);

    public BackgroundScheduler(
        Func<ScheduleTier, Func<CancellationToken, Task>, CancellationToken, Task> executor,
        Func<long>? nowMs = null,
        int pollMs = 500)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _nowMs = nowMs ?? (static () => Environment.TickCount64);
        _pollMs = Math.Max(1, pollMs);
    }

    /// <summary>登记（幂等）：同名不重复登记；重复登记沿用旧账本仅换工作委托；OneShot 重新登记=重新武装。</summary>
    public void Register(Job job)
    {
        if (job is null) return;
        lock (_lock)
        {
            if (_jobs.TryGetValue(job.Name, out var slot))
            {
                slot.Job = job;
                if (slot.Done && job.OneShot) { slot.Done = false; slot.LastRunMs = null; }
            }
            else
            {
                _jobs[job.Name] = new RunSlot { Job = job };
            }
        }
    }

    /// <summary>插队：下轮立即跑（幂等，重复触发只记一次）。</summary>
    public void TriggerNow(string name)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(name, out var slot)) slot.Triggered = true;
        }
    }

    public void Unregister(string name)
    {
        lock (_lock) { _jobs.Remove(name); }
    }

    public int RegisteredCount { get { lock (_lock) { return _jobs.Count; } } }

    /// <summary>常驻轮：档位升序、同档最久未跑优先、轮次串行；TriggerNow 插队当轮先跑。</summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            RunSlot? pick = null;
            lock (_lock)
            {
                var now = _nowMs();
                pick = _jobs.Values
                    .Where(s => !s.Done || !s.Job.OneShot)
                    .Where(s => s.Triggered || s.LastRunMs is null || now - s.LastRunMs >= s.Job.Interval.TotalMilliseconds)
                    .OrderBy(s => s.Triggered ? -1 : (int)s.Job.Tier)
                    .ThenBy(s => s.LastRunMs ?? 0)
                    .FirstOrDefault();
                if (pick is not null)
                {
                    pick.Triggered = false;
                    pick.LastRunMs = now;
                    if (pick.Job.OneShot) pick.Done = true;
                }
            }
            if (pick is null)
            {
                try { await Task.Delay(_pollMs, ct).ConfigureAwait(false); } catch { }
                continue;
            }
            try
            {
                await _executor(pick.Job.Tier, pick.Job.Work, ct).ConfigureAwait(false);
            }
            catch { /* 单活失败不拖垮整轮 */ }
        }
    }
}
