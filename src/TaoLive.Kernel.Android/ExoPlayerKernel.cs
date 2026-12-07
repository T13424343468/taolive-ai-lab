using Android.Content;
using Android.OS;
using Android.Runtime;
using Android.Views;
using AndroidX.Media3.Common;
using AndroidX.Media3.Common.Audio;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Analytics;
using AndroidX.Media3.ExoPlayer.Audio;
using AndroidX.Media3.ExoPlayer.Source;
using Java.Lang;
using Java.Nio;
using TaoLive.Contracts;
using TaoLive.Foundation;
using TaoLive.Playback;
using MediaItemLiveConfiguration = AndroidX.Media3.Common.MediaItem.LiveConfiguration;

namespace TaoLive.Kernel.Android;

/// <summary>
/// 安卓内核适配：Media3/ExoPlayer 实现（老板 2026-12-01 令「ExoPlayer 回归任发动机」）。
/// 本地 NuGet 缓存实有 Xamarin.AndroidX.Media3.* 1.11.1（此前「无货」系包名误记，正确包名 Xamarin.AndroidX.Media3.*）。
/// 新写不复用 vc183 内核代码（加速令「不要用代码」）；HEVC 走设备硬解（ExoPlayer 由 MediaCodec 选路），
/// 解码失败经 OnPlayerError 归因（解码类错误名归为解码能力问题，不与网络故障混报）。
/// 自定义请求头（Referer/UA）经 DefaultHttpDataSource.Factory 落地——MediaPlayer 的头通道缺口在此补齐。
/// 线程口径（真机 2026-12-01 实锤）：ExoPlayer 全部操作必须在创建线程（主 Looper）调用，
/// 会话层从后台线程进 LoadAsync——内核统一投递主线程执行，读数经主线程快照回传。
/// 对帧切换（老板 12-02 令「所有内部机制切换都按对帧口径」）：第二实例离屏解码到首帧
/// （解码器热、帧已到手）才激活换屏接棒——自动换备源与无感切回同走此路，不黑屏不转圈。
/// 引擎挂点（AI 版基线纠偏批 2026-12-03，老板令「拿历史版本去做」）：宿主注入 VideoSinkFactory 时，
/// 解码输出经引擎管线（AI 优化→音画质收尾→上屏）；工厂未注入/挂点失败/失活=直出，播放永不被引擎挡住。
/// </summary>
public sealed class ExoPlayerKernel : KernelBase, IPlayerKernel, IPlayerKernelExtensions, IPreloadCapableKernel, IPlaybackSpeedKernel, IPositionSeekKernel, IDecoderCapacity, IVideoSinkDiagnostics
{
    private readonly Context _context;
    private readonly Handler _main = new Handler(Looper.MainLooper!);
    private IExoPlayer? _player;
    private readonly object _lock = new();
    private KernelState _state = KernelState.Idle;
    private BufferConfig _config = new();
    private Forwarder? _forwarder;
    private SegmentLoadForwarder? _segmentForwarder; // 取片监听桥随源装配（老板 2026-12-02 令「逐片爬升」），换源重建
    private readonly FrameTickForwarder _frameTickForwarder; // 帧脉冲桥随内核装配一次（vc189，老线 vc76 口径），Play 全程复用
    private DateTimeOffset _lastTickRaised; // 10Hz 节流账（渲染线程顺序回调，免锁）
    private IntPtr _surfaceHandle;
    private IReadOnlyDictionary<string, string>? _headers;
    private long _bufferedMsSnapshot; // 主线程快照：读数经主线程刷新，后台线程读缓存值
    private bool _hasReadingSnapshot = true; // 读数通道账（三备弱灌判定口径）：快照是否来自真实读数
    private long _positionPdtMsSnapshot; // 播放位置绝对时刻快照（历元毫秒；0=无 PDT 或未就绪）——对帧对准锚点
    private int _pendingSeekMode; // 对帧寻位挂账（对帧精度批）：0=无 1=窗口偏移 2=位置回退
    private long _pendingSeekMs;  // 对帧寻位挂账数值（毫秒）

    // 对帧切换预装载账（老板 12-02 令）：第二实例离屏解码，首帧到手才激活换屏
    private IExoPlayer? _prePlayer;
    private Forwarder? _preForwarder;
    private global::Android.Graphics.SurfaceTexture? _preTexture;
    private global::Android.Views.Surface? _preSurface;
    private TaskCompletionSource<bool>? _preReadyTcs;   // 预装载就绪账：首帧=true / 失败=false

    public ExoPlayerKernel(Context context)
    {
        _context = context;
        _frameTickForwarder = new FrameTickForwarder(this);
    }

    /// <summary>音轨诊断打点（老板 2026-12-03 23:3x 令「部分源出画不出音找软件自身问题」）：
    /// 轨道变化即上报音轨状态——声明了几路音轨、编码是什么、是否选中。归因口径：
    /// 声明 0 路=源本身无音轨；声明≥1 路但选中 0 路=本机解码器不支持（Media3 静默跳过不报错，
    /// 表现即出画不出音）；选中 1 路=软件侧正常，问题在源/网络。</summary>
    public event Action<string>? AudioTrackDiag;

    internal void RaiseAudioTrackDiag(string status)
    {
        try { AudioTrackDiag?.Invoke(status); } catch { /* 打点不致命 */ }
    }

