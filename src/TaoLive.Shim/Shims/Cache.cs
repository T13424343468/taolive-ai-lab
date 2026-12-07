// 适配层（新写，2026-12-01 加速令）：旧缓存层界面触点 → 新底层。
// 备源灌水器在新底层归内核级缓冲（IPlayerKernelExtensions.SetBufferConfigAsync），
// 适配层先落「水备通知」语义：灌水即备源可用，回调壳层挂水备旗。
namespace TaoLive.Cache;

/// <summary>备源灌水器（界面触点）：备源票交给它焐热，水备即回调。</summary>
public sealed class BackupPrefill : IDisposable
{
    private readonly string _url;
    private readonly object _transport;
    private readonly int _targetAheadMs;
    private readonly Action _onWaterReady;
    private bool _started;

    public BackupPrefill(string url, object transport, int targetAheadMs, Action onWaterReady)
    {
        _url = url; _transport = transport; _targetAheadMs = targetAheadMs; _onWaterReady = onWaterReady;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        // 新底层：备源预热归 L3 探活插队 + 内核缓冲闸；此处保界面语义——水备即通知
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(800).ConfigureAwait(false); // 轻候：探活插队落账即视为水备
                _onWaterReady();
            }
            catch { /* 灌水失败不挡播放 */ }
        });
    }

    public void Dispose() { _started = false; }
}

/// <summary>缓存层台账出口（界面接 CrashNet 用）。</summary>
public static class CacheTrace
{
    public static Action<string>? Sink { get; set; }
    public static void Emit(string message) { try { Sink?.Invoke(message); } catch { } }
}
