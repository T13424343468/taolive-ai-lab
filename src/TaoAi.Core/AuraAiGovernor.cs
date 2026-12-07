using System;
using System.Threading;

namespace TaoAura.Video;

/// <summary>
/// AI 运行时无感升降档状态机（AI增强内置方案 05）：盯真实帧耗时，超预算降档（全尺寸→NPU 2x→320→关），
/// 余量恢复升档，结果回灌档位表。纯逻辑无安卓依赖，控制台可模拟（全测口径）。
/// 预算口径：均值×2 留余量（应对超分 111% 抖动，2026-12-03 实测）。
/// </summary>
public sealed class AuraAiGovernor
{
    /// <summary>当前运行档（在初始档基础上升降；C 档永不出场）。</summary>
    public enum RunLevel
    {
        /// <summary>全尺寸超分 + 插帧。</summary>
        Full,

        /// <summary>NPU 2x 超分（第二档，老板 2026-12-05 令「2x 档=换装 SPAN 2x 上下文」）+ 插帧；
        /// NPU 不在班时内核侧自动落回 Sd320 行为。</summary>
        Npu2x,

        /// <summary>320 档超分 + 插帧（降档中间站）。</summary>
        Sd320,

        /// <summary>AI 关（站关，帧直通引擎）。</summary>
        Off,
    }

    private readonly long _budgetMs;
    private readonly int _window;
    private readonly double[] _samples;
    private int _sampleCount;
    private int _sampleHead;

    private RunLevel _level = RunLevel.Full;
    private int _overStreak;   // 连续超预算账
    private int _okStreak;     // 连续达标账

    /// <summary>降档触发线：连续超预算次数（均值×2 余量下仍超，才是真超）。</summary>
    public const int OverStreakToDowngrade = 30;

    /// <summary>升档触发线：连续达标次数（防抖动来回横跳）。</summary>
    public const int OkStreakToUpgrade = 300;

    /// <summary>当前运行档。</summary>
    public RunLevel Level => _level;

    /// <summary>最近窗口均值毫秒（诊断读数）。</summary>
    public double MeanMs { get; private set; }

    /// <param name="budgetMs">单帧预算毫秒（如 30fps=33ms；插帧档按引擎喂入口径）。</param>
    /// <param name="window">滑动窗口样本数（默认 60 帧 ≈ 2 秒）。</param>
    public AuraAiGovernor(long budgetMs, int window = 60)
    {
        _budgetMs = Math.Max(1, budgetMs);
        _window = Math.Max(8, window);
        _samples = new double[_window];
    }

    /// <summary>每帧喂一次真实耗时；返回本次是否发生档位变化（宿主据此切换内核口径）。</summary>
    public bool RecordFrame(double costMs)
    {
        _samples[_sampleHead] = costMs;
        _sampleHead = (_sampleHead + 1) % _window;
        if (_sampleCount < _window) _sampleCount++;

        // 窗口均值（不满窗按已有样本算，冷启动期也能盯）
        double sum = 0;
        for (int i = 0; i < _sampleCount; i++) sum += _samples[i];
        MeanMs = sum / _sampleCount;

        // 预算口径：均值×2 留余量——均值本身超预算才算真超（单帧抖动不触发）
        bool over = MeanMs > _budgetMs * 2;
        // 爆帧快降（2026-12-05 真机实锤：单帧十几秒的机器，30 帧连超账=几分钟黑屏才降档）：
        // 单帧超预算 20 倍即视作真超，立即降一档——降档成本从分钟级压到单帧级。
        // 20 倍线避开正常抖动区间（单帧 500ms@33ms 预算=15 倍仍算抖动），真机全尺寸切块 10-20s=数百倍必触发。
        if (costMs > _budgetMs * 20)
        {
            _okStreak = 0;
            _overStreak = 0;
            if (_level != RunLevel.Off) return Downgrade();
            return false;
        }
        if (over)
        {
            _okStreak = 0;
            if (_level != RunLevel.Off && ++_overStreak >= OverStreakToDowngrade)
            {
                _overStreak = 0;
                return Downgrade();
            }
            return false;
        }

        _overStreak = 0;
        if (_level != RunLevel.Full && ++_okStreak >= OkStreakToUpgrade)
        {
            _okStreak = 0;
            return Upgrade();
        }
        return false;
    }

    /// <summary>测试辅助：直接置连续达标账（模拟长时间稳定运行）。</summary>
    public void SeedOkStreak(int count) => _okStreak = Math.Max(0, count);

    /// <summary>降一档：Full→Npu2x→Sd320→Off；已在 Off 原地不动。返回是否变化。</summary>
    public bool Downgrade()
    {
        if (_level == RunLevel.Full) { _level = RunLevel.Npu2x; return true; }
        if (_level == RunLevel.Npu2x) { _level = RunLevel.Sd320; return true; }
        if (_level == RunLevel.Sd320) { _level = RunLevel.Off; return true; }
        return false;
    }

    /// <summary>升一档：Off→Sd320→Npu2x→Full；已在 Full 原地不动。返回是否变化。</summary>
    public bool Upgrade()
    {
        if (_level == RunLevel.Off) { _level = RunLevel.Sd320; return true; }
        if (_level == RunLevel.Sd320) { _level = RunLevel.Npu2x; return true; }
        if (_level == RunLevel.Npu2x) { _level = RunLevel.Full; return true; }
        return false;
    }
}
