using System;
using System.Globalization;

namespace TaoAura.Video;

/// <summary>
/// 设备能力 AI 实测账（老板 2026-12-04 令「落设备能力表、可更新、用的越久越准」）：
/// 按 SoC 记录真机实测推理账——超分/插帧每百万像素毫秒（ms/MP），指数移动平均更新，
/// 判档时读账修正起步档（实测能吃全尺寸的机器直接 S 起步，不再被查表档连坐）。
/// 纯逻辑无安卓依赖：存取走宿主注入委托（端壳接偏好落盘），控制台可全测。
/// 账本格式（紧凑键值，不走反射序列化）：v1;srMsPerMp;fiMsPerMp;srSamples;fiSamples;updatedTicks
/// </summary>
public static class AuraAiProfile
{
    /// <summary>EMA 更新系数：新账权重（0.25=近 4 轮账半衰，越用越准但不被单次抖动带偏）。</summary>
    public const double EmaAlpha = 0.25;

    /// <summary>账本生效门槛：样本数达到才参与判档修正（防冷启动单帧账误判）。</summary>
    public const long MinSamplesForTier = 600;

    private static double _srMsPerMp;   // 超分实测 ms/MP（0=无账）
    private static double _fiMsPerMp;   // 插帧实测 ms/MP（0=无账）
    private static long _srSamples;
    private static long _fiSamples;
    private static long _updatedTicks;
    private static bool _loaded;

    private static Func<string?>? _load;
    private static Action<string>? _save;

    /// <summary>宿主接线存取（端壳 Attach 时调一次；load 返回 null=无历史账）。</summary>
    public static void Wire(Func<string?> load, Action<string> save)
    {
        _load = load;
        _save = save;
    }

    /// <summary>启动装载（宿主存取接线后调；无账不报错，首跑从零积累）。</summary>
    public static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var raw = _load?.Invoke();
            if (string.IsNullOrWhiteSpace(raw)) return;
            var parts = raw.Split(';');
            if (parts.Length < 6 || parts[0] != "v1") return;
            _srMsPerMp = double.Parse(parts[1], CultureInfo.InvariantCulture);
            _fiMsPerMp = double.Parse(parts[2], CultureInfo.InvariantCulture);
            _srSamples = long.Parse(parts[3], CultureInfo.InvariantCulture);
            _fiSamples = long.Parse(parts[4], CultureInfo.InvariantCulture);
            _updatedTicks = long.Parse(parts[5], CultureInfo.InvariantCulture);
        }
        catch { /* 账本损坏从零积累，不挡启动 */ }
    }

    /// <summary>实测账回灌（AI 站每满一批帧调一次）：EMA 更新并落盘。inW×inH=超分输入像素。</summary>
    public static void Report(double srMeanMs, double fiMeanMs, int inW, int inH)
    {
        try
        {
            double mp = inW / 1000.0 * (inH / 1000.0);
            if (mp <= 0) return;
            if (srMeanMs > 0)
            {
                var v = srMeanMs / mp;
                _srMsPerMp = _srSamples > 0 ? _srMsPerMp * (1 - EmaAlpha) + v * EmaAlpha : v;
                _srSamples++;
            }
            if (fiMeanMs > 0)
            {
                var v = fiMeanMs / mp;
                _fiMsPerMp = _fiSamples > 0 ? _fiMsPerMp * (1 - EmaAlpha) + v * EmaAlpha : v;
                _fiSamples++;
            }
            _updatedTicks = DateTime.UtcNow.Ticks;
            _save?.Invoke(Serialize());
        }
        catch { /* 落盘失败不挡播放，下次再记 */ }
    }

    /// <summary>判档修正（AuraAiEnhancer.Initialize 调）：账本样本够时按实测能力推荐起步档。
    /// 口径：预算内吃得下 1080P 输入（≥2.07MP）→ S；吃得下 720P（≥0.92MP）→ 不低于 A；否则交原判档。</summary>
    public static AuraAiTier? RecommendTier(long budgetMs)
    {
        if (_srSamples < MinSamplesForTier || _srMsPerMp <= 0) return null;
        double affordableMp = budgetMs / _srMsPerMp;
        if (affordableMp >= 2.07) return AuraAiTier.S;
        if (affordableMp >= 0.92) return AuraAiTier.A;
        return null; // 实测连 720P 都吃不下：不强行升档，交给查表档与运行时调速器
    }

    /// <summary>诊断读数（运行统计页直读）：无账如实写「积累中」。</summary>
    public static string Snapshot =>
        _srSamples == 0 && _fiSamples == 0
            ? "能力表 AI 账：积累中（首跑无历史账）"
            : $"能力表 AI 账：超分 {(_srMsPerMp > 0 ? $"{_srMsPerMp:F1}ms/MP" : "—")}（{_srSamples}批）" +
              $" · 插帧 {(_fiMsPerMp > 0 ? $"{_fiMsPerMp:F1}ms/MP" : "—")}（{_fiSamples}批）" +
              $" · 更新 {(_updatedTicks > 0 ? new DateTime(_updatedTicks, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm") : "—")}";

    /// <summary>实测能吃下的最大输入百万像素（预算口径；0=无账）。</summary>
    public static double AffordableMp(long budgetMs) => _srMsPerMp > 0 ? budgetMs / _srMsPerMp : 0;

    /// <summary>超分实测样本累计批数（能力表 AI 账；0=首跑无历史账）。</summary>
    public static long SrSamples => _srSamples;
    /// <summary>插帧实测样本累计批数（能力表 AI 账；0=首跑无历史账）。</summary>
    public static long FiSamples => _fiSamples;

    private static string Serialize() =>
        string.Create(CultureInfo.InvariantCulture,
            $"v1;{_srMsPerMp};{_fiMsPerMp};{_srSamples};{_fiSamples};{_updatedTicks}");
}
