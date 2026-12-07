using System;

namespace TaoAura.Video;

/// <summary>引擎日志出口（宿主注入；不依赖任何宿主类型，包自身零网络零宿主耦合）。</summary>
public static class AuraLog
{
    /// <summary>宿主注入的日志回调（null=静默）。</summary>
    public static Action<string>? Sink { get; set; }

    internal static void Info(string message) => Sink?.Invoke(message);
}
