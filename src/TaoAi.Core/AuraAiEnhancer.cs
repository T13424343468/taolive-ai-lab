using System;
using System.Threading;

namespace TaoAura.Video;

/// <summary>
/// AI 优化站（AI增强内置方案，老板 2026-12-03 拍板）：解码后的帧先过本站、再走音画质引擎收尾。
/// 铁律：不允许直出，必须走引擎——本站任何异常只跳过 AI 加工，帧照常流向引擎管线，绝不绕过引擎、绝不吞帧。
/// 模型资产约 12MB 按需下载，不拖累引擎包；下载失败=AI 关，播放照常。
/// 能力独立（老板 2026-12-04 令「所有能力独立，吃不到这个可以吃那个」＋「所有档能吃什么吃什么」
/// ＋「起步后也可以根据实际情况自动升档」）：超分与插帧拆双轨——
/// 各自独立记账、独立升降档、独立开关；档位只定起步口径，运行后各轨按实际帧耗时自动调整；
/// 一轨挂了只关那轨，另一轨照跑（超分挂了插帧不陪葬，插帧挂了超分不牵连）；
/// 关掉的轨周期探测回升（从 Off 也能升档），修掉「Off 是终态」的旧账。
/// </summary>
public sealed class AuraAiEnhancer : IAuraFrameStage, IDisposable
{
    /// <summary>关轨探测回升间隔（毫秒）：关掉的轨每 5 秒探一帧，连续达标即回升（老板令「可自动升档」）。</summary>
    public const int ProbeIntervalMs = 5000;

    /// <summary>探测回升触发线：连续达标探测次数（防单帧抖动误升）。</summary>
    public const int ProbeOkStreakToUpgrade = 3;

    /// <summary>出画红线（老板 2026-12-05 令「3 秒内出画的选择下 能插多少是多少」）：
    /// 探测达标线与插帧快关线统一对齐本红线——单帧 3 秒内出画就不关轨不降档，能插多少插多少。</summary>
    public const long OutDrawRedLineMs = 3000;

    /// <summary>插帧轨全局使能（2026-12-05 真机止血）：IFRNet+Vulkan 混跑在真机闪退（沙箱 x86 仅 CPU ASan，
    /// 测不出 GPU 混跑路径），真机接线置 false——起步关+探测禁，超分轨照跑出画出 AI 标；等崩溃堆栈定位修复后放开。</summary>
    public static bool FiTrackGloballyEnabled { get; set; } = true;

    private AuraAiTier _tier = AuraAiTier.C;
    private AuraAiGovernor? _srGovernor;        // 超分轨调速器（Full→Npu2x→Sd320→Off，独立记账）
    private INativeAiKernel? _kernel;
    private volatile bool _srOff = true;        // 超分轨关旗：true=跳过超分（帧照常走引擎）
    private volatile bool _fiOff = true;        // 插帧轨关旗：true=跳过插帧（当前帧照常出画）
    private long _budgetMs = 33;                // 30fps 基准；插帧档由引擎喂实际口径

    // 插帧轨独立记账（On/Off 双态，纯逻辑可全测）
    private readonly double[] _fiSamples = new double[60];
    private int _fiSampleCount, _fiSampleHead;
    private double _fiMeanMs;

    // 关轨探测回升账（各轨独立；Initialize 起步即到点）
    private long _srLastProbeMs;
    private int _srProbeOkStreak;
    private long _fiLastProbeMs;
    private int _fiProbeOkStreak;

    // 产出账（审计风险一修法）：各轨最近一次真出帧时刻（TickCount64；0=从未产出）。
    // 读数判据用「近几秒真有产出」而非「内核装载」——装载但每帧失败时读数不得虚挂 AI 标记。
    private long _lastSrOkMs;
    private long _lastFiOkMs;

