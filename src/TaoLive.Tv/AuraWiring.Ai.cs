using Android.Content;
using TaoAura.Video;
using TaoLive.Kernel.Android;

namespace TaoLive.Tv;

/// <summary>
/// AI 版装配 partial（分树改造 2026-12-05，老板令「AI 版的东西只活在 AI 版树」）：
/// AI 判档账接线与 AI 原生内核装载，只在 AI 版分支编译；常规版分支无此文件，共享壳零 AI 代码。
/// </summary>
public static partial class AuraWiring
{
    /// <summary>最近一次 AI 内核装载结论（诊断页直读；装载失败原因不用翻日志，2026-12-04 排查批）。</summary>
    public static string LastAttachNote { get; private set; } = "装载中";

    /// <summary>AI 判档账接线：账本落 taolive_prefs:caps_ai_profile，EMA 更新，判档时读账修正起步档
    /// （老板 2026-12-04 令「落设备能力表、可更新、越用越准」，电视端同步手机）。</summary>
    static partial void WireStageProfile(ISharedPreferences prefs)
    {
        TaoAura.Video.AuraAiProfile.Wire(
            load: () => prefs.GetString("caps_ai_profile", null),
            save: s => prefs.Edit()?.PutString("caps_ai_profile", s)?.Apply());
        TaoAura.Video.AuraAiEnhancer.ProfileReporter = TaoAura.Video.AuraAiProfile.Report;
    }

    /// <summary>音频挂点工厂接线（2026-12-05 音频接线班，电视端同步手机）：开关开且站在班才注入
    /// 处理器工厂；关/不在班=null=不注入零开销直通（C2 口径，与视频挂点工厂依赖倒置同构）。</summary>
    static partial void WireAudioFactory()
    {
        ExoPlayerKernel.AudioProcessorFactory = TaoAi.TaoAiAudioWire.ProcessorFactory(Enabled);
    }

