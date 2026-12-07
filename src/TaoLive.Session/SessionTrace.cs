namespace TaoLive.Session;

/// <summary>会话层追踪出口（层向归位 2026-12-03：原误置 Shim 程序集，会话层自身空吞异常补落账需要它）。
/// 端壳接线 Sink → CrashNet；未接线时 Emit 静默（logcat 仍可见经端壳 Record 的镜像）。</summary>
public static class SessionTrace
{
    public static Action<string>? Sink { get; set; }
    public static void Emit(string message) { try { Sink?.Invoke(message); } catch { } }
}
