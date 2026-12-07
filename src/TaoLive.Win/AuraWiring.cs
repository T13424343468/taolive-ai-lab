using TaoAura.Video;
using TaoLive.Contracts;

namespace TaoLive.Win;

/// <summary>
/// Win 端 AI 落地批（老板 2026-12-04 01:18 令「Win端也要全面对齐上云」+「三端都是一样的要求」）：
/// TaoAura.Video（含 AI 优化站）接 Win 版播放链路的壳层侧装配点，对齐手机/电视端 AuraWiring 口径——
/// 开关默认开（老板 2026-12-04 00:54 令「所有端所有版本功能开关全部默认开」）+ R1 口径（重 IO 不挡启动首帧）。
/// 管线次序=取流标配→解码→AI 优化→音画质引擎收尾→上屏；铁律=不允许直出必须走引擎，
/// 引擎/AI 任何异常只跳过对应站，帧照常走完管线，播放永不被挡。
/// Win 路径差异（如实挂账，2026-12-04）：①Win 内核=MediaFoundation+MediaPlayerElement 交换链，
/// MF 无逐帧回调（FrameTick 不发，见内核类注释），AI 站接帧待 Win 帧通路落地；
/// ②原生内核 taoai.dll（x64，mingw 交叉编译，ncnn 静态链入）已随包（2026-12-04「去找」批落件），
/// 装配走后台装载（R1 口径：模型 IO 不挡启动首帧）；DLL/资产缺失或初始化失败=站关帧直通，播放不受影响。
/// </summary>
public static class AuraWiring
{
    /// <summary>偏好键：音画质增强开关（默认开；老板 2026-12-04 00:54 令「所有端所有版本功能开关全部默认开」）。
    /// 键名与手机/电视端一致（aura_enabled），三端同口径。</summary>
    public const string PrefKey = "aura_enabled";

    private static AuraAiEnhancer? _aiEnhancer;

    // 设备能力账（Win 端首装表等价物，老板 2026-12-04 令「有表统一用表，不散读」）：启动读一次全生命周期共用
    private static string? _soc;
    private static string? _gpuRenderer;
    private static long _totalMemBytes;
    private static int _aiThreads = 2;

    /// <summary>读设备能力账（启动一次）：内存走运行时账（TotalAvailableMemoryBytes=物理内存总量），
    /// 芯片/GPU 名走注册表；任何读失败保持空值，判档按兜底口径走，不挡装配。</summary>
    private static (string? Soc, string? Gpu, long MemBytes, int Threads) ReadDeviceCaps()
    {
        string? soc = null, gpu = null;
        long mem = 0;
        try { mem = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch { mem = 0; }
        try
        {
            soc = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string;
        }
        catch { soc = null; }
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000");
            gpu = key?.GetValue("DriverDesc") as string;
        }
        catch { gpu = null; }
        // 线程自适应偏激进（老板 2026-12-04 令「默认可以跑到6成以上，只要不会卡设备」，三端同口径）：核数六成向上取整，2~6 封顶
        int threads = Math.Clamp((int)Math.Ceiling(Math.Max(1, Environment.ProcessorCount) * 0.6), 2, 6);
        return (string.IsNullOrWhiteSpace(soc) ? null : soc, string.IsNullOrWhiteSpace(gpu) ? null : gpu, mem, threads);
    }

    /// <summary>引擎是否启用（壳层偏好读数；Win 帧通路与原生内核落地前，AI 站保持站关帧直通）。</summary>
    public static bool Enabled { get; private set; }

    /// <summary>AI 优化站实例（接缝：Win 帧通路落地后由内核侧取用；原生内核注入前站关）。</summary>
    public static AuraAiEnhancer? AiEnhancer => _aiEnhancer;

    /// <summary>启动装配（端壳服务图建立后调一次）：读偏好（默认开）、建 AI 优化站并按保守档初始化。
    /// 读档走设置库异步口（R1 口径：不挡启动首帧）；任何异常只落日志不挡启动——播放稳定性红线。</summary>
    public static async Task AttachAsync(IUserSettingsService settings)
    {
        try
        {
            // 引擎日志出口接会话层（TaoAura 零宿主耦合，宿主注入；只挂一次防串账）
            AuraLog.Sink ??= message => TaoLive.Session.SessionTrace.Sink?.Invoke(message);
            var v = await settings.GetSettingAsync(PrefKey, CancellationToken.None).ConfigureAwait(false);
            Enabled = v != "0"; // 默认开（未存档=开；显式关过才关）
            _aiEnhancer = new AuraAiEnhancer();
            // 设备能力账（老板 2026-12-04 令「根据设备能力有就都开」+「有表统一用表，不散读」）：
            // Win 端启动读一次存静态账（内存走运行时账，芯片/GPU 名走注册表），装配与内核装载共用，不散读
            (_soc, _gpuRenderer, _totalMemBytes, _aiThreads) = ReadDeviceCaps();
            _aiEnhancer.Initialize(socModel: _soc, gpuRenderer: _gpuRenderer, totalMemBytes: _totalMemBytes,
                cpuCores: Environment.ProcessorCount, nativeKernel: null);
            // 原生内核后台装载（R1 口径：模型 IO 不挡启动首帧；装载完成重判注入接缝）
            _ = TryAttachAiKernelAsync();
            TaoLive.Session.SessionTrace.Sink?.Invoke(
                $"[Aura] Win 引擎装配完成（AI 站={(Enabled ? "开（内核后台装载，帧通路落地前帧直通）" : "关）")}");
        }
        catch (System.Exception ex)
        {
            Enabled = false;
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] Win 引擎装配失败回直出：{ex.Message}");
        }
    }

    /// <summary>开关切换（设置页调）：站开关即时生效，持久化即发即忘（不等落盘，对齐 Win 端开关口径）；异常只落日志。</summary>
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

    /// <summary>
    /// AI 原生内核装载（后台，R1 口径：模型 IO 不挡启动首帧）：taoai.dll 随包 + taoai_models 资产随包。
    /// 任何失败（DLL 缺失/资产缺失/初始化失败）只落日志，AI 站保持站关帧直通，播放不受影响（既有设计）。
    /// </summary>
    private static async Task TryAttachAiKernelAsync()
    {
        try
        {
            var assetDir = System.IO.Path.Combine(AppContext.BaseDirectory, "taoai_models");
            if (!System.IO.Directory.Exists(assetDir))
            {
                TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] AI 模型资产缺失，AI 站关，帧直通引擎");
                return;
            }
            var kernel = new TaoAiKernelNative();
            var ok = await Task.Run(() => kernel.Init(assetDir, _aiThreads)).ConfigureAwait(false);
            if (!ok)
            {
                kernel.Dispose();
                TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] AI 内核初始化失败，AI 站关，帧直通引擎");
                return;
            }
            // 经公开接缝注入（Initialize 先以 null 判档，内核装载成功后重判；站开闭仍按档位口径）
            _aiEnhancer?.Initialize(socModel: null, gpuRenderer: null, totalMemBytes: 0,
                cpuCores: Environment.ProcessorCount, nativeKernel: kernel);
            TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] AI 原生内核装载完成（taoai.dll），接缝就位");
        }
        catch (System.DllNotFoundException)
        {
            TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] taoai.dll 未随包（AI 站关，帧直通引擎）");
        }
        catch (System.Exception ex)
        {
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] AI 原生内核未装载（AI 站关，帧直通引擎）：{ex.Message}");
        }
    }
}
