using TaoAura.Video;
using TaoLive.Contracts;

namespace TaoLive.Win;

/// <summary>
/// Win 端引擎装配点（常规版树：共享底层零 AI 概念，老板 2026-12-05 令「常规版就是常规版 任何Ai版的东西都没有」）：
/// TaoAura.Video 音画质引擎接 Win 版播放链路的壳层侧装配点，对齐手机/电视端 AuraWiring 口径——
/// 开关默认开（老板 2026-12-04 00:54 令「所有端所有版本功能开关全部默认开」）。
/// 帧管线=解码→音画质引擎收尾→上屏；引擎任何异常只跳过对应站，帧照常走完管线，播放永不被挡。
/// AI 版树的帧加工站（IAuraFrameStage 装配）不在本树：FrameStage 恒空=帧直出引擎，功能口径即常规版。
/// </summary>
public static class AuraWiring
{
    /// <summary>偏好键：音画质增强开关（默认开；老板 2026-12-04 00:54 令「所有端所有版本功能开关全部默认开」）。
    /// 键名与手机/电视端一致（aura_enabled），三端同口径。</summary>
    public const string PrefKey = "aura_enabled";

    /// <summary>引擎是否启用（壳层偏好读数）。</summary>
    public static bool Enabled { get; private set; }

    /// <summary>启动装配（端壳服务图建立后调一次）：读偏好（默认开）、接引擎日志出口。
    /// 读档走设置库异步口（R1 口径：不挡启动首帧）；任何异常只落日志不挡启动——播放稳定性红线。</summary>
    public static async Task AttachAsync(IUserSettingsService settings)
    {
        try
        {
            // 引擎日志出口接会话层（TaoAura 零宿主耦合，宿主注入；只挂一次防串账）
            AuraLog.Sink ??= message => TaoLive.Session.SessionTrace.Sink?.Invoke(message);
            var v = await settings.GetSettingAsync(PrefKey, CancellationToken.None).ConfigureAwait(false);
            Enabled = v != "0"; // 默认开（未存档=开；显式关过才关）
            TaoLive.Session.SessionTrace.Sink?.Invoke(
                $"[Aura] Win 引擎装配完成（音画质增强={(Enabled ? "开" : "关")}）");
        }
        catch (System.Exception ex)
        {
            Enabled = false;
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] Win 引擎装配失败回直出：{ex.Message}");
        }
    }

    /// <summary>开关切换（设置页调）：开关即时生效，持久化即发即忘（不等落盘，对齐 Win 端开关口径）；异常只落日志。</summary>
    public static void SetEnabled(IUserSettingsService? settings, bool value)
    {
        Enabled = value;
        if (settings is not null) _ = PersistAsync(settings, value);
        TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 音画质增强开关 → {(value ? "开" : "关")}");
    }

    /// <summary>持久化落盘（即发即忘的收尾：异常只落日志不外抛，防未观察任务异常）。</summary>
    private static async Task PersistAsync(IUserSettingsService settings, bool value)
    {
        try
        {
            await settings.SetSettingAsync(PrefKey, value ? "1" : "0", CancellationToken.None).ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 开关持久化异常：{ex.Message}");
        }
    }
}
