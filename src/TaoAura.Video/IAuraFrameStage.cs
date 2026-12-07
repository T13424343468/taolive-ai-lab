namespace TaoAura.Video;

/// <summary>
/// 帧加工站接缝（分树改造 2026-12-05，老板令「共享底层只留中性缝，代码内部零 AI 概念」）：
/// 解码后的帧先过本站加工、再走音画质引擎收尾；站内任何异常只跳过加工，帧照常走引擎管线——
/// 不允许直出，必须走引擎。共享底层只认本接口不认实现，实现全在版本侧模块；
/// 不装配=站恒空=帧直出（逐帧判空，零开销）。性质同内核 VideoSinkFactory 中性缝。
/// </summary>
public interface IAuraFrameStage : IDisposable
{
    /// <summary>加工轨是否在加工（独立开关：挂了只关这轨）。</summary>
    bool StageActive { get; }

    /// <summary>合成轨是否在加工（独立开关：挂了只关这轨）。</summary>
    bool BlendActive { get; }

    /// <summary>是否有关轨到点该探测了（管线每帧问一次，零开销）。</summary>
    bool ProbeDue { get; }

    /// <summary>加工轨近几秒真有产出帧（读数判据：装载≠产出，每帧失败不虚挂标记）。</summary>
    bool EnhanceReady { get; }

    /// <summary>合成轨近几秒真有产出帧（读数判据同上）。</summary>
    bool BlendReady { get; }

    /// <summary>加工最近一次实际输入宽（0=无产出；输入跟源口径读数）。</summary>
    int LastInW { get; }

    /// <summary>加工最近一次实际输入高（0=无产出）。</summary>
    int LastInH { get; }

    /// <summary>加工最近一次实际输出宽（0=无产出；读数优先实际值，不用目标值冒充）。</summary>
    int LastOutW { get; }

    /// <summary>加工最近一次实际输出高（0=无产出）。</summary>
    int LastOutH { get; }

    /// <summary>加工轨最近窗口均值毫秒（运行统计读数；0=无账）。</summary>
    double EnhanceMeanMs { get; }

    /// <summary>合成轨最近窗口均值毫秒（运行统计读数；0=无账）。</summary>
    double BlendMeanMs { get; }

    /// <summary>加工轨当前运行档文案（运行统计读数）。</summary>
    string EnhanceLevelText { get; }

    /// <summary>档位读数（读数标记文案由实现侧定，共享底层只认字符串）。</summary>
    string TierText { get; }

    /// <summary>加工一帧；返回 false=本帧未加工，帧照常交引擎（不吞帧）。
    /// capW/capH=输出封顶盒（0,0=不封顶，输出跟源）；封顶时输出等比缩进盒。</summary>
    bool EnhanceFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, int capW, int capH, out int outW, out int outH);

    /// <summary>合成一对帧出中间帧；返回 false=本帧不出中间帧（不吞帧）。</summary>
    bool BlendFrames(IntPtr rgbaA, IntPtr rgbaB, int w, int h, IntPtr outBuf, int outBytes);

    /// <summary>静止帧复用记账（画面静止跳过推理直接复用上一加工帧时，产出账照记防读数虚掉）。</summary>
    void NotifyFrameReused();

    /// <summary>站资源就位通知（实现侧自行决定语义；失败也照调——双轨保持关闭，播放不受影响）。</summary>
    void OnStageReady(bool ok);
}