    /// <summary>
    /// AI 原生内核装载（按 TaoAura.Video.Native/JNI_BRIDGE.md 签名）：模型资产随包落位后装载。
    /// </summary>
    static partial void TryAttachStageKernel(Context context)
    {
        try
        {
            // 模拟器环境门（云测实锤 2026-12-04：x86_64 云模拟器靠 ARM 翻译层跑 arm64 内核，
            // ncnn 推理翻译执行极慢，AI 站开=CPU 打满=主线程饿死 ANR；真机不受影响）。
            // 模拟器直接跳过 AI 装载，AI 站关帧直通引擎。
            var abi = Android.OS.Build.SupportedAbis;
            bool emulator = false;
            if (abi != null)
            {
                foreach (var a in abi)
                {
                    if (a == "x86_64" || a == "x86") { emulator = true; break; }
                }
            }
            if (emulator)
            {
                LastAttachNote = "模拟器环境不装载";
                TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] 模拟器环境（x86 翻译层），AI 内核不装载，AI 站关帧直通引擎");
                return;
            }
            // 模型资产随包（老板 2026-12-03 令 1.1 批，电视端 2026-12-04 对齐）：Assets/taoai_models 首启落位 FilesDir 后装载内核
            var assetDir = System.IO.Path.Combine(context.FilesDir?.AbsolutePath ?? ".", "taoai_models");
            if (!TryExtractModelAssets(context, assetDir))
            {
                LastAttachNote = "模型资产落位失败";
                TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] AI 模型资产落位失败，AI 站关，帧直通引擎");
                return;
            }
            // 装载方式收口（2026-12-04 装载失败排查，电视端同步手机）：JavaSystem.LoadLibrary 依赖 JNI 调用栈的
            // 类加载器解析，从无 Java 帧的后台线程调用时可能解析到 BootClassLoader → 包内库找不到 → UnsatisfiedLinkError。
            // 改走 System.load 绝对路径直装（不走类加载器找库路径，确定性装载）；目录异常才回退原路径，异常统一落账。
            string nativeDir = context.ApplicationInfo?.NativeLibraryDir ?? "";
            string libPath = System.IO.Path.Combine(nativeDir, "libtaoai.so");
            if (!string.IsNullOrEmpty(nativeDir) && System.IO.File.Exists(libPath))
                TaoAi.TaoAiKernelJni.LoadNative(libPath); // 装载修法 B（2026-12-04 真机实锤）：System.load 挪进随包 Java 类，后台线程装载不再 NPE
            else
                TaoAi.TaoAiKernelJni.LoadLibrary("taoai"); // 兜底：目录异常时走类内 LoadLibrary（异常统一落账）
            var kernel = new TaoAi.TaoAiKernelJni(); // 所有权移交 AI 站（站释放时统一 Dispose，此处不 using）
            if (!kernel.Init(assetDir, DeviceCaps.FxThreads))
            {
                LastAttachNote = "内核初始化失败（nativeInit=false）";
                TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] AI 内核初始化失败，AI 站关，帧直通引擎");
                return;
            }
            // 经中性接缝注入（引擎 Initialize 先以 null 判档，宿主装载成功后重判开站）；
            // 设备能力统一走首装表（老板 2026-12-04 令「有这个表就统一用这个表，不要到处都去单独获取」，电视端同步手机）
            var engine = AuraVideoEngine.Current;
            // 2026-12-05 GPU 全量批（老板令「不要保守」，电视端同步手机）：Warp 层官方 Vulkan 前向补齐，
            // 插帧整网驻留 GPU，混跑搬运路径消除，插帧轨恢复默认开（禁用旗退位不再置 false）。
            // 丙令（2026-12-04 拍板，电视端同步手机）：CPU 回退机把 AI 输入档封到 640×360 实时档；GPU 机不设限。
            // IsGpu 查询失败按 false=CPU 保守侧（包装层已兜），封顶置账后建挂点/换源均按封顶档等比压。
            if (!kernel.IsGpu) engine.SetStageInputCap(640, 360);
            string? soc = string.IsNullOrEmpty(DeviceCaps.SoC) ? null : DeviceCaps.SoC;
            string? gpuRenderer = string.IsNullOrEmpty(DeviceCaps.GpuRenderer) ? null : DeviceCaps.GpuRenderer;
            var enhancer = new AuraAiEnhancer(); // 站实例由引擎 FrameStage 持有（站释放时统一 Dispose）
            enhancer.Initialize(socModel: soc, gpuRenderer: gpuRenderer,
                totalMemBytes: DeviceCaps.RamTotalMb * 1024L * 1024L, cpuCores: DeviceCaps.Cores, nativeKernel: kernel);
            enhancer.OnModelAssetsReady(true);
            engine.AttachFrameStage(enhancer);
            // 音频站装载（2026-12-05 音频接线班，老板令「全部落完」，电视端同步手机）：DFN3 三件 ctx
            // 随包落位后装载，失败只关音频增强（直通留痕），不挡视频 AI 站。辅助矩阵不在位=内核自生成口径。
            TaoAi.TaoAiAudioWire.TryInit(assetDir, System.IO.Path.Combine(assetDir, "deepfilter-auxiliary.bin"), nativeDir);
            WireAudioFactory();
            LastAttachNote = "装载完成";
            TaoLive.Session.SessionTrace.Sink?.Invoke("[Aura] AI 原生内核装载完成，AI 站开");
        }
        catch (System.Exception ex)
        {
            LastAttachNote = $"装载异常：{ex.Message}";
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] AI 原生内核未装载（AI 站关，帧直通引擎）：{ex.Message}");
        }
    }

    /// <summary>模型资产落位（随包口径）：把 Assets/taoai_models 清单逐个落到 FilesDir/taoai_models，
    /// 已在位且字节数一致者跳过（升级换模型按大小差异自动覆盖）。任何异常=false，AI 站关。</summary>
    private static bool TryExtractModelAssets(Context context, string assetDir)
    {
        try
        {
            string[] files =
            [
                "ifrnet.param", "ifrnet.bin",
                "realesr-animevideov3-x4.param", "realesr-animevideov3-x4.bin",
                // 音频 DFN3 三件（2026-12-05 音频接线班，老板令「全部落完」，电视端同步手机）：q8 量化上下文随包
                "enc_q8_htp.bin", "erb_dec_q8_htp.bin", "df_dec_q8_htp.bin",
            ];
            // 换装批清仓（2026-12-05 真机实锤：清单仍列已删旧模型 → assets.Open 抛异常 → 落位恒败 →
            // 内核从未装载，AI 站永关）。清单只列在装模型；历史版本落过的旧文件（flownet/int8）顺手清掉，
            // 防旧包残留占空间与误装载。
            foreach (var stale in new[] { "flownet.param", "flownet.bin", "realesr-animevideov3-x4-int8.param", "realesr-animevideov3-x4-int8.bin", "anime.table", "general.table" })
            {
                try { System.IO.File.Delete(System.IO.Path.Combine(assetDir, stale)); } catch { /* 不存在或占用=无害 */ }
            }
            System.IO.Directory.CreateDirectory(assetDir);
            var assets = context.Assets;
            if (assets == null) return false;
            foreach (var name in files)
            {
                var rel = $"taoai_models/{name}";
                var target = System.IO.Path.Combine(assetDir, name);
                // 真机实锤（2026-12-04 老板日志）：资产流不可定位，Stream.Length 抛 NotSupportedException
                // → 落位恒败 → AI 内核从未装载。长度探测改走 OpenFd（未压缩资产拿原长，快路径跳过）；
                // 拿不到（压缩资产）整读内存取长比对，同长跳过、异长整写覆盖。
                long? fdLen = null;
                try { using var fd = assets.OpenFd(rel); fdLen = fd?.Length; } catch { /* 压缩资产无 fd，走整读 */ }
                if (fdLen is long len && len > 0)
                {
                    if (System.IO.File.Exists(target) && new System.IO.FileInfo(target).Length == len) continue;
                    using var src = assets.Open(rel);
                    using var dst = System.IO.File.Create(target);
                    src.CopyTo(dst);
                    continue;
                }
                using var src2 = assets.Open(rel);
                using var ms = new System.IO.MemoryStream();
                src2.CopyTo(ms);
                if (System.IO.File.Exists(target) && new System.IO.FileInfo(target).Length == ms.Length) continue;
                System.IO.File.WriteAllBytes(target, ms.ToArray());
            }
            return true;
        }
        catch (System.Exception ex)
        {
            TaoLive.Session.SessionTrace.Sink?.Invoke($"[Aura] 模型资产落位异常：{ex.Message}");
            return false;
        }
    }
}