    // 实际输出尺寸账（审计风险二修法）：超分最近一次真出帧的实际输出宽高（0=无产出）。
    // 读数优先用实际输出，不用 AiOutW/H 目标值冒充实际值。
    private int _lastOutW;
    private int _lastOutH;

    // 内核首帧取证点（2026-12-05 真机闪退批）：每个输入尺寸只记一笔「开始/完成」对——
    // 真机日志「开始」后无「完成」=崩溃在内核调用内（native 段错误不走托管钩子，靠此定位崩溃调用）。
    private int _lastTraceW;
    private int _lastTraceH;

    // —— 状态账（老板 2026-12-05 令「把日志埋好，看看超分到底吃到没有」）：双轨累计产出、
    // 探测成败、静止跳过全记账，每 10 秒一条状态账——真机日志一眼定案「吃到没有、吃多少、为什么关」。
    private long _srOkCount;                   // 超分轨累计真产出帧（含探测帧）
    private long _srReuseCount;                // 静止帧复用次数（屏上是 AI 后值但不推理）
    private long _fiOkCount;                   // 插帧轨累计真产出中间帧（含探测帧）
    private int _srProbeTried;                 // 超分轨探测次数（关轨期每 5 秒一探）
    private int _srProbeOk;                    // 超分轨探测成功次数
    private long _lastStatusLogMs;

    private readonly object _lock = new();

    /// <summary>初始档（启动判档结果，诊断读数；运行后各轨独立升降，档位不再锁死能力）。</summary>
    public AuraAiTier Tier => _tier;

    /// <summary>档位读数（IAuraAiStation 接口口径：共享底层只认字符串，不认 AI 侧档位枚举）。</summary>
    public string TierText => _tier.ToString();

    /// <summary>超分轨是否在加工（独立开关：挂了只关这轨）。</summary>
    public bool SrActive => !_srOff && _kernel is not null;

    /// <summary>插帧轨是否在加工（独立开关：挂了只关这轨）。</summary>
    public bool FiActive => !_fiOff && _kernel is not null;

    /// <summary>站是否有任一能力在加工（诊断读数；管线 gating 用 SrActive/FiActive/ProbeDue 细粒度口径）。</summary>
    public bool Active => SrActive || FiActive;

    /// <summary>产出判据窗口（毫秒）：近此窗口内真出过帧才算「在产出」（审计风险一修法）。</summary>
    public const int ProducingWindowMs = 3000;

    /// <summary>超分轨近几秒真有产出帧（读数判据：装载≠产出，每帧失败不虚挂 AI 标记）。</summary>
    public bool SrProducing => _lastSrOkMs != 0 && Environment.TickCount64 - _lastSrOkMs <= ProducingWindowMs;

    /// <summary>插帧轨近几秒真有产出帧（读数判据同上）。</summary>
    public bool FiProducing => _lastFiOkMs != 0 && Environment.TickCount64 - _lastFiOkMs <= ProducingWindowMs;

    /// <summary>超分最近一次实际输出宽（0=无产出；读数优先实际值，不用目标值冒充）。</summary>
    public int LastOutW => _lastOutW;

    /// <summary>超分最近一次实际输出高（0=无产出）。</summary>
    public int LastOutH => _lastOutH;

    /// <summary>超分最近一次实际输入宽（0=无产出；输入跟源口径读数，老板 2026-12-04 令）。</summary>
    public int LastInW { get; private set; }

    /// <summary>超分最近一次实际输入高（0=无产出）。</summary>
    public int LastInH { get; private set; }

    /// <summary>超分轨最近窗口均值毫秒（运行统计读数；0=无账）。</summary>
    public double SrMeanMs => _srGovernor?.MeanMs ?? 0;

    /// <summary>超分轨当前运行档文案（Full/Npu2x/Sd320/Off；运行统计读数）。</summary>
    public string SrLevelText => _srGovernor is null ? "—" : _srGovernor.Level.ToString();

    /// <summary>实测账回灌口（宿主接线 AuraAiProfile.Report；每满 ReportBatchFrames 帧真产出调一次）。</summary>
    public static Action<double, double, int, int>? ProfileReporter;

