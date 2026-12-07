using Android.Content;
using TaoAura.Video;
using TaoLive.Kernel.Android;

namespace TaoLive.Phone;

/// <summary>
/// 引擎接入班（老板 2026-12-03 令第二阶段）：TaoAura.Video 接回手机版播放链路的
/// 壳层侧装配点。管线次序=取流标配→解码→帧加工站→音画质引擎收尾→上屏；铁律=不允许直出必须走引擎，
/// 引擎/加工站任何异常只跳过对应站，帧照常走完管线，播放永不被挡。
/// 引擎关（默认）=现状零差异：不建挂点、不判档、零开销。
/// AI 版基线纠偏批（2026-12-03 老板令「拿历史版本去做」）：自旧仓 AuraWiring.cs 移植，
/// 挂点工厂改接新一代内核 ExoPlayerKernel.VideoSinkFactory（旧仓 ExoPlayerPlayer 同口径）。
/// 分树改造（2026-12-05 老板令「分不同的树；底层同步更新、特有独立更新」）：
/// 本文件=两版共享壳，零版本特有代码；版本特有装配在各自分支的 AuraWiring.Ai.cs（partial）。
/// </summary>
public static partial class AuraWiring
{
    /// <summary>偏好键：音画质增强开关（默认开；老板 2026-12-03 令「所有开关都默认开」）。</summary>
    public const string PrefKey = "aura_enabled";

    /// <summary>引擎是否启用（壳层偏好读数；引擎上岗证 Certified 未过时读数不生效）。</summary>
    public static bool Enabled { get; private set; }