    public override Task LoadCoreAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        _headers = headers;
        // 全程主线程：释放旧实例→建新实例→挂面→挂 MediaItem→Prepare（真机 IllegalStateException 修法）
        _main.Post(() =>
        {
            try
            {
                ReleasePreload();   // 换台/重装优先弃预装载：新装载取代在途切回，防双实例打架
                ReleasePlayer();
                ClearPendingSeek();   // 新装载清旧寻位账（对帧精度批）：对准装载在装载后再挂新账
                var forwarder = new Forwarder(this);
                _forwarder = forwarder;

                var player = BuildConfiguredPlayer(headers);
                player.AddListener(forwarder);
                // 逐片爬升接线（老板 2026-12-02 令「每一次爬升先过智能判断闸」）：媒体块取完即上报端壳，
                // 端壳过闸尝试升一档（下一片生效）；清单/密钥等非媒体装载不上报
                _segmentForwarder = new SegmentLoadForwarder(this);
                player.AddAnalyticsListener(_segmentForwarder);
                // 帧脉冲接线（vc189，真机「出音不出画」根因）：视频帧真上屏才有节拍，
                // 遮罩撤牌/零帧守卫/帧活账全靠它——漏接则画面在播而遮罩永挂
                player.SetVideoFrameMetadataListener(_frameTickForwarder);
                if (_surfaceHandle != IntPtr.Zero)
                {
                    var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(_surfaceHandle, JniHandleOwnership.DoNotTransfer);
                    // 引擎挂点（AI 版基线纠偏批）：工厂在班=解码输出经引擎管线；挂不上=直出，播放永不被引擎挡
                    try { if (surface is not null && !AttachViaEngine(player, surface, _surfaceHandle)) player.SetVideoSurface(surface); }
                    catch { if (surface is not null) player.SetVideoSurface(surface); }
                }
                _player = player;

                // 码率上限跨实例重放（老板 12-03 令「静默重连从最低档重走升档」）：装载=重建播放器实例，
                // 端壳此前套的上限随旧实例丢失——这里把最近一次套用的上限重放到新实例，重连不裸奔
                ApplyMaxVideoBitrateCore(player, _appliedMaxBitrateBps);

                player.SetMediaItem(BuildMediaItem(url));
                player.Prepare();
                SetState(KernelState.Buffering);
            }
            catch (System.Exception ex)
            {
                SetState(KernelState.Error);
                RaiseError(Contracts.ErrorCode.Internal, $"ExoPlayer load failed: {ex.Message}");
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>按当前配置建播放器实例（主实例/预装载第二实例共用一套口径）：
    /// 请求头通道+缓冲三档+内存软顶，与 LoadCoreAsync 原实现逐行同口径。</summary>
    private IExoPlayer BuildConfiguredPlayer(IReadOnlyDictionary<string, string>? headers)
    {
        // 步进式 setter（绑定空性标注下链式触发 CS8602，拆步落局部变量消除，同旧口径）
        var httpFactory = new DefaultHttpDataSource.Factory();
        httpFactory.SetAllowCrossProtocolRedirects(true);
        if (headers is not null)
        {
            if (headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua))
                httpFactory.SetUserAgent(ua);
            if (headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer))
                httpFactory.SetDefaultRequestProperties(new Dictionary<string, string> { ["Referer"] = referer });
        }

        var loadBuilder = new DefaultLoadControl.Builder();
        // 「不限制」档（老板 2026-12-02 定稿）：上限哨兵 0 → LoadControl 上限放开 int.MaxValue，
        // 另设内存软顶（约可用内存 1/4，setTargetBufferBytes）兜底防内存无界
        var maxBufferMs = _config.MaxBufferMs == 0
            ? int.MaxValue
            : (int)System.Math.Min(_config.MaxBufferMs, int.MaxValue);
        loadBuilder.SetBufferDurationsMs(
            /* minBufferMs */ (int)System.Math.Min(_config.OngoingWatermarkMs, int.MaxValue),
            /* maxBufferMs */ maxBufferMs,
            /* bufferForPlaybackMs */ (int)System.Math.Min(_config.StartPlaybackWatermarkMs, int.MaxValue),
            /* bufferForPlaybackAfterRebufferMs */ (int)System.Math.Min(_config.OngoingWatermarkMs, int.MaxValue));
        if (_config.MaxBufferMs == 0)
        {
            var am = (global::Android.App.ActivityManager?)_context.GetSystemService(global::Android.Content.Context.ActivityService);
            if (am is not null)
            {
                var mi = new global::Android.App.ActivityManager.MemoryInfo();
                am.GetMemoryInfo(mi);
                var softCapBytes = (int)System.Math.Min(mi.TotalMem / 4, int.MaxValue); // 内存软顶：约可用内存 1/4
                loadBuilder.SetTargetBufferBytes(softCapBytes);
            }
        }

        var builder = new ExoPlayerBuilder(_context);
        // 解码器回退兜底（老板 2026-12-03 23:3x 令「出画不出音找软件自身问题」）：
        // 设备有多个可用解码器时允许回退，减少硬解不支持导致的静默无声
        var renderers = new AuraRenderersFactory(_context);
        renderers.SetEnableDecoderFallback(true);
        builder.SetRenderersFactory(renderers);
        builder.SetLoadControl(loadBuilder.Build()!);
        builder.SetMediaSourceFactory(new DefaultMediaSourceFactory(httpFactory));
        return builder.Build()!;
    }

    /// <summary>音频感知渲染器工厂（2026-12-05 音频接线班）：重写 BuildAudioSink 注入音频处理器链。
    /// Media3 1.11.1 绑定实锤（反射核对 2026-12-05）：DefaultRenderersFactory 无 SetAudioProcessors
    /// （断言清单 C1 原口径有误，已按实际绑定修正）——正确挂点=BuildAudioSink 虚方法 +
    /// DefaultAudioSink.Builder.SetAudioProcessors(IAudioProcessor[])。工厂未注入=走基类原路（零差异）。</summary>
    private sealed class AuraRenderersFactory : DefaultRenderersFactory
    {
        public AuraRenderersFactory(Context context) : base(context) { }

        protected override IAudioSink? BuildAudioSink(Context? context, bool enableFloatOutput, bool enableAudioTrackPlaybackParams)
        {
            global::AndroidX.Media3.Common.Audio.IAudioProcessor? processor = null;
            try
            {
                processor = AudioProcessorFactory?.Invoke();
            }
            catch (System.Exception)
            {
                // 工厂异常=AI 降噪摘除，闸门照挂（音画同出令不因降噪故障失效）
            }
            // 音画同出闸门（老板 2026-12-05 15:0x 令「音画要同出，先出的就等着」）：
            // 闸门恒在班——画面首帧上屏前音频出静音（时间线照走，画面就绪即同出），
            // 上限 5 秒防画面通路故障时音频被无限扣住。AI 处理器在闸门后级（先闸后降噪）。
            var chain = new System.Collections.Generic.List<global::AndroidX.Media3.Common.Audio.IAudioProcessor>
                {
                    // 闸门放行条件（2026-12-05 16:5x 真机实锤「能出画但不出音」）：直出态（引擎挂点不在班）
                    // 无人回写首帧上屏账，宿主查询恒假=音频被永久扣死。直出=画面本就不经引擎，音频必须放行；
                    // 挂点在班才等首帧上屏账（音画同出令只约束经引擎的画面）。
                    new AudioGateProcessor(() => !EngineSinkAttached || (AudioGateQuery?.Invoke() ?? true))
                };
            if (processor is not null) chain.Add(processor);
            // 基类原路复刻（float 输出旗）+ 处理器链注入：AI 降噪在 sink 前级生效。
            // Builder() 无参构造与 SetEnableAudioTrackPlaybackParams 均已废弃（绑定实锤 2026-12-05）：
            // 按新口径带 Context 构造；播放参数旗废弃后由 sink 内部默认口径接管（基类同此路径）。
            var sinkBuilder = new DefaultAudioSink.Builder(context!);
            if (enableFloatOutput) sinkBuilder.SetEnableFloatOutput(true);
            _ = sinkBuilder.SetAudioProcessors(chain.ToArray());
            return sinkBuilder.Build()!;
        }
    }

    /// <summary>音频闸门放行查询（12-05 音画同出令）：宿主接线层注入——返回真=画面首帧已上屏，音频放行；
    /// 空=无画面账（引擎关/直出），不扣音。闸门处理器随取。</summary>
    public static Func<bool>? AudioGateQuery;

    /// <summary>内核日志镜像口（2026-12-05 17:0x 埋点令）：端壳接线到会话日志流——内核原走 logcat，
    /// 老板贴的日志流里看不见=埋点白埋。接线后内核关键沿（挂面/闸门）与 [Aura] 同流可串时间线。</summary>
    public static Action<string>? TraceSink;

    private static void Trace(string msg)
    {
        global::Android.Util.Log.Info("TaoLive", msg);
        try { TraceSink?.Invoke(msg); } catch { }
    }

    /// <summary>引擎挂点在班镜像（2026-12-05 16:5x 埋点批）：挂上沿置真、摘除沿置假。
    /// 音频闸门据此判直出态——直出无人回写首帧账，闸门必须放行（防「能出画但不出音」）。</summary>
    private static bool EngineSinkAttached;

    /// <summary>音频闸门处理器（12-05 音画同出令）：画面首帧上屏前输出静音（等长 PCM 全零，
    /// 时间线照走不堵解码），上屏后原样直通。放行条件=AudioGateQuery 返回真（宿主接引擎首帧账），
    /// 无上限无旋钮（12-05 15:2x 老板令「不用加旋钮 实际上也不需要上限 如果单出毫无意义 必须同出」）：
    /// 画面不出音频就一直静音等，单出即哑。
    /// 实例随播放器走：新会话新实例=闸门重新关（换台音画重新同出）。
    /// 放行查询构造期注入（2026-12-05 16:5x）：内核实例侧组合「直出放行 + 宿主首帧账」，
    /// 直出态（引擎挂点不在班）不扣音——首帧账只有引擎挂点会回写，直出等它=永久哑音。</summary>
    private sealed class AudioGateProcessor(Func<bool> gateOpen) : BaseAudioProcessor
    {
        private bool _opened;
        private readonly long _bornMs = System.Environment.TickCount64;
        private int _queueCount;   // 放行后进账计数（音频账采样节拍）
        private int _peakLogged;   // 音频账条数封顶（防刷屏）

        protected override AudioProcessorAudioFormat OnConfigure(AudioProcessorAudioFormat? inputAudioFormat)
            => inputAudioFormat ?? throw new ArgumentNullException(nameof(inputAudioFormat)); // 同规格进出（闸门不改格式）

        public override void QueueInput(ByteBuffer? input)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));
            int shorts = input.AsShortBuffer().Remaining();
            if (shorts == 0)
            {
                // 空轮询早退（12-07 崩溃根因修复）：EMPTY 哨兵进账只交回空出，不拷贝不写零——
                // ReplaceOutputBuffer(0) 返回同一 EMPTY 哨兵，Put 自身即 IllegalArgumentException 自拷崩溃。
                ReplaceOutputBuffer(0);
                return;
            }
            bool open = gateOpen(); // 直出放行 + 宿主首帧账（构造期注入，见类注）
            if (open && !_opened)
            {
                _opened = true;
                Trace($"[Kernel] 音频闸门开：等 {System.Environment.TickCount64 - _bornMs}ms（音画同出放行）");
            }