    /// <summary>实测账回灌批大小（帧）：约 10 秒一账（30fps 口径），越用越准不刷屏。</summary>
    public const int ReportBatchFrames = 300;

    private int _srOkSinceReport;

    /// <summary>状态账周期（毫秒）：每 10 秒一条双轨状态账（老板 2026-12-05 令「把日志埋好，
    /// 看看超分到底吃到没有」）。播放中每帧都过本站（变化帧加工/静止帧复用都记账），
    /// 播放却 10 秒无状态账=管线根本没喂帧（总闸/管线问题，另有 [AI步] 日志对账）。</summary>
    public const int StatusLogIntervalMs = 10_000;

    /// <summary>双轨状态账（每 10 秒一条，节流不刷屏）：档位、累计产出、均值耗时、最近输入输出尺寸、
    /// 静止跳过、探测成败一次带全——「超分到底吃到没有」看这一行定案。</summary>
    private void MaybeStatusLog()
    {
        long now = Environment.TickCount64;
        if (now - _lastStatusLogMs < StatusLogIntervalMs) return;
        _lastStatusLogMs = now;
        var gov = _srGovernor;
        string sr;
        if (_kernel is null)
            sr = "超分=内核未装载";
        else if (_srOff)
            sr = $"超分档=关(探测中) 累计产出={_srOkCount}帧 探测={_srProbeOk}/{_srProbeTried}";
        else
            sr = $"超分档={gov?.Level.ToString() ?? "—"} 累计产出={_srOkCount}帧 均值={gov?.MeanMs ?? 0:F1}ms" +
                 (LastInW > 0 ? $" 最近={LastInW}x{LastInH}→{_lastOutW}x{_lastOutH}" : "") +
                 $" 静止跳过={_srReuseCount} 探测={_srProbeOk}/{_srProbeTried}";
        string fi = !FiTrackGloballyEnabled
            ? "插帧=全局禁用"
            : _kernel is null || _fiOff
                ? $"插帧档=关(探测中) 累计产出={_fiOkCount}帧"
                : $"插帧档=开 累计产出={_fiOkCount}帧 均值={_fiMeanMs:F1}ms";
        AuraLog.Sink?.Invoke($"[AuraAI] 状态账：{sr}｜{fi}");
    }

    /// <summary>
    /// 是否有关轨到点该探测了（管线每帧问一次，零开销）：任一关轨距上次探测 ≥ 间隔即 true。
    /// 探测帧照常走对应加工口，成功且达标连续 3 次即回升该轨。
    /// </summary>
    public bool ProbeDue
    {
        get
        {
            if (_kernel is null) return false;
            long now = Environment.TickCount64;
            return (_srOff && now - _srLastProbeMs >= ProbeIntervalMs)
                || (_fiOff && FiTrackGloballyEnabled && now - _fiLastProbeMs >= ProbeIntervalMs);
        }
    }