    /// <summary>启动装配（OnCreate 服务图建立后调用一次）：读偏好、初始化引擎总控、
    /// 注入视频挂点工厂；版本侧另经 partial 钩子接判档账与内核装载。
    /// 引擎初始化任何异常只落日志，不挡启动——播放稳定性红线。</summary>
    public static void Attach(Context context, ISharedPreferences prefs)
    {
        try
        {
            // 装载证据接线（2026-12-04 死线对账单第 4 步）：引擎 [Aura] 日志出口全仓只有 Win 接了，
            // 手机/TV 不接则云上/真机 logcat 永远查不到装载证据。
            // 2026-12-04 六条拍板令「诊断入口抓判档日志」：判档/升降档台账同步落诊断日志
            //（CrashNet.Record 同缓存层台账出口口径），诊断页日志页签直接可查判档结果。
            AuraLog.Sink ??= message =>
            {
                Android.Util.Log.Info("TaoLiveAura", message);
                CrashNet.Record(message);
            };
            // 屏幕目标首装账直灌（老板 2026-12-04 令「首装读设备能力的边直接用，没必要每次去读」）：
            // DeviceCaps 首装采一次落盘，这里取长短边+刷新率灌引擎（按当前方向取对应边），
            // 引擎不再读设备；首装账未装载才走引擎兜底直读（ProbeDisplay）
            DeviceCaps.EnsureLoaded(context);
            if (DeviceCaps.Loaded && DeviceCaps.ScreenShortSide > 0 && DeviceCaps.ScreenLongSide > 0)
            {
                bool landscape = context.Resources?.Configuration?.Orientation == Android.Content.Res.Orientation.Landscape;
                int dw = landscape ? DeviceCaps.ScreenLongSide : DeviceCaps.ScreenShortSide;
                int dh = landscape ? DeviceCaps.ScreenShortSide : DeviceCaps.ScreenLongSide;
                AuraVideoEngine.SetDisplayTarget(dw, dh, DeviceCaps.RefreshRate);
            }
            // 评估分支（老板 2026-12-03 令「所有开关都默认开」）：默认开 + 上岗证门在本分支放行
            // （主线 vc 口径不变：主线仍默认关且未认证不生效；本分支为真机评估专用）
            AuraVideoEngine.Certified = true;
            Enabled = prefs.GetBoolean(PrefKey, true);
            // 引擎总闸启动同步（2026-12-04 真机实锤 SM8850：HdrEnabled 只在 SetEnabled 切换路径置位，
            // 冷启动装配路径漏置 → 引擎直出、加工站装载完成也永无产出（管线不建，预热/资源日志全无））。
            // 读开关后立即同步引擎总闸，与 SetEnabled 口径一致。
            AuraVideoEngine.Current.HdrEnabled = Enabled;
            // 云测排除法单点轮（老板令 2026-12-07）：预置档 aura_force_tier 强制判档，
            // 模拟器无 HDR 屏/高档 GPU 也能单开杜比映射逐项排除；预置档不在=自动判档，产品路径零影响。
            var forcedTier = prefs.GetString("aura_force_tier", null);
            if (Enum.TryParse<AuraTier>(forcedTier, out var forced) && forced != AuraTier.DirectOut)
                AuraVideoEngine.TierOverride = forced;
            // 版本侧判档账接线（partial 钩子：版本分支接账本与上报口；无实现=编译期整段剔除）
            WireStageProfile(prefs);
            // 能力表全量上诊断页（老板 2026-12-04 令「写完了就要用上，不要漏」）：硬解/芯片/GPU/内存账随装配落台账，
            // 真机验收与判档排查有账可查，不再只躺在表里
            TaoLive.Session.SessionTrace.Sink?.Invoke(
                $"[Aura] 能力账：SoC={DeviceCaps.SoC} GPU={DeviceCaps.GpuRenderer} 核={DeviceCaps.Cores} " +
                $"内存={DeviceCaps.RamTotalMb}MB 硬解avc={DeviceCaps.HwAvc} hevc={DeviceCaps.HwHevc} av1={DeviceCaps.HwAv1} " +
                $"刷新={DeviceCaps.RefreshRate} 网络={DeviceCaps.NetworkType} 加工线程={DeviceCaps.FxThreads}");
            // 内核日志双通道接线（2026-12-05 17:0x 埋点令）：内核原走 logcat，老板贴的日志流=会话流看不见。
            // 接在开关判前：直出态（引擎关）内核挂面/闸门沿同样要进日志流，时间线才串得起来。
            ExoPlayerKernel.TraceSink = msg => TaoLive.Session.SessionTrace.Emit(msg);
            if (!Enabled) return;
            if (context is Android.App.Activity activity)
                AuraVideoEngine.Current.Initialize(activity);
            WireSinkFactory();
            WireAudioFactory(); // 版本侧音频挂点工厂接线（partial 钩子：AI 版接处理器工厂，常规版剔除）
            // 音画同出闸门接线（老板 2026-12-05 15:0x 令）：内核闸门放行查询接引擎首帧上屏账——
            // 画面首帧上屏前音频出静音，上屏即同出；引擎关（直出）时查询返回真不扣音。
            ExoPlayerKernel.AudioGateQuery = () => AuraVideoEngine.FirstFrameOnScreen;
            // R1 修复（2026-12-04 令）：内核装载（模型落位+LoadLibrary+Init）是重 IO，挪后台线程——
            // 主线程只装配挂点工厂，装载完成沿经站 Initialize 重判开站，不挡启动首帧。
            // partial 钩子（分树 2026-12-05）：版本分支实现装载，无实现=编译期整段剔除。
            _ = System.Threading.Tasks.Task.Run(() => TryAttachStageKernel(context));
            TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] 引擎装配完成");
        }
        catch (System.Exception ex)
        {
            Enabled = false;
            WireSinkFactory();
            WireAudioFactory(); // 装配失败回直出：音频工厂同步摘除（直通口径一致）
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 引擎装配失败回直出：{ex.Message}");
        }
    }

    /// <summary>版本侧判档账接线钩子（版本分支实现：账本 + 上报口；无实现=调用剔除）。</summary>
    static partial void WireStageProfile(ISharedPreferences prefs);

    /// <summary>版本侧内核装载钩子（版本分支实现：模型落位+内核装载+开站；无实现=调用剔除）。</summary>
    static partial void TryAttachStageKernel(Context context);

    /// <summary>版本侧音频挂点工厂接线钩子（2026-12-05 音频接线班）：AI 版接音频处理器工厂
    /// （开关开且站在班才非空）；常规版无实现=编译期整段剔除=零开销直通。</summary>
    static partial void WireAudioFactory();

    /// <summary>开关切换（设置页调）：持久化 + 引擎开关同步；异常只落日志。</summary>
    public static void SetEnabled(ISharedPreferences prefs, bool value)
    {
        try
        {
            prefs.Edit()?.PutBoolean(PrefKey, value)?.Apply();
            // 未认证时开关只存偏好不生效（上岗证口径，防真机残留旧开关把病引擎接回画面）
            Enabled = value && AuraVideoEngine.Certified;
            AuraVideoEngine.Current.HdrEnabled = Enabled;
            // 音画同出闸门查询随引擎开关同步（引擎关=无首帧账，查询必须摘除，否则音频白扣 5 秒）
            ExoPlayerKernel.AudioGateQuery = Enabled
                ? (Func<bool>?)(() => AuraVideoEngine.FirstFrameOnScreen)
                : null;
            WireSinkFactory();
            WireAudioFactory(); // 开关切换同步音频工厂（关=摘除直通，开=站在班即注入）
        }
        catch (System.Exception ex)
        {
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 开关切换异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 视频挂点工厂注入（内核只认接口不认引擎实现，依赖倒置）：引擎开=解码输出经引擎管线
    /// （加工→音画质收尾→上屏）；关=工厂置空=直出（现状口径）。挂点创建失败由内核降级直出。
    /// </summary>
    private static void WireSinkFactory()
    {
        ExoPlayerKernel.VideoSinkFactory = Enabled
            ? target => AuraVideoEngine.Current.CreateVideoSink(target) is { } sink
                ? new AuraSinkAdapter(sink)
                : null
            : null;
    }
}

/// <summary>引擎挂点适配器：IAuraVideoSink → IEngineVideoSink（内核只认接口不认引擎实现，依赖倒置）。</summary>
internal sealed class AuraSinkAdapter(IAuraVideoSink sink) : IEngineVideoSink
{
    public Android.Views.Surface InputSurface => sink.InputSurface;
    public void SetOutputSurface(Android.Views.Surface? target) => sink.SetOutputSurface(target);
    public bool IsFailed => sink.IsFailed;
    public long HeartbeatAgeMs => sink.HeartbeatAgeMs;
    public bool StageBusy => sink.StageBusy; // 2138 班甲：忙≠死，内核探针据此放宽心跳判据
    public bool IsInputStarved => sink.IsInputStarved; // 进水断流：收到过帧再断 10 秒=解码器没跟住本挂点，探针重挂自救
    public void Dispose() => sink.Dispose();
}
