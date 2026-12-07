using System;

namespace TaoAura.Video;

/// <summary>
/// AI 增强档位（AI增强内置方案 04，老板 2026-12-03 拍板）：S/A/B/C 四档，认芯片不认整机。
/// S=旗舰 GPU 超分全尺寸+插帧；A=中高端 GPU 超分 320+插帧；B=入门 GPU 只开插帧；C=AI 全关。
/// 初始值来自 2026-12-03 十六组合实测；运行结果由 AuraAiGovernor 回灌，越用越准。
/// </summary>
public enum AuraAiTier
{
    /// <summary>旗舰：GPU 超分全尺寸 + 插帧（一加 15T 级）。</summary>
    S,

    /// <summary>中高端：GPU 超分 320 档 + 插帧。</summary>
    A,

    /// <summary>入门 GPU：只开插帧，超分关（TCL 50V8G 的 Mali G52 MP2 级）。</summary>
    B,

    /// <summary>老盒子/弱 GPU/识别不出：AI 全关，只留流畅播放。</summary>
    C,
}

/// <summary>AI 档位策略（零微基准：启动只读系统信息，毫秒级零负载，三层识别定档）。</summary>
public static class AuraAiTierPolicy
{
    /// <summary>芯片查表（最准层）：实测/公开规格锚定的 SoC 型号 → 档位。命中即定档，不再看 GPU。</summary>
    private static readonly string[] TierSChips =
    {
        // 旗舰（2026-12-03 实测锚：一加 15T；同代旗舰按家族归档，新芯片回灌扩充）
        "8 Elite", "8 Gen 5", "8 Gen 4", "8 Gen 3", "8 Gen 2",
        "Dimensity 9400", "Dimensity 9300", "Dimensity 9200",
        "Tensor G4", "Tensor G5",
        "A18", "A17", // 苹果芯仅占位，安卓端实际命中靠前两组
    };

    private static readonly string[] TierAChips =
    {
        // 中高端
        "8 Gen 1", "7 Gen 3", "7 Gen 1", "Dimensity 8300", "Dimensity 8100", "Dimensity 8000",
    };

    private static readonly string[] TierBChips =
    {
        // 入门 GPU 代表（实测锚：TCL 50V8G = 魅丽珑 T1/四核 A55 + Mali G52 MP2）
        "Mali G52", "Mali G57", "Mali G68", "Adreno 610", "Adreno 619",
        "T1", "魅丽珑", "MT8168", "MT8", // MTK 入门盒/电视芯片族
    };

    /// <summary>启动判档三层识别：①芯片型号查表（最准）②GPU 渲染器串按家族归档 ③兜底按内存/核数落保守档。</summary>
    public static AuraAiTier Decide(string? socModel, string? gpuRenderer, long totalMemBytes, int cpuCores)
    {
        // ① 芯片查表：命中 S/A/B 任一即定档
        var bySoc = MatchList(socModel, TierSChips, AuraAiTier.S)
                 ?? MatchList(socModel, TierAChips, AuraAiTier.A)
                 ?? MatchList(socModel, TierBChips, AuraAiTier.B);
        if (bySoc is not null) return bySoc.Value;

        // ② GPU 家族归档：渲染器串可读时按家族落档（芯片名拿不全的机型靠这层）。
        // 真机串连字符与空格混用（「Mali-G52 MP2」「Mali G715」），先归一成空格再匹配。
        if (!string.IsNullOrWhiteSpace(gpuRenderer))
        {
            var g = gpuRenderer.Replace('-', ' ');
            // Adreno 7xx/8xx：先判高档（7xx 含 7 系全部，须在 6 系判断前）
            if (g.Contains("Adreno 7", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Adreno 8", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Adreno (TM) 7", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Adreno (TM) 8", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Mali G715", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Mali G615", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Immortalis", StringComparison.OrdinalIgnoreCase))
                return AuraAiTier.S;
            if (g.Contains("Adreno 6", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Adreno (TM) 6", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Mali G7", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Mali G6", StringComparison.OrdinalIgnoreCase))
                return AuraAiTier.A;
            if (g.Contains("Mali G5", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Mali G3", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Adreno 5", StringComparison.OrdinalIgnoreCase) ||
                g.Contains("Adreno (TM) 5", StringComparison.OrdinalIgnoreCase))
                return AuraAiTier.B;
        }

        // ③ 兜底保守档：内存/核数够 A 线才给 A，否则一律 C（宁可不开，不会错杀）
        if (totalMemBytes >= 8L * 1024 * 1024 * 1024 && cpuCores >= 8) return AuraAiTier.A;
        return AuraAiTier.C;
    }

    private static AuraAiTier? MatchList(string? value, string[] list, AuraAiTier tier)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        foreach (var key in list)
        {
            if (value.Contains(key, StringComparison.OrdinalIgnoreCase)) return tier;
        }
        return null;
    }
}