    /// <summary>
    /// 启动判档（主线程一次）：只读系统信息，毫秒级零负载；三层识别落初始档。
    /// 档位只定起步档（2026-12-04 六条拍板令「全档全开」）：四档双轨全开——
    /// S=(超分Full,插帧开) A/B/C=(超分Sd320,插帧开)；起步后各轨按实际帧耗时独立升降（调速器管上下）。
    /// nativeKernel 为 null（内核未装载）时站保持关闭，不影响引擎其余部分。
    /// </summary>
    public void Initialize(string? socModel, string? gpuRenderer, long totalMemBytes, int cpuCores, INativeAiKernel? nativeKernel)
    {
        lock (_lock)
        {
            _tier = AuraAiTierPolicy.Decide(socModel, gpuRenderer, totalMemBytes, cpuCores);
            // 实测账修正起步档（老板 2026-12-04 令「落设备能力表、越用越准」）：历史账够且实测吃得下
            // 全尺寸输入的机器直接 S 起步，不再被查表档连坐；账不足维持查表档（宁可保守不错升）。
            AuraAiProfile.EnsureLoaded();
            if (AuraAiProfile.RecommendTier(_budgetMs) is { } profileTier && profileTier > _tier)
            {
                AuraLog.Sink?.Invoke($"[AuraAI] 实测账修正起步档：{_tier} → {profileTier}（{AuraAiProfile.Snapshot}）");
                _tier = profileTier;
            }
            _kernel = nativeKernel;
            _srGovernor = null;
            _srProbeOkStreak = 0;
            _fiProbeOkStreak = 0;
            _fiSampleCount = 0;
            _lastSrOkMs = 0; _lastFiOkMs = 0; // 换内核清产出账，防旧账虚挂读数
            _lastOutW = 0; _lastOutH = 0;
            _srOkCount = 0; _srReuseCount = 0; _fiOkCount = 0; // 状态账随换内核清零（账跟站走，不串台）
            _srProbeTried = 0; _srProbeOk = 0;
            // 关轨探测计时起步即到点（关掉的轨首帧就可试吃，能吃就升档——老板令「起步后可自动升档」）
            _srLastProbeMs = Environment.TickCount64 - ProbeIntervalMs;
            _fiLastProbeMs = Environment.TickCount64 - ProbeIntervalMs;
            if (nativeKernel is null)
            {
                _srOff = true;
                _fiOff = true;
                AuraLog.Sink?.Invoke("[AuraAI] 内核未装载，双轨全关（帧直通引擎）");
                return;
            }
            // 档位 → 双轨起步口径（2026-12-04 六条拍板令「全档全开：档位只定起步档，超分+插帧不再硬关，
            // 智能调度管上下」）：四档双轨全开，档位只定超分起步档（S=全尺寸，A/B/C=Sd320），
            // 起步后各轨按实际帧耗时独立升降（调速器管上下，关轨周期探测回升）
            (_srOff, _fiOff) = _tier switch
            {
                AuraAiTier.S => (false, false),
                AuraAiTier.A => (false, false),
                AuraAiTier.B => (false, false),
                _ => (false, false), // C：全档全开（不再硬关），起步档由调速器管上下
            };
            if (!FiTrackGloballyEnabled) _fiOff = true; // 真机止血：插帧轨禁用期起步即关（探测同步禁）
            if (!_srOff)
            {
                _srGovernor = new AuraAiGovernor(_budgetMs);
                // 非 S 档超分从 320 档起步（档位只定起步档，老板四档口径）；
                // 降档链已插 Npu2x（第二档），连降两档落到 Sd320
                if (_tier != AuraAiTier.S) { _srGovernor.Downgrade(); _srGovernor.Downgrade(); }
            }
            AuraLog.Sink?.Invoke($"[AuraAI] 判档={_tier} 起步口径=超分{(_tier == AuraAiTier.S ? "全尺寸" : "Sd320")}+插帧{(_fiOff ? (FiTrackGloballyEnabled ? "关" : "关（真机止血待修）") : "开")}（双轨独立记账，调速器管上下）");
        }
    }

    /// <summary>超分轨喂一帧：轨开或到点探测才加工；异常只关超分轨不吞帧——返回 false=本帧未超分，帧照常交引擎。
    /// capW/capH=输出封顶盒（0,0=不封顶，输出跟源）。</summary>
    // 推理串行闸（2026-12-05 16:5x 真机闪退实锤）：加工站是引擎级共享站，挂点拆建竞态期旧挂点渲染线程
    // 还在跑秒级推理、新挂点渲染线程同时进站——两线程并发进同一原生内核=堆踩踏，崩在 ncnn 图层调
    // 系统库（si_addr 不在任何映射）。挂点间推理必须串行：后进的等在班的跑完（秒级等待可接受，崩溃不可接受）。
    private readonly object _inferLock = new();