            // 音频输入峰值账（2026-12-05 17:1x 令「音一直不出」定案用）：闸门开仍无声只有两假说——
            // 源音频本身无声（峰值=0）或下游链吃声（峰值>0 却听不见）。每 100 次进账采一次峰值，
            // 封顶 20 条；峰值=0 实锤源侧，>0 实锤我们链路，不再猜。
            if (_opened && _peakLogged < 20 && ++_queueCount % 100 == 0)
            {
                short peak = 0;
                var view = input.AsShortBuffer();
                int n = System.Math.Min(view.Remaining(), 4800);
                for (int i = 0; i < n; i++) { var v = System.Math.Abs((int)view.Get(i)); if (v > peak) peak = (short)v; }
                if (peak > 0 || _peakLogged < 6) // 全零也记前 6 条（源无声实锤），有声记满 20 条
                {
                    _peakLogged++;
                    Trace($"[Kernel] 音频账#{_peakLogged}：输入峰值={peak}（0=源无声，闸门后原样直通）");
                }
            }

            var outBuf = ReplaceOutputBuffer(shorts * 2)!;
            if (open)
            {
                outBuf.Put(input); // 直通：原样拷出（Put 推进父 position，input 被消费，契约口径）
                outBuf.Flip(); // 写完 Flip（媒体库契约）：不 Flip 则 getOutput 读不到=静音
                return;
            }
            // 闸关：输出等长静音（时间线照走，画面就绪即同出）；输入必须吃干（AudioProcessor 契约：
            // 处理器返回时输入须消费完，不消费=下游缓冲错位/异常）
            if (_zeros.Length < shorts) _zeros = new short[shorts];
            outBuf.Order(Java.Nio.ByteOrder.NativeOrder()!)!.AsShortBuffer().Put(_zeros, 0, shorts);
            outBuf.Position(shorts * 2); // 视图写只推进视图 position，先同步父 position 再 Flip
            outBuf.Flip();
            input.Position(input.Limit());
        }

        private short[] _zeros = new short[4096]; // 静音吐出暂存（按需扩）
    }

    /// <summary>按流地址建 MediaItem（HLS 显式 MIME，旧线 vc183 纪律）：主装载/预装载共用。</summary>
    private static MediaItem BuildMediaItem(string url)
    {
        var mediaItemBuilder = new MediaItem.Builder();
        mediaItemBuilder.SetUri(url);
        mediaItemBuilder.SetLiveConfiguration(new MediaItemLiveConfiguration.Builder().Build());
        // HLS 显式 MIME（旧线 vc183 纪律）：清单地址以 .m3u8 结尾时不再依赖嗅探，
        // 避免 CDN 返回非典型 Content-Type 时误判容器格式
        if (url.EndsWith(".m3u8", System.StringComparison.OrdinalIgnoreCase))
            mediaItemBuilder.SetMimeType(MimeTypes.ApplicationM3u8);
        return mediaItemBuilder.Build() ?? throw new InvalidOperationException("MediaItem build returned null");
    }

    // ============ 对帧切换预装载（老板 12-02 令「所有内部机制切换都按对帧口径」） ============

    /// <summary>后台预装载：第二实例挂离屏解码面（SurfaceTexture）装载到首帧——解码器热、帧已到手，
    /// 不占真输出面、不向会话层报事件（Forwarder.IsPreload 改道）。返回 true=已取到画可激活。</summary>
    public Task<bool> PreloadAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => tcs.TrySetResult(false));
        _main.Post(() =>
        {
            try
            {
                ReleasePreload();   // 幂等：在途预装载先弃
                _preReadyTcs = tcs;
                var forwarder = new Forwarder(this) { IsPreload = true };
                _preForwarder = forwarder;

                var player = BuildConfiguredPlayer(headers);
                player.AddListener(forwarder);
                // 离屏解码面：帧渲染进 SurfaceTexture 证明「已取到画」，真输出面仍归主实例
                var texture = new global::Android.Graphics.SurfaceTexture(0);
                var surface = new global::Android.Views.Surface(texture);
                player.SetVideoSurface(surface);
                player.SetMediaItem(BuildMediaItem(url));
                player.Prepare();
                _prePlayer = player;
                _preTexture = texture;
                _preSurface = surface;
            }
            catch (System.Exception)
            {
                tcs.TrySetResult(false);   // 建实例失败：预装载不成立，交会话层降级
            }
        });
        return tcs.Task;
    }

    /// <summary>激活预装载实例（对帧换屏）：新实例接真输出面接棒，旧实例随后退——
    /// 解码器已热，画面无缝续上。无在途预装载返回 false。</summary>
    public Task<bool> ActivatePreloadedAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _main.Post(() =>
        {
            try
            {
                var pre = _prePlayer;
                if (pre is null) { tcs.TrySetResult(false); return; }
                // 旧实例先退场（摘面→释放，防旧实例错误沿进会话）；随后新实例接真面
                ReleasePlayer();
                if (_surfaceHandle != IntPtr.Zero)
                {
                    var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(_surfaceHandle, JniHandleOwnership.DoNotTransfer);
                    // 引擎挂点（AI 版基线纠偏批）：换屏接棒同走引擎判断，挂不上=直出
                    try { if (surface is not null && !AttachViaEngine(pre, surface, _surfaceHandle)) pre.SetVideoSurface(surface); }
                    catch { if (surface is not null) pre.SetVideoSurface(surface); }
                }
                pre.Play();
                _player = pre;
                _forwarder = _preForwarder;
                if (_preForwarder is { } f) f.IsPreload = false;   // 转正：事件恢复进会话
                _prePlayer = null;
                _preForwarder = null;
                _preReadyTcs = null;
                DisposePreSurface();
                SetState(KernelState.Playing);
                tcs.TrySetResult(true);
            }
            catch (System.Exception)
            {
                tcs.TrySetResult(false);
            }
        });
        return tcs.Task;
    }

    /// <summary>弃预装载：切回取消/超时/换台时释放第二实例，幂等无害。</summary>
    public Task DiscardPreloadedAsync()
    {
        _main.Post(() => { try { ReleasePreload(); } catch { } });
        return Task.CompletedTask;
    }

    /// <summary>变速追帧口（静默重连极致化批，老板 2026-12-03 拍板 C）：Media3 PlaybackParameters
    /// 落地，音调固定 1.0（时间拉伸不改音高，直播追帧不尖声）。无实例返回 false，会话层记账降级。</summary>
    public Task<bool> SetSpeedAsync(float speed, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _main.Post(() =>
        {
            try
            {
                var p = _player;
                if (p is null) { tcs.TrySetResult(false); return; }
                p.PlaybackParameters = new PlaybackParameters(speed, 1.0f);
                tcs.TrySetResult(true);
            }
            catch { tcs.TrySetResult(false); }
        });
        return tcs.Task;
    }

    /// <summary>预装载首帧沿（Forwarder 改道入口）：帧已到手，就绪账置真。</summary>
    internal void OnPreloadFirstFrame() => _preReadyTcs?.TrySetResult(true);

    // —— 对帧寻位（对帧精度批 2026-12-04，老板令「进来对准，秒内」）———————————————————
    // 换屏/重连/换线后按旧播放位置寻位：时间轴未就绪先挂账，就绪沿自动落位，落位失败不致命。

    /// <summary>窗口内绝对寻位：偏移相对当前清单窗口头。喂水窗口头已按 PDT 裁到目标段时，
    /// 偏移即段内微调（亚秒级）；未就绪挂账等就绪沿。</summary>
    public Task SeekToWindowOffsetAsync(long offsetMs, CancellationToken ct)
    {
        _pendingSeekMode = 1;
        _pendingSeekMs = System.Math.Max(0, offsetMs);
        _main.Post(() => { try { ApplyPendingSeek(); } catch { /* 寻位失败保持现状位置 */ } });
        return Task.CompletedTask;
    }

    /// <summary>从当前播放位置回退：未就绪挂账，就绪沿按当时位置落位（直播窗口头钳制）。</summary>
    public Task SeekBackAsync(long backMs, CancellationToken ct)
    {
        _pendingSeekMode = 2;
        _pendingSeekMs = System.Math.Max(0, backMs);
        _main.Post(() => { try { ApplyPendingSeek(); } catch { /* 寻位失败保持现状位置 */ } });
        return Task.CompletedTask;
    }

    /// <summary>清对帧寻位挂账（新装载/停机沿调用）：换台等非对准装载不带旧寻位账。</summary>
    private void ClearPendingSeek()
    {
        _pendingSeekMode = 0;
        _pendingSeekMs = 0;
    }

    /// <summary>落位挂账寻位（主线程）：窗口偏移按清单窗口头直接落；位置回退按当时播放位置落。
    /// 位置未就绪（TIME_UNSET）保留挂账等下次就绪沿；落位即清账，失败也清账不重试（现状位置兜底）。</summary>
    private void ApplyPendingSeek()
    {
        var p = _player;
        var mode = _pendingSeekMode;
        var val = _pendingSeekMs;
        if (p is null || mode == 0) return;
        try
        {
            if (mode == 1)
            {
                p.SeekTo(System.Math.Max(0, val));   // 越界由播放器按可寻窗口钳制
            }
            else
            {
                var pos = p.CurrentPosition;
                if (pos < 0) return;   // 未就绪：保留挂账等就绪沿
                p.SeekTo(System.Math.Max(0, pos - val));
            }
        }
        catch { /* 寻位失败保持现状位置 */ }
        ClearPendingSeek();
    }


    /// <summary>预装载失败沿（Forwarder 改道入口）：装载/解码失败，就绪账置假，会话层降级。</summary>
    internal void OnPreloadFailed() => _preReadyTcs?.TrySetResult(false);

    private void DisposePreSurface()
    {
        try { _preSurface?.Release(); } catch { }
        try { _preTexture?.Release(); } catch { }
        _preSurface = null;
        _preTexture = null;
    }

    /// <summary>释放预装载实例（幂等）：预装载期事件已改道，释放不进会话。</summary>
    private void ReleasePreload()
    {
        if (_prePlayer is null) return;
        try { _prePlayer.Release(); } catch { }
        _prePlayer = null;
        _preForwarder = null;
        _preReadyTcs = null;
        DisposePreSurface();
    }

    public override Task PlayAsync(CancellationToken ct)
    {
        _main.Post(() => { try { _player?.Play(); SetState(KernelState.Playing); } catch { } });
        return Task.CompletedTask;
    }

    public override Task PauseAsync(CancellationToken ct)
    {
        _main.Post(() => { try { _player?.Pause(); SetState(KernelState.Paused); } catch { } });
        return Task.CompletedTask;
    }

    public override Task StopAsync(CancellationToken ct)
    {
        _main.Post(() => { try { ReleasePlayer(); SetState(KernelState.Idle); } catch { } });
        return Task.CompletedTask;
    }

    public override Task<KernelState> GetStateAsync(CancellationToken ct) => Task.FromResult(_state);

    public override Task<BufferStats> GetBufferStatsAsync(CancellationToken ct)
    {
        // 老板令 12-02 21:52「读数要真的」：快照每次取数实时刷新，稳态播放不再冻结旧值。
        // Player 须主线程访问：派主线程同步刷新后回读快照（超时按旧快照走，不阻塞取数）。
        if (!ct.IsCancellationRequested)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _main.Post(() =>
            {
                try { RefreshBufferedSnapshot(); }
                catch { /* 刷新失败按旧快照走 */ }
                finally { done.TrySetResult(true); }
            });
            try { done.Task.Wait(TimeSpan.FromMilliseconds(50)); }
            catch { /* 等待失败按旧快照走 */ }
        }
        return Task.FromResult(SnapshotStats());
    }

    private BufferStats SnapshotStats()
    {
        var pdt = Volatile.Read(ref _positionPdtMsSnapshot);
        return new BufferStats()
        {
            BufferedDurationMs = Volatile.Read(ref _bufferedMsSnapshot),
            BufferedBytes = 0, // Media3 不直接给字节数；抖动检测走毫秒水位
            ThroughputBytesPerSecond = -1,
            HasReading = Volatile.Read(ref _hasReadingSnapshot),   // 三备弱灌判定：未上报不判，上报真实 0 判
            PositionPdtMs = pdt > 0 ? pdt : null,   // 对帧对准锚点：0=清单无 PDT 或未就绪
        };
    }

    /// <summary>解码器并发上限（三备机型降级判据）：系统视频解码器 maxSupportedInstances 探得；
    /// 探不到按 3 兜底（方案档五.4 口径）。</summary>
    public int DecoderInstanceCap
    {
        get
        {
            try
            {
                var list = new global::Android.Media.MediaCodecList(global::Android.Media.MediaCodecListKind.RegularCodecs);
                int cap = 0;
                foreach (var info in list.GetCodecInfos() ?? Array.Empty<global::Android.Media.MediaCodecInfo>())
                {
                    if (info.IsEncoder) continue;
                    var types = info.GetSupportedTypes() ?? Array.Empty<string>();
                    var key = types.FirstOrDefault(t => string.Equals(t, "video/avc", StringComparison.OrdinalIgnoreCase))
                        ?? types.FirstOrDefault(t => string.Equals(t, "video/hevc", StringComparison.OrdinalIgnoreCase));
                    if (key is null) continue;
                    var c = info.GetCapabilitiesForType(key)?.MaxSupportedInstances ?? 0;
                    if (c > cap) cap = c;
                }
                return cap > 0 ? cap : 3;
            }
            catch { return 3; }   // 探不到按三备兜底，运行时创建失败再降级
        }
    }

    public Task SetBufferConfigAsync(BufferConfig config, CancellationToken ct)
    {
        _config = config; // 生效于下次 LoadCore 重建（LoadControl 不可热改，口径如实记账）
        return Task.CompletedTask;
    }

    public Task SetTrackAsync(TrackSelection selection, CancellationToken ct)
    {
        // 字幕/音轨选路真实现（老板 2026-12-02 令接线）：Media3 TrackSelectionParameters 落地；
        // 界面侧暂隐藏（多数直播源无可选轨），预留通道先接通
        _main.Post(() =>
        {
            try
            {
                if (_player is null) return;
                var p = _player.TrackSelectionParameters?.BuildUpon() ?? new TrackSelectionParameters.Builder();
                // 音轨/字幕偏好经参数面表达（Media3 无按 id 直选原语，走偏好通道）
                if (!string.IsNullOrEmpty(selection.AudioTrackId)) p.SetPreferredAudioLanguage(selection.AudioTrackId);
                if (!string.IsNullOrEmpty(selection.SubtitleTrackId)) p.SetPreferredTextLanguage(selection.SubtitleTrackId);
                _player.TrackSelectionParameters = p.Build();
            }
            catch { /* 选路失败不致命，保持原轨 */ }
        });
        return Task.CompletedTask;
    }

    /// <summary>码率上限落内核（老板 2026-12-02 令「按源设置」）：TrackSelectionParameters.setMaxVideoBitrate；
    /// null=回智能（清上限）。生效于下次轨道重选，装载后调用即全程有效。
    /// 上限同时记账（_appliedMaxBitrateBps），装载重建播放器实例时重放（老板 12-03 令）。</summary>
    public void ApplyMaxVideoBitrate(long? maxVideoBitrate)
    {
        _appliedMaxBitrateBps = maxVideoBitrate;   // 记账：跨播放器实例重建重放
        _main.Post(() =>
        {
            try
            {
                if (_player is null) return;
                ApplyMaxVideoBitrateCore(_player, maxVideoBitrate);
            }
            catch { /* 参数面失败保持原状 */ }
        });
    }

    private long? _appliedMaxBitrateBps;   // 最近一次套用的码率上限（跨实例重放账）

    private static void ApplyMaxVideoBitrateCore(IExoPlayer player, long? maxVideoBitrate)
    {
        var p = player.TrackSelectionParameters?.BuildUpon() ?? new TrackSelectionParameters.Builder();
        if (maxVideoBitrate is { } cap) p.SetMaxVideoBitrate((int)System.Math.Min(cap, int.MaxValue));
        else p.SetMaxVideoBitrate(int.MaxValue); // 智能=不设上限，降档逻辑交智能账
        player.TrackSelectionParameters = p.Build();
    }

    /// <summary>首帧兜底查询（老板 2026-12-02 令）：OnVideoSizeChanged 漏报时首帧沿直接读播放器宽高补报。</summary>
    internal void RaiseVideoSizeFallback()
    {
        try
        {
            var vs = _player?.VideoSize;
            if (vs is { } size && size.Width > 0 && size.Height > 0) RaiseVideoSize(size.Width, size.Height);
        }
        catch { /* 读不到即不报，端壳按 16:9 回落 */ }
    }

    /// <summary>接输出面：传入 Surface 句柄（壳层持有所有权，不转移）；起播前挂面，换台重挂不重建设置。</summary>
    public Task AttachSurfaceAsync(IntPtr surfaceHandle)
    {
        _surfaceHandle = surfaceHandle;
        _main.Post(() =>
        {
            try
            {
                if (_player is not null && surfaceHandle != IntPtr.Zero)
                {
                    var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(surfaceHandle, JniHandleOwnership.DoNotTransfer);
                    // 引擎挂点（AI 版基线纠偏批）：引擎开=解码输出经引擎管线；关/挂不上=直出（现状口径）
                    if (surface is not null && !AttachViaEngine(_player, surface, surfaceHandle))
                        _player.SetVideoSurface(surface);
                }
            }
            catch { /* 挂面失败走错误沿自救 */ }
        });
        return Task.CompletedTask;
    }

    /// <summary>摘输出面：换源/换台/退出前必调，防黑屏花屏。重复 detach 无害。</summary>
    public Task DetachSurfaceAsync()
    {
        _surfaceHandle = IntPtr.Zero;
        _main.Post(() =>
        {
            try { _engineSink?.SetOutputSurface(null); } catch { } // 引擎挂点：暂停输出保留最后帧（不拆挂点待复挂）
            try { _player?.ClearVideoSurface(); } catch { }
        });
        return Task.CompletedTask;
    }

    private void SetState(KernelState s) => _state = s;

    private void ReleasePlayer()
    {
        if (_player is null) return;
        RetireEngineSink("内核释放"); // 引擎挂点（AI 版基线纠偏批）：停机拆挂点（GL 线程退场），下次挂面按新面重建
        ClearPendingSeek();   // 对帧寻位挂账随实例退场清账（对帧精度批）：停机不带旧寻位
        try { _player.ClearVideoFrameMetadataListener(null); } catch { }
        try { _player.ClearVideoSurface(); } catch { }
        try { _player.Release(); } catch { }
        _player = null;
        _forwarder = null;
    }

    // —— 引擎挂点（AI 版基线纠偏批 2026-12-03，老板令「拿历史版本去做」）———————————————————
    // 管线次序（老板 2026-12-03 拍板）：解码 → AI 优化（引擎内）→ 音画质引擎收尾 → 上屏；
    // 引擎开=解码器配引擎中间面（不允许直出必须走引擎）；引擎/AI 任何异常只跳站，
    // 帧照常走完管线，播放永不被挡（稳定性红线）。自旧仓 ExoPlayerPlayer 同口径移植。

    /// <summary>视频挂点工厂（宿主注入；null=引擎关=直出，现状口径）。工厂返回 null 或抛异常=直出，播放永不被引擎挡住。</summary>
    public static Func<global::Android.Views.Surface, IEngineVideoSink?>? VideoSinkFactory { get; set; }

    /// <summary>音频处理器工厂（2026-12-05 音频接线班，老板令「全部落完」）：宿主注入时解码音频经处理器链
    /// （AI 降噪增强）；null=不注入=零开销直通（现状口径）。依赖倒置同 VideoSinkFactory：内核只认 Media3
    /// IAudioProcessor 接口不认 AI 实现。工厂抛异常按直通口径（播放永不被挡）。</summary>
    public static Func<global::AndroidX.Media3.Common.Audio.IAudioProcessor>? AudioProcessorFactory { get; set; }

    /// <summary>挂点心跳失明阈值（毫秒）：渲染线程活着每轮 ≤100ms 必刷心跳；超此值=线程挂起，摘引擎回直出（R1）。</summary>
    private const long EngineSinkStaleMs = 5000;

    /// <summary>AI 推理在班期心跳失明阈值（毫秒）（2138 班甲）：整帧直进后单帧推理可达秒级（首帧含 Vulkan
    /// 编译+大分配，CPU 回退机达数十秒），属「忙」非「死」——在班期按放宽线判挂起，仍保留真挂起兜底。</summary>
    private const long EngineSinkStaleStageMs = 120000;

    /// <summary>挂点探针轮询节拍（毫秒），与失明阈值同量级。</summary>
    private const long EngineProbeIntervalMs = 5000;

    private IEngineVideoSink? _engineSink;   // 引擎挂点：开=解码输出经引擎管线
    private global::Android.Views.Surface? _engineSinkTarget; // 挂点当前目标面（同面复用，避免换台反复拆建 GL 管线）
    private bool _engineProbeScheduled;      // 探针在班账（自终止轮询）
    private string? _lastDetachReason;       // 最近摘引擎原因（诊断读数，老板 2026-12-04 拍板口径）
    private bool _engineRetryScheduled;      // 直出态重试在班账（帧恢复沿重挂：兜底直出后周期重试回归）
    // 进水断流重挂账（2026-12-05 真机黑屏+帧差恒 0 实锤）：断流=解码器输出面没跟住挂点，重挂=把解码器
    // 重新指到新挂点进水面。连续 3 次断流重挂仍断（源真死/解码器级故障）即停手交源侧守卫递进，防拆建空转。
    private int _starveRetireStreak;
    private long _sinkAttachedAtMs;          // 当前挂点挂上时刻（健康满 30 秒清断流账）
    // 同面判据改句柄比对（2026-12-05 16:07 真机日志实锤）：挂面沿每次 GetObject 都是新 JNI 包装，
    // Surface 不重写 equals → 包装 Equals 恒 false → sameFace 恒不成立 → 每次挂面都拆旧建新；
    // 旧挂点渲染线程正跑秒级 AI 推理时退场 Dispose 等不满（join 1s 超时），旧 EGL 出口面还占着
    // 壳层面的生产者槽位，新挂点首拍 SwapBuffers 必败 0x300D=黑屏。改比句柄（壳层传入的原始标识），
    // 同一面复用挂点不拆建，拆建只发生在真换面时。
    private IntPtr _engineSinkTargetHandle;

    /// <summary>经引擎挂解码输出：成功=true（解码器配引擎中间面）；false=直出。任何异常只落台账不外抛。</summary>
    private bool AttachViaEngine(IExoPlayer player, global::Android.Views.Surface target, IntPtr targetHandle)
    {
        var factory = VideoSinkFactory;
        if (factory is null) return false;
        try
        {
            if (_engineSink is { } existing)
            {
                bool sameFace = _engineSinkTargetHandle != IntPtr.Zero && _engineSinkTargetHandle == targetHandle;
                // 进水断流算不健在（2026-12-05 实锤）：收到过帧再断 10 秒=解码器没跟住本挂点，
                // 复用只会继续读旧帧冻屏——退场按新面重建，解码器重新指到新挂点进水面。
                bool alive = !existing.IsFailed && !existing.IsInputStarved
                    && existing.HeartbeatAgeMs <= (existing.StageBusy ? EngineSinkStaleStageMs : EngineSinkStaleMs);
                if (sameFace && alive)
                {
                    Trace($"[Kernel] 挂面复用（同面健在，心跳 {existing.HeartbeatAgeMs}ms）");
                    player.SetVideoSurface(existing.InputSurface);
                    return true;
                }
                Trace($"[Kernel] 挂面重建：{(existing.IsInputStarved ? "进水断流" : existing.IsFailed ? "挂点失活" : "换面")}，旧挂点退场重建");
                RetireEngineSink("换面重建"); // 失活/换面：旧挂点退场，按新面重建
            }
            var created = factory(target);
            if (created is null) return false; // 引擎判直出（关/直出档/创建失败），现状口径
            _engineSink = created;
            EngineSinkAttached = true; // 在班镜像置真（音频闸门直出放行判据）
            _engineSinkTarget = target;
            _engineSinkTargetHandle = targetHandle; // 同面判据记账（句柄比对，见上注）
            _sinkAttachedAtMs = System.Environment.TickCount64; // 健康计时起点（满 30 秒清断流账）
            player.SetVideoSurface(created.InputSurface);
            EnsureEngineProbe(); // 挂点在班即起探针（B15/R1：失活或心跳超时摘引擎回直出）
            return true;
        }
        catch (System.Exception ex)
        {
            RetireEngineSink($"挂接失败：{ex.Message}");
            global::Android.Util.Log.Info("TaoLive", $"[引擎挂点] 挂接失败降级直出：{ex.Message}");
            return false;
        }
    }

    /// <summary>摘引擎挂点回直出：挂点自释放（GL 线程退场，后台线程做防主线程卡顿），解码器输出面由调用方重配。重复调无害。</summary>
    private void RetireEngineSink(string reason)
    {
        if (_engineSink is not { } sink) return;
        _lastDetachReason = reason; // 摘因落账（诊断读数，老板 2026-12-04 拍板口径）
        _engineSink = null;
        EngineSinkAttached = false; // 在班镜像置假（音频闸门直出放行判据）
        _engineSinkTarget = null;
        _engineSinkTargetHandle = IntPtr.Zero; // 同面账随挂点退场清零（下次挂面按新面重建）
        var retire = new System.Threading.Thread(() => { try { sink.Dispose(); } catch { /* 退场竞态无害 */ } })
            { IsBackground = true, Name = "EngineSinkRetire" };
        retire.Start();
    }

    /// <summary>探针排班：自终止轮询——挂点在班续探，摘完（直出态）即停，下次挂点重挂时再起。</summary>
    private void EnsureEngineProbe()
    {
        if (_engineProbeScheduled) return;
        _engineProbeScheduled = true;
        _main.PostDelayed(() =>
        {
            _engineProbeScheduled = false;
            if (_engineSink is null) return; // 直出态不续探
            try
            {
                if (_engineSink is { } sink)
                {
                    // 健康满 30 秒清断流账（换内核/换分辨率重挂是常态路径，不累积）
                    if (!sink.IsFailed && !sink.IsInputStarved
                        && System.Environment.TickCount64 - _sinkAttachedAtMs > 30_000)
                        _starveRetireStreak = 0;

                    bool stale = sink.HeartbeatAgeMs > (sink.StageBusy ? EngineSinkStaleStageMs : EngineSinkStaleMs);
                    // 进水断流重挂上限 3 次（2026-12-05 实锤）：连续重挂仍断=源真死/解码器级故障，
                    // 停手交源侧零帧守卫递进（重建/切线/换源），防挂点拆建空转。
                    bool starved = sink.IsInputStarved && _starveRetireStreak < 3;
                    if (sink.IsFailed || stale || starved)
                    {
                        if (starved) _starveRetireStreak++;
                        RetireEngineSink(sink.IsFailed ? "渲染线程失活" : starved ? "进水断流（重挂自救）" : "心跳超时（挂起）");
                        global::Android.Util.Log.Info("TaoLive", "[引擎挂点] 探针判失活，摘引擎回直出（B15/R1/进水断流）");
                        RaiseVideoSinkUnhealthy("engine sink stale or failed");
                        if (_surfaceHandle != IntPtr.Zero) _ = AttachSurfaceAsync(_surfaceHandle); // 重挂：探针再判，工厂不可用即直出
                        EnsureEngineRetry(); // 兜底直出起周期重试（老板 2026-12-04 拍板：兜底不是终态，AI 缓过来自动回归）
                        return;
                    }
                }
            }
            catch { /* 探针异常不致命，下轮再判 */ }
            EnsureEngineProbe();
        }, EngineProbeIntervalMs);
    }

    /// <summary>分诊口（IVideoSinkDiagnostics）：外部请求摘引擎回直出。重复调无害；
    /// 摘后起周期重试（兜底不是终态，老板 2026-12-04 拍板口径）。</summary>
    public void DetachVideoSink()
    {
        _main.Post(() =>
        {
            if (_engineSink is not { } sink) return;
            RetireEngineSink("外部分诊请求");
            global::Android.Util.Log.Info("TaoLive", "[引擎挂点] 分诊口摘引擎回直出");
            if (_surfaceHandle != IntPtr.Zero && _player is not null)
            {
                try
                {
                    var surface = Java.Lang.Object.GetObject<global::Android.Views.Surface>(_surfaceHandle, JniHandleOwnership.DoNotTransfer);
                    if (surface is not null) _player.SetVideoSurface(surface); // 直出重挂真面
                }
                catch { /* 挂面失败走错误沿自救 */ }
            }
            EnsureEngineRetry(); // 兜底直出起周期重试（AI 缓过来自动回归，不靠换台）
        });
    }

    /// <summary>引擎挂点在班读数（IVideoSinkDiagnostics）：诊断与壳层守卫让路判据用。</summary>
    public bool IsEngineAttached => _engineSink is not null;

    /// <summary>AI 推理在班读数（IVideoSinkDiagnostics）：真=渲染线程正跑推理（忙非死）。</summary>
    public bool EngineStageBusy => _engineSink is { } s && s.StageBusy;

    /// <summary>最近一次摘引擎原因（IVideoSinkDiagnostics 诊断读数；null=从未摘过）。</summary>
    public string? LastEngineDetachReason => _lastDetachReason;

    /// <summary>直出态周期重试（自终止轮询）：兜底直出后每 30 秒试一次重挂，挂回即停——
    /// 老板 2026-12-04 拍板「兜底不是终态，AI 缓过来自动回归」。工厂不在（引擎关）不重试。</summary>
    private void EnsureEngineRetry()
    {
        if (_engineRetryScheduled) return;
        if (VideoSinkFactory is null) return; // 引擎关（设置开关/未认证）：直出是本意，不重试
        _engineRetryScheduled = true;
        _main.PostDelayed(() =>
        {
            _engineRetryScheduled = false;
            if (_player is null || _engineSink is not null) return; // 已释放/已重挂：重试终局
            if (_surfaceHandle == IntPtr.Zero) return;        // 无面可挂：等下次挂面沿
            global::Android.Util.Log.Info("TaoLive", "[引擎挂点] 直出态周期重试重挂（帧恢复沿回归口径）");
            _ = AttachSurfaceAsync(_surfaceHandle); // 挂回成功=探针自然续班；再失败=下轮再试
            EnsureEngineRetry(); // 未挂回前续排（AttachViaEngine 成功后 _engineSink 非空，下轮自终止）
        }, EngineRetryIntervalMs);
    }

    /// <summary>直出态重试间隔（毫秒）：30 秒一试，代价有界（一次解码器换面）。</summary>
    private const long EngineRetryIntervalMs = 30_000;

    /// <summary>分诊事件（IVideoSinkDiagnostics）：挂点失活沿，端壳据此对账。</summary>
    public event EventHandler<string>? VideoSinkUnhealthy;

    private void RaiseVideoSinkUnhealthy(string reason)
    {
        try { VideoSinkUnhealthy?.Invoke(this, reason); } catch { /* 分诊订阅方异常不外溢 */ }
    }

    private float? _srcFrameRate; // 源帧率账（画质读数取数口，老板 12-04 令）：逐帧回调格式参数带出，AI 加工前的解码器值

    /// <summary>源帧率读数（画质显示用）：逐帧回调格式参数，未探得 null。</summary>
    public float? SrcFrameRate => _srcFrameRate;

    private long _renderedFrames; // 全量出帧账（12-04 真机实锤：10Hz 节流拍把 25 帧源数成 8——实测帧率必须数帧不数拍）

    /// <summary>全量出帧计数（每帧自增，不受 10Hz 节流限制）：实测帧率滑窗取差值用。</summary>
    public long RenderedFrames => System.Threading.Volatile.Read(ref _renderedFrames);

    /// <summary>帧回调上报（vc189 接线，老线 vc76 口径 10Hz 节流）：渲染线程高频回调按 100ms 拍合并；
    /// 内核已释放（_player 为空）后的在途回调即弃。帧率先记账再节流（每帧都更新，不受拍限制）。</summary>
    internal void HandleFrameAboutToBeRendered(float? frameRate)
    {
        System.Threading.Interlocked.Increment(ref _renderedFrames); // 全量出帧账先行（每帧都记，节流只限事件拍）
        if (frameRate is { } fr && fr > 0) _srcFrameRate = fr;
        if (_player is null) return;
        var now = DateTimeOffset.UtcNow;
        if (_lastTickRaised != default && now - _lastTickRaised < TimeSpan.FromMilliseconds(100)) return;
        _lastTickRaised = now;
        RaiseFrameTick(now);
    }

    /// <summary>播放点之后的存货毫秒（主线程刷新快照）：未就绪/位置异常按 0=无读数，防误判趋势。
    /// 三备弱灌判定口径：无读数（player 空/TIME_UNSET/异常）置 HasReading=false，与上报真实 0 区分。</summary>
    private void RefreshBufferedSnapshot()
    {
        try
        {
            if (_player is null)
            {
                Volatile.Write(ref _bufferedMsSnapshot, 0L);
                Volatile.Write(ref _hasReadingSnapshot, false);
                return;
            }
            long buffered = _player.BufferedPosition;
            long position = _player.CurrentPosition;
            if (buffered < 0 || position < 0)
            {
                Volatile.Write(ref _bufferedMsSnapshot, 0L);
                Volatile.Write(ref _hasReadingSnapshot, false);   // TIME_UNSET=未就绪：无读数
                return;
            }
            Volatile.Write(ref _bufferedMsSnapshot, System.Math.Max(0, buffered - position));
            Volatile.Write(ref _hasReadingSnapshot, true);
            // 播放位置绝对时刻（对帧精度批）：窗口头 PDT + 窗口内偏移=内容绝对时刻；无 PDT 清单按 0（无锚点）
            long pdtMs = 0;
            try
            {
                // Media3 绑定口径（1.11.1 实核）：Timeline 无 Window 实例属性，getWindow(int, Window) 为填充式——
                // 先建空 Window 再 GetWindow(当前媒体项序号, window) 回填，读窗口头 PDT（对帧精度批）
                if (_player.CurrentTimeline is { } timeline)
                {
                    var window = new Timeline.Window();
                    timeline.GetWindow(_player.CurrentMediaItemIndex, window);
                    var startMs = window.WindowStartTimeMs;
                    if (startMs > 0) pdtMs = startMs + position;
                }
            }
            catch { /* 时间轴未就绪按无锚点 */ }
            Volatile.Write(ref _positionPdtMsSnapshot, pdtMs);
        }
        catch
        {
            Volatile.Write(ref _bufferedMsSnapshot, 0L);   // 内核已释放等边界：按无读数
            Volatile.Write(ref _hasReadingSnapshot, false);
            Volatile.Write(ref _positionPdtMsSnapshot, 0L);
        }
    }

    /// <summary>内核事件桥：Media3 Player.Listener 绑定接口（全默认方法，只重写契约需要的回调）。
    /// 回调在主线程到达；OnPlaybackStateChanged 映射 Buffering/Ready/Ended 三态；OnRenderedFirstFrame=出画量点；
    /// OnPlayerError 归因（错误名含解码类字样归为解码能力问题，HEVC 场景不与网络故障混报）。
    /// IsPreload=预装载实例桥：首帧/错误改道预装载账，不进会话（激活时转正恢复直通）。</summary>
    private sealed class Forwarder : Java.Lang.Object, IPlayerListener
    {
        private readonly ExoPlayerKernel _owner;
        public bool IsPreload;   // 预装载期改道账：首帧→OnPreloadFirstFrame，错误→OnPreloadFailed
        public Forwarder(ExoPlayerKernel owner) => _owner = owner;

        public void OnPlaybackStateChanged(int playbackState)
        {
            if (IsPreload) return;   // 预装载期状态不进会话：主实例状态机不受第二实例扰动
            _owner.RefreshBufferedSnapshot();
            switch (playbackState)
            {
                case BasePlayer.InterfaceConsts.StateBuffering:
                    _owner.SetState(KernelState.Buffering);
                    _owner.RaiseBuffering(new BufferStats { BufferedDurationMs = Volatile.Read(ref _owner._bufferedMsSnapshot) }, true);
                    break;
                case BasePlayer.InterfaceConsts.StateReady:
                    _owner.SetState(KernelState.Playing);
                    _owner.RaiseBuffering(new BufferStats { BufferedDurationMs = Volatile.Read(ref _owner._bufferedMsSnapshot) }, false);
                    _owner.ApplyPendingSeek();   // 对帧寻位落位沿（对帧精度批）：时间轴就绪即按挂账寻位
                    break;
                case BasePlayer.InterfaceConsts.StateEnded:
                    _owner.SetState(KernelState.Ended);
                    // 直播流 Ended 视为断流信号，交会话层自救
                    _owner.RaiseError(Contracts.ErrorCode.Internal, "live stream ended unexpectedly");
                    break;
            }
        }

        public void OnRenderedFirstFrame()
        {
            if (IsPreload) { _owner.OnPreloadFirstFrame(); return; }   // 预装载首帧=就绪信号，不进出画账
            _owner.RaiseFirstFrame();
            _owner.RaiseVideoSizeFallback(); // 首帧兜底查询（老板 2026-12-02 令）：防 OnVideoSizeChanged 漏报
        }

        /// <summary>视频真实宽高回调（老板 2026-12-02 令接线）：Media3 探得流宽高即上报端壳。</summary>
        public void OnVideoSizeChanged(VideoSize? videoSize)
        {
            if (IsPreload) return;
            if (videoSize is null) return;
            var w = videoSize.Width;
            var h = videoSize.Height;
            if (w > 0 && h > 0) _owner.RaiseVideoSize(w, h);
        }

        /// <summary>音轨诊断（老板 2026-12-03 23:3x 令）：轨道变化即盘点音轨声明/选中状态，
        /// 出画不出音时按此归因（源无音轨 / 本机解码器不支持 / 软件侧正常）。</summary>
        public void OnTracksChanged(Tracks? tracks)
        {
            if (IsPreload || tracks is null) return;
            try
            {
                int declared = 0, selected = 0;
                string codecs = "";
                var groups = tracks.Groups;
                if (groups is null) return;
                for (int g = 0; g < groups.Size(); g++)
                {
                    var group = (Tracks.Group)groups.Get(g)!;
                    if (group.Type != C.TrackTypeAudio) continue;
                    declared++;
                    bool sel = false;
                    for (int t = 0; t < group.Length; t++)
                        if (group.IsTrackSelected(t)) sel = true;
                    if (sel) selected++;
                    var fmt = group.Length > 0 ? group.GetTrackFormat(0) : null;
                    string mime = fmt?.SampleMimeType ?? "?";
                    string label = fmt?.Label ?? fmt?.Language ?? "";
                    codecs += $" [{mime}{(string.IsNullOrEmpty(label) ? "" : "|" + label)}{(sel ? "|选中" : "|未选")}]";
                }
                string verdict = declared == 0
                    ? "源无音轨"
                    : selected == 0
                        ? "音轨未选中（疑本机解码器不支持，Media3 静默跳过）"
                        : "音轨正常选中";
                _owner.RaiseAudioTrackDiag($"音轨盘点: 声明{declared}路 选中{selected}路 {verdict}{codecs}");
            }
            catch { /* 打点不致命 */ }
        }

        public void OnPlayerError(PlaybackException? error)
        {
            var code = error?.ErrorCodeName ?? "UNKNOWN";
            // 解码类错误归因：错误名含解码字样归为解码能力问题（HEVC 场景），不与网络故障混报
            bool decoderIssue = code.Contains("DECODING", StringComparison.OrdinalIgnoreCase)
                || code.Contains("CODEC", StringComparison.OrdinalIgnoreCase);
            if (IsPreload) { _owner.OnPreloadFailed(); return; }   // 预装载失败只记账，不进会话自救
            _owner.SetState(KernelState.Error);
            _owner.RaiseError(Contracts.ErrorCode.Internal, $"ExoPlayer error: {code}", decoderIssue);
        }
    }

    /// <summary>帧元数据监听桥（vc189 接线，老线同款）：Media3 渲染线程回调 → 帧脉冲。</summary>
    private sealed class FrameTickForwarder : Java.Lang.Object, AndroidX.Media3.ExoPlayer.Video.IVideoFrameMetadataListener
    {
        private readonly ExoPlayerKernel _owner;
        public FrameTickForwarder(ExoPlayerKernel owner) : base() => _owner = owner;

        public void OnVideoFrameAboutToBeRendered(long presentationTimeUs, long eventTimeMs,
            AndroidX.Media3.Common.Format? format, global::Android.Media.MediaFormat? mediaFormat)
            => _owner.HandleFrameAboutToBeRendered(format?.FrameRate is { } fr && fr > 0 ? fr : null);
    }

    /// <summary>取片监听桥（老板 2026-12-02 令「逐片爬升」）：媒体块（DATA_TYPE_MEDIA）装载完成即上报，
    /// 清单/密钥等非媒体装载不掺和。回调在主线程到达。</summary>
    private sealed class SegmentLoadForwarder : Java.Lang.Object, IAnalyticsListener
    {
        private readonly ExoPlayerKernel _owner;
        public SegmentLoadForwarder(ExoPlayerKernel owner) => _owner = owner;

        public void OnLoadCompleted(AnalyticsListenerEventTime? eventTime, LoadEventInfo? loadEventInfo, MediaLoadData? mediaLoadData)
        {
            if (mediaLoadData is null || mediaLoadData.DataType != C.DataTypeMedia) return;
            _owner.RaiseSegmentLoaded();
        }
    }
}
