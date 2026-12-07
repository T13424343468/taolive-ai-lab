using TaoAura.Video;
using TaoLive.Foundation;

namespace TaoLive.Tv;

/// <summary>
/// AI 版诊断账 partial（分树改造 2026-12-05，老板令「AI 版的东西只活在 AI 版树」）：
/// 诊断页 AI 能力账只在 AI 版分支编译；常规版分支无此文件，诊断页无此段。
/// </summary>
public partial class MainActivity
{
    /// <summary>AI 能力账（老板 12-04 令「AI 优化后的质量数据」，电视端同步手机）：箭头左=源，右=AI 后值；
    /// 内核未装载如实写「原样直出」，不冒充有提升。
    /// 12-04 审计风险一修法：判据用「近 3 秒真有产出」而非「内核装载」——装载但每帧失败时如实写回直出。
    /// 12-04 审计风险二修法：超分右值用内核回写实际输出尺寸，无产出回退源尺寸，不拿目标值冒充。</summary>
    partial void AppendStageAccount(ref string aiLine)
    {
        try
        {
            var enh = (AuraAiEnhancer?)TaoAura.Video.AuraVideoEngine.Current.FrameStage;
            if (enh is null || !enh.Active)
            {
                // 装载结论直读（2026-12-04 排查批，电视端同步手机）：失败原因不用翻日志，诊断页一眼见分晓
                aiLine = $"AI：内核未装载（{TaoLive.Tv.AuraWiring.LastAttachNote}）· 超分/插帧全关（画面原样直出，无 AI 后值）";
            }
            else if (!enh.SrProducing && !enh.FiProducing)
            {
                aiLine = "AI：内核已装载但近 3 秒无产出帧 · 画面原样直出（AI 每帧失败或预热中，如实显示不虚标）";
            }
            else
            {
                float? srcFps = (_processKernel as TaoLive.Kernel.Android.ExoPlayerKernel)?.SrcFrameRate;
                float srcF = srcFps ?? (_measuredFps > 0 ? _measuredFps : 0f);
                string srPart = enh.SrProducing
                    ? $"超分 {(enh.LastInW > 0 ? $"{enh.LastInW}x{enh.LastInH}" : (_videoW > 0 ? $"{_videoW}x{_videoH}" : "—"))}→{(enh.LastOutW > 0 ? $"{enh.LastOutW}x{enh.LastOutH}" : (_videoW > 0 ? $"{_videoW}x{_videoH}" : "—"))}（{enh.SrLevelText} 均 {enh.SrMeanMs:F1}ms/帧）"
                    : "超分关";
                string fiPart = enh.FiProducing
                    ? $"插帧 {(srcF > 0 ? $"{srcF:F0}" : "—")}→{TaoAura.Video.AuraVideoEngine.DisplayRefresh:F0} 帧（均耗 {enh.FiMeanMs:F1}ms）"
                    : "插帧关";
                aiLine = $"AI：档 {enh.Tier} · {srPart} · {fiPart}\n{AuraAiProfile.Snapshot}";
            }
        }
        catch (Exception ex) { aiLine = "AI：账读取失败 " + ex.Message; }
    }
}