    public bool TryProcessFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, int capW, int capH, out int outW, out int outH)
    {
        var gateWait = System.Diagnostics.Stopwatch.StartNew();
        lock (_inferLock)
        {
            if (gateWait.ElapsedMilliseconds > 200)
                AuraLog.Sink?.Invoke($"[AuraAI] 串行闸等 {gateWait.ElapsedMilliseconds}ms（并发进站实锤：上一挂点推理未归）");
            return TryProcessFrameCore(frameBuf, frameBytes, srcW, srcH, outBuf, outBytes, capW, capH, out outW, out outH);
        }
    }

    private bool TryProcessFrameCore(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, int capW, int capH, out int outW, out int outH)
    {
        outW = srcW; outH = srcH;
        var kernel = _kernel;
        if (kernel is null) return false;
        MaybeStatusLog(); // 状态账：播放中每帧过站，10 秒一条（老板令「看看超分到底吃到没有」）
        if (_srOff)
        {
            // 关轨探测：到点才探，探成且达标连续 3 次即回升（从 Off 也能升档）
            long now = Environment.TickCount64;
            if (now - _srLastProbeMs < ProbeIntervalMs) return false;
            _srLastProbeMs = now;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (!kernel.ProcessFrame(frameBuf, frameBytes, srcW, srcH, outBuf, outBytes, capW, capH, out var pw, out var ph))
                {
                    _srProbeTried++;
                    _srProbeOkStreak = 0;
                    AuraLog.Sink?.Invoke($"[AuraAI] 超分探测帧未出（内核放弃/失败 {srcW}x{srcH}），保持关轨（累计成功 {_srProbeOk}/{_srProbeTried}）");
                    return false;
                }
                outW = pw; outH = ph;
                _lastSrOkMs = Environment.TickCount64; // 产出账：探测帧真出也算产出
                _lastOutW = pw; _lastOutH = ph;
                LastInW = srcW; LastInH = srcH;
                _srOkCount++; _srProbeTried++; _srProbeOk++;
                sw.Stop();
                // 探测达标线：单帧 ≤ 出画红线（老板 2026-12-05 令「3 秒内出画的选择下 能插多少是多少」）
                if (sw.Elapsed.TotalMilliseconds <= OutDrawRedLineMs)
                {
                    _srProbeOkStreak++;
                    if (_srProbeOkStreak >= ProbeOkStreakToUpgrade)
                    {
                        _srGovernor = new AuraAiGovernor(_budgetMs); // 回升后重开账（非 S 档起步 320 的机型从 Sd320 续）
                        if (_tier != AuraAiTier.S) { _srGovernor.Downgrade(); _srGovernor.Downgrade(); } // 连降两档=Sd320（链含 Npu2x）
                        _srOff = false;
                        AuraLog.Sink?.Invoke($"[AuraAI] 超分轨探测回升 → {(_tier == AuraAiTier.S ? "Full" : "Sd320")}（连续达标 {ProbeOkStreakToUpgrade} 次）");
                        _srProbeOkStreak = 0;
                    }
                    else
                    {
                        AuraLog.Sink?.Invoke($"[AuraAI] 超分探测帧 {srcW}x{srcH}→{pw}x{ph} 耗时 {sw.Elapsed.TotalMilliseconds:F0}ms 达标（连续 {_srProbeOkStreak}/{ProbeOkStreakToUpgrade}），保持关轨");
                    }
                }
                else
                {
                    AuraLog.Sink?.Invoke($"[AuraAI] 超分探测帧 {srcW}x{srcH}→{pw}x{ph} 耗时 {sw.Elapsed.TotalMilliseconds:F0}ms 超达标线 {OutDrawRedLineMs}ms，保持关轨（累计成功 {_srProbeOk}/{_srProbeTried}）");
                }
                return true; // 探测帧加工成功照常上屏（不白探）
            }
            catch (Exception ex)
            {
                _srProbeOkStreak = 0;
                AuraLog.Sink?.Invoke($"[AuraAI] 超分轨探测异常（保持关轨，帧直通引擎）：{ex.Message}");
                return false;
            }
        }

        var gov = _srGovernor;
        if (gov is null) return false;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        bool firstAtSize = srcW != _lastTraceW || srcH != _lastTraceH;
        if (firstAtSize)
        {
            _lastTraceW = srcW; _lastTraceH = srcH;
            AuraLog.Sink?.Invoke($"[AuraAI] 内核首帧 {srcW}x{srcH} 开始（档 {gov.Level}）——此行后无完成行=崩溃在内核调用内");
        }
        try
        {
            if (!kernel.ProcessFrame(frameBuf, frameBytes, srcW, srcH, outBuf, outBytes, capW, capH, out var w, out var h))
            {
                // 内核主动放弃本帧（如首帧预热）：不吞帧，也不计超时账
                return false;
            }
            outW = w; outH = h;
            _lastSrOkMs = Environment.TickCount64; // 产出账：真出帧才记
            _lastOutW = w; _lastOutH = h;
            LastInW = srcW; LastInH = srcH; // 输入跟源口径读数（老板 2026-12-04 令）
            _srOkCount++;
            watch.Stop();
            if (firstAtSize)
                AuraLog.Sink?.Invoke($"[AuraAI] 内核首帧 {srcW}x{srcH} 完成 {watch.ElapsedMilliseconds}ms → {w}x{h}");
            // 首帧=预热账（新尺寸模型编译/首跑，真机 1080p 首帧 5.7s 实锤），不喂调速器：
            // 不进均值、不触发爆帧快降——预热慢不是真慢，不得据此杀轨（老板 2026-12-05 令：闪退与超分无关）。
            // 稳态帧照常记账：真跟不上（稳态帧仍超 20 倍线）照样降档，保护只对预热失明。
            var changed = firstAtSize ? false : gov.RecordFrame(watch.Elapsed.TotalMilliseconds);
            // 实测账回灌（老板 2026-12-04 令「落设备能力表、越用越准」）：每满一批真产出帧报一次窗口均值
            if (++_srOkSinceReport >= ReportBatchFrames)
            {
                _srOkSinceReport = 0;
                try { ProfileReporter?.Invoke(gov.MeanMs, _fiMeanMs, srcW, srcH); } catch { /* 账本异常不挡帧 */ }
            }
            if (changed)
            {
                if (gov.Level == AuraAiGovernor.RunLevel.Off)
                {
                    _srOff = true; // 超分轨独立降档，插帧轨不陪葬
                    _srLastProbeMs = Environment.TickCount64; // 关轨即起算探测间隔
                }
                ApplyLevel(gov.Level);
            }
            return true;
        }
        catch (Exception ex)
        {
            // 红线：超分轨挂了只关这轨，帧照常走引擎管线（插帧轨不牵连）
            _srOff = true;
            AuraLog.Sink?.Invoke($"[AuraAI] 超分轨异常关闭（插帧轨照跑，帧直通引擎）：{ex.Message}");
            return false;
        }
    }

    /// <summary>插帧轨喂一对帧：轨开或到点探测才加工；异常只关插帧轨不吞帧——返回 false=本帧不出中间帧。</summary>
    public bool TryInterpolate(IntPtr rgbaA, IntPtr rgbaB, int w, int h, IntPtr outBuf, int outBytes)
    {
        var gateWait = System.Diagnostics.Stopwatch.StartNew();
        lock (_inferLock)
        {
            if (gateWait.ElapsedMilliseconds > 200)
                AuraLog.Sink?.Invoke($"[AuraAI] 插帧串行闸等 {gateWait.ElapsedMilliseconds}ms（并发进站实锤）");
            return TryInterpolateCore(rgbaA, rgbaB, w, h, outBuf, outBytes);
        }
    }

    private bool TryInterpolateCore(IntPtr rgbaA, IntPtr rgbaB, int w, int h, IntPtr outBuf, int outBytes)
    {
        if (!FiTrackGloballyEnabled) return false; // 真机止血：禁用期一票否决（含探测路径）
        var kernel = _kernel;
        if (kernel is null) return false;
        if (_fiOff)
        {
            // 关轨探测：到点才探，探成且达标连续 3 次即回升
            long now = Environment.TickCount64;
            if (now - _fiLastProbeMs < ProbeIntervalMs) return false;
            _fiLastProbeMs = now;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (!kernel.Interpolate(rgbaA, rgbaB, w, h, 0.5f, outBuf, outBytes))
                    { _fiProbeOkStreak = 0; return false; }
                _lastFiOkMs = Environment.TickCount64; // 产出账：探测帧真出也算产出
                _fiOkCount++;
                sw.Stop();
                if (sw.Elapsed.TotalMilliseconds <= OutDrawRedLineMs && ++_fiProbeOkStreak >= ProbeOkStreakToUpgrade)
                {
                    _fiOff = false;
                    _fiSampleCount = 0;
                    _fiProbeOkStreak = 0;
                    AuraLog.Sink?.Invoke($"[AuraAI] 插帧轨探测回升 → 开（连续达标 {ProbeOkStreakToUpgrade} 次）");
                }
                return true; // 探测帧出中间帧照常上屏
            }
            catch (Exception ex)
            {
                _fiProbeOkStreak = 0;
                AuraLog.Sink?.Invoke($"[AuraAI] 插帧轨探测异常（保持关轨）：{ex.Message}");
                return false;
            }
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!kernel.Interpolate(rgbaA, rgbaB, w, h, 0.5f, outBuf, outBytes))
                return false; // 内核放弃本帧：不吞帧不计账
            _lastFiOkMs = Environment.TickCount64; // 产出账：真出帧才记
            _fiOkCount++;
            watch.Stop();
            RecordFi(watch.Elapsed.TotalMilliseconds);
            // 爆帧快关（老板 2026-12-05 令「3 秒内出画的选择下 能插多少是多少」）：单帧超出画红线 3 秒
            // 才关插帧轨（原 20 倍预算线过紧，真机秒级单帧被误杀致插帧常关），周期探测回升照旧。
            if (watch.Elapsed.TotalMilliseconds > OutDrawRedLineMs)
            {
                _fiOff = true;
                _fiLastProbeMs = Environment.TickCount64;
                AuraLog.Sink?.Invoke($"[AuraAI] 插帧轨单帧超出画红线（{watch.Elapsed.TotalMilliseconds:F0}ms）→ 关（超分轨照跑，周期探测回升）");
                return true; // 本帧中间帧已出，照常上屏
            }
            return true; // 均值超账不再关轨：能插多少插多少（老板 2026-12-05 令）
        }
        catch (Exception ex)
        {
            // 红线：插帧轨挂了只关这轨（超分轨不牵连），当前帧照常出画
            _fiOff = true;
            _fiLastProbeMs = Environment.TickCount64;
            AuraLog.Sink?.Invoke($"[AuraAI] 插帧轨异常关闭（超分轨照跑）：{ex.Message}");
            return false;
        }
    }

    /// <summary>插帧轨记账（窗口均值口径对齐超分轨调速器）。</summary>
    private void RecordFi(double costMs)
    {
        _fiSamples[_fiSampleHead] = costMs;
        _fiSampleHead = (_fiSampleHead + 1) % _fiSamples.Length;
        if (_fiSampleCount < _fiSamples.Length) _fiSampleCount++;
        double sum = 0;
        for (int i = 0; i < _fiSampleCount; i++) sum += _fiSamples[i];
        _fiMeanMs = sum / _fiSampleCount;
    }

    /// <summary>插帧轨最近窗口均值毫秒（诊断读数，全测口径）。</summary>
    public double FiMeanMs => _fiMeanMs;

    /// <summary>静止帧复用记账（变化帧检测批，老板 2026-12-05 令）：画面静止跳过推理、直接复用上一超分帧时，
    /// 屏上仍是 AI 后值——产出账照记，防「画面是增强的、AI 标却掉」的读数虚掉（显示准确性口径：不虚标也不漏标）。</summary>
    public void NotifySrFrameReused()
    {
        _lastSrOkMs = Environment.TickCount64;
        _srReuseCount++;
        MaybeStatusLog(); // 静止画面也出状态账（复用期屏上仍是 AI 后值，账不断流）
        // LastOutW/H 不动：复用帧尺寸与上次真出帧一致，实际输出账保持
    }

    private void ApplyLevel(AuraAiGovernor.RunLevel level)
    {
        try
        {
            _kernel?.ApplyLevel(level);
            AuraLog.Sink?.Invoke($"[AuraAI] 超分轨运行口径 → {level}{(level == AuraAiGovernor.RunLevel.Off ? "（超分关，插帧轨独立照跑）" : "")}");
        }
        catch (Exception ex)
        {
            _srOff = true; // 切档异常只关超分轨
            AuraLog.Sink?.Invoke($"[AuraAI] 超分轨切档异常关闭（帧直通引擎）：{ex.Message}");
        }
    }

    /// <summary>模型资产就位通知（下载完成后由宿主调；失败也照调——双轨保持关闭，播放不受影响）。</summary>
    public void OnModelAssetsReady(bool ok)
    {
        lock (_lock)
        {
            if (!ok)
            {
                _srOff = true;
                _fiOff = true;
                AuraLog.Sink?.Invoke("[AuraAI] 模型资产不可用，双轨全关（帧直通引擎，播放不受影响）");
            }
        }
    }

    /// <summary>释放 AI 优化站（双轨关帧直通；原生内核随站释放，异常吞掉不外抛）。</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _srOff = true;
            _fiOff = true;
            _lastSrOkMs = 0; _lastFiOkMs = 0; // 站关清产出账
            _lastOutW = 0; _lastOutH = 0;
            _srOkCount = 0; _srReuseCount = 0; _fiOkCount = 0;
            try { _kernel?.Dispose(); } catch { }
            _kernel = null;
            _srGovernor = null;
        }
    }

    // —— IAuraFrameStage 显式实现（分树 2026-12-05：共享底层只认中性缝，映射到本站成员；
    //     读数标记文案在实现侧带 AI 字样，共享底层零 AI 概念）——

    bool IAuraFrameStage.StageActive => SrActive;
    bool IAuraFrameStage.BlendActive => FiActive;
    bool IAuraFrameStage.EnhanceReady => SrProducing;
    bool IAuraFrameStage.BlendReady => FiProducing;
    double IAuraFrameStage.EnhanceMeanMs => SrMeanMs;
    double IAuraFrameStage.BlendMeanMs => FiMeanMs;
    string IAuraFrameStage.EnhanceLevelText => SrLevelText;

    /// <summary>读数标记（接口口径）：AI 真在产出时上屏的档位标记，如「AI·S」。</summary>
    string IAuraFrameStage.TierText => $"AI·{_tier}";

    bool IAuraFrameStage.EnhanceFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, int capW, int capH, out int outW, out int outH)
        => TryProcessFrame(frameBuf, frameBytes, srcW, srcH, outBuf, outBytes, capW, capH, out outW, out outH);

    bool IAuraFrameStage.BlendFrames(IntPtr rgbaA, IntPtr rgbaB, int w, int h, IntPtr outBuf, int outBytes)
        => TryInterpolate(rgbaA, rgbaB, w, h, outBuf, outBytes);

    void IAuraFrameStage.NotifyFrameReused() => NotifySrFrameReused();

    void IAuraFrameStage.OnStageReady(bool ok) => OnModelAssetsReady(ok);
}
