using System;
using System.Collections.Generic;

namespace TaoLive.Contracts;

/// <summary>
/// 前后台运行档（老板 2026-12-06 04:2x 令「后台运行档频率」）：App 退后台/回前台零重启切档。
/// - 前台档=现行口径不变；后台档（App 退后台、无播放避让）更紧凑：探活复探 5min→2.5min、
///   抖动 30s→15s、失败退避起步 5min→2.5min（封顶 24h 不动）、取票冷却基础 120s→60s、
///   预热错峰 90s→45s、发令处后台总并发 3（前台 1）。
/// - 订阅退避以天计不压半（老板 04:3x 令「以天记的就不必了」）。
/// - 端壳生命周期（OnPause/OnResume）调 SetBackground；各处 Subscribe 即落当前档，
///   档位变化沿回调通知，改一档旋钮随前后台切换零重启。
/// </summary>
public static class RunProfile
{
    private static volatile bool _background;

    /// <summary>当前是否后台档（true=后台档；false=前台档，出厂口径）。</summary>
    public static bool IsBackground => _background;

    private static readonly object _lock = new();
    private static readonly List<Action<bool>> _subscribers = new();

    /// <summary>档位变化通知（订阅者之外的旁路监听；无订阅者零开销）。</summary>
    public static event Action<bool>? Changed;

    /// <summary>订阅档位变化：订阅即用当前档回调一次（装配晚于切档也不漏档）。</summary>
    public static void Subscribe(Action<bool> callback)
    {
        if (callback is null) return;
        lock (_lock) _subscribers.Add(callback);
        callback(_background);   // 订阅即落当前档
    }

    /// <summary>切档（去重沿：同档重复调用零动作）：遍历回调逐个通知，单回调异常不拖垮其余。</summary>
    public static void SetBackground(bool background)
    {
        if (_background == background) return;
        _background = background;
        Action<bool>[] snapshot;
        lock (_lock) snapshot = _subscribers.ToArray();
        foreach (var cb in snapshot)
        {
            try { cb(background); }
            catch { /* 单订阅者异常不拖垮切档 */ }
        }
        try { Changed?.Invoke(background); } catch { /* 通知失败不拖垮切档 */ }
    }
}
