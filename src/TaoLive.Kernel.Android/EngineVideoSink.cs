using Android.Views;

namespace TaoLive.Kernel.Android;

/// <summary>
/// 引擎视频挂点适配口（AI 版基线纠偏批 2026-12-03，老板令「拿历史版本去做」）：
/// 内核只认本口不认引擎实现（依赖倒置，同 TaoAura IAuraVideoSink 口径）——
/// 解码器出帧 → 挂点（引擎管线：AI 优化 → 音画质收尾）→ 输出面。
/// 实现由宿主经 <see cref="ExoPlayerKernel.VideoSinkFactory"/> 注入；未注入=直出（现状口径）。
/// 自旧仓 TaoLive.Players/EngineVideoSink.cs 一比一移植，命名空间随新内核。
/// </summary>
public interface IEngineVideoSink : IDisposable
{
    /// <summary>解码器应配置到的输入面（引擎自建中间面）。</summary>
    Surface InputSurface { get; }

    /// <summary>热态换面：输出目标面变化。null=暂停输出（保留最后帧，不崩不抛）。</summary>
    void SetOutputSurface(Surface? target);

    /// <summary>渲染线程是否已失活（B15）：内核据此摘引擎回直出，不再向死引擎出帧。</summary>
    bool IsFailed { get; }

    /// <summary>渲染线程心跳年龄毫秒（R1）：挂起（未抛异常）即持续增长，探针判据 IsFailed||心跳超时。</summary>
    long HeartbeatAgeMs { get; }

    /// <summary>AI 推理在班旗（2138 班甲）：真=渲染线程正跑 AI 推理（忙非死），探针放宽心跳判据防慢帧误摘。</summary>
    bool StageBusy { get; }

    /// <summary>进水断流旗（2026-12-05 真机黑屏+帧差恒 0 实锤）：收到过帧后连续 10 秒无新帧=解码器
    /// 输出面没跟住本挂点。探针据此摘挂点重挂（解码器重新指到新挂点进水面），不等心跳线。</summary>
    bool IsInputStarved { get; }
}
