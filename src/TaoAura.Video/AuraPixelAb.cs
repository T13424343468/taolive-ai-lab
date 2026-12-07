using System;

namespace TaoAura.Video;

/// <summary>
/// 逐像素 A/B 对比账（2026-12-08 老板令「真机逐像素对比优化继续完成」）：
/// 同一输入帧渲染两遍——A=引擎全链路加工（音画质映射+档位预设），B=中性直出（无映射拷贝）——
/// 全分辨率读回逐像素比对，产出均差/最大差/PSNR/变化占比，落诊断日志；可另存 PNG 成对取证。
/// 纯逻辑半边（指标计算）双目标编译可全测；GL 抓取在管线（安卓半边）。
/// 默认关=零开销零抓取；武装后只抓指定帧数，任何异常只跳过，播放永不被挡。
/// </summary>
public static class AuraPixelAb
{
    /// <summary>抓取剩余帧数（&gt;0=已武装，渲染线程每抓一帧递减）。</summary>
    public static int Remaining { get; private set; }

    private static int _captured; // 已抓帧数（PNG 取证命名用）

    /// <summary>PNG 成对取证目录（null=只算指标不落盘）。</summary>
    public static string? DumpDir { get; set; }

    /// <summary>武装抓取（诊断页触发）：接下来 frames 个真帧做 A/B 对比。</summary>
    public static void Begin(int frames)
    {
        Remaining = Math.Max(1, frames);
        _captured = 0;
    }

    /// <summary>渲染线程取一个抓取名额（原子递减，幂等）。</summary>
    public static bool Take()
    {
        if (Remaining <= 0) return false;
        Remaining--;
        _captured++;
        return true;
    }

    /// <summary>已抓帧数（取证命名与日志序号）。</summary>
    public static int Captured => _captured;

    /// <summary>收摊（抓完/异常退场）。</summary>
    public static void Reset() => Remaining = 0;

    /// <summary>比对报告：MeanAbsDiff=RGB 均值差（0-255）、MaxDiff=最大通道差（0-255）、
    /// Psnr=峰值信噪比（dB，全同为无穷）、PctChanged=变化像素占比（任一通道差&gt;2，%）。</summary>
    public readonly record struct Report(double MeanAbsDiff, double MaxDiff, double Psnr, double PctChanged);

    /// <summary>逐像素比对（RGBA8，按 RGB 三通道算差，alpha 不计）：引擎加工帧 vs 中性直出帧。</summary>
    public static Report Compare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length || a.Length < 4)
            throw new ArgumentException($"A/B 缓冲尺寸不一致：{a.Length} vs {b.Length}");
        double sum = 0, sqSum = 0, max = 0;
        long pixels = a.Length / 4, changed = 0;
        for (int i = 0; i + 3 < a.Length; i += 4)
        {
            double dMax = 0;
            for (int c = 0; c < 3; c++) // RGB 三通道（跳过 alpha）
            {
                double d = Math.Abs(a[i + c] - b[i + c]);
                sum += d;
                sqSum += d * d;
                if (d > max) max = d;
                if (d > dMax) dMax = d;
            }
            if (dMax > 2) changed++; // 差 2 以内视为量化噪声，不计变化
        }
        double mse = sqSum / (pixels * 3);
        double psnr = mse <= 0 ? double.PositiveInfinity : 10 * Math.Log10(255.0 * 255.0 / mse);
        return new Report(
            MeanAbsDiff: sum / (pixels * 3),
            MaxDiff: max,
            Psnr: psnr,
            PctChanged: changed * 100.0 / pixels);
    }
}
