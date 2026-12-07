using System;
using System.Threading;
using Android.Graphics;
using Android.Runtime;
using Android.Views;
using Android.Opengl;


namespace TaoAura.Video;

/// <summary>
/// TaoAura 视频管线（方案 07-1 接入点）：内核渲染输出之后、上屏之前——
/// SurfaceTexture 拿到帧、经 GPU 着色器处理再合成。与内核解耦，换内核不影响引擎。
/// 结构：解码器 → 中间面（OES 纹理）→ 统计通道（16x16 FBO，每 15 帧一次，省电）
/// → 映射着色器 → 输出面（壳层 TextureView 面，热态换面同内核口径）。
/// 功耗预算（07-1）：GPU 着色器实现；统计降频；超预算由引擎看门狗降级。
/// </summary>
internal sealed class AuraVideoPipeline : IAuraVideoSink
{
    // GL/EGL 原生常量（用原始值避开绑定名差异）
    private const int GlTextureExternalOes = 0x8D65;
    private const int GlFramebuffer = 0x8D40;
    private const int GlColorAttachment0 = 0x8CE0;
    private const int GlColorBufferBit = 0x4000;
    private const int GlTriangleStrip = 4;
    private const int GlTriangles = 0x0004;
    private const int GlRgba = 0x1908;
    private const int GlUnsignedByte = 0x1401;
    private const int GlArrayBuffer = 0x8892;
    private const int GlRenderer = 0x1F01;
    private const int EglSurfaceType = 0x3033;
    private const int EglPbufferBit = 0x0001;
    private const int EglWindowBit = 0x0004; // vc166 刀②：窗口位——输出面是窗口面，配置必须带窗口能力
    private const int EglNone = 0x3038;
    private const int EglContextClientVersion = 0x3098;
    private const int EglWidth = 0x3057;
    private const int EglHeight = 0x3056;

    private const int StatsSize = 16;      // 统计通道分辨率（16x16=1KB 读回）
    private const int StatsEveryN = 15;    // 每 15 帧统计一次（省电）

    // 加工站工作尺寸（老板 2026-12-04 令「源是多少就以多少输入」）：跟源走，宿主经引擎灌入视频真实宽高，
    // 渲染线程下一帧应用并重建加工资源；源尺寸未到账前兜底 320x180（旧口径，首帧尺寸账到手即换）。
    // OES→源尺寸 FBO 全纹理映射（纵横比守恒），站吃原生分辨率不再丢源素质。
    private const int FxFallbackW = 320, FxFallbackH = 180;
    private int _fxW = FxFallbackW, _fxH = FxFallbackH;
    private int _pendingFxW, _pendingFxH;   // 宿主线程灌入，渲染线程应用
    private bool _fxSizeDirty;
    // 输出封顶盒（老板 2026-12-05 令「源尺寸输入」）：输入恒跟源，封顶只落在输出端——
    // 内核输出超盒时等比缩进盒（min(源×4, SrCap)），低清源输出仍跟源×4。
    private int _outCapW, _outCapH;         // 渲染线程应用的输出封顶盒（0=不封顶）
    private int _pendingOutCapW, _pendingOutCapH; // 宿主线程灌入，渲染线程应用
    private long _fxOutBytes;               // 内核输出缓冲字节数（封顶盒口径，模型固定 4 倍上采样）
    private bool _fxOversize;               // 内存保护账：封顶盒输出超限不喂站（读数注明，帧直通）
    // 加工输出目标（画质读数取数口，老板 12-04 令「显示加工后画面」）：
    // 2026-12-04 六条拍板令「加工目标跟设备屏幕真实分辨率走，系统实读、无人为上限，8K 也照追」——
    // 引擎 Initialize 实读屏幕真实分辨率落账（AuraVideoEngine.DisplayW/H），此处只留兜底初值。
    public static int StageOutW = 1280, StageOutH = 720;

    private readonly SurfaceTexture _texture;
    private readonly Surface _inputSurface;
    private readonly AuraTier _tier;
    private readonly Thread _thread;
    private readonly AutoResetEvent _frameEvent = new(false);
    private readonly ManualResetEvent _initDone = new(false);
    private readonly object _disposeLock = new();

    private Surface? _pendingTarget;   // 输出面变更（渲染线程应用）
    private bool _pendingDirty;        // 换面请求旗（vc166 刀①）：区分「无请求」与「显式摘面(null)」——
                                       // 原判据把「无请求」当「摘面」，第二轮起每轮 RecreateOutSurface(null)
                                       // 自毁窗口面且永不重建（首帧后黑屏根因，真机 vc164 实锤）
    private readonly object _faceLock = new();
    private Surface? _target;          // 当前输出面
    private volatile bool _disposed;
    private volatile bool _failed;     // 渲染线程失活旗（B15）：内核据此摘引擎真降级直出
    private bool _initOk;
    private string _initError = string.Empty;

    // EGL 对象（渲染线程专用，不跨线程）
    private EGLDisplay? _dpy;
    private EGLContext? _ctx;
    private EGLConfig? _config;
    private EGLSurface? _outSurface;
    private int _outW = 1, _outH = 1;

    // GL 对象
    private int _program, _statsProgram, _oesTex, _statsTex, _statsFbo, _quadBuf;
    private int _locExposure, _locContrast, _locSaturation, _locPeak, _locLocal, _locStd, _locGamma, _locTex, _statsLocTex;
    private int _locTexMatrix, _statsLocTexMatrix; // vc167 刀④：SurfaceTexture 变换矩阵 uniform（含上下翻转）

    // 加工站插桩（帧加工站方案 12-03，老板 17:59 令：取到帧先过站加工、出来后接音画质映射、再进内核上屏）。
    // 能力独立（老板 2026-12-04 令）：加工轨+合成轨双轨并行——读回双缓冲逐帧交替（免拷贝得 prev/cur 帧对），
    // 加工轨吃 cur 出全尺寸帧；合成轨吃 prev+cur 出中间帧二次出画（30→60 帧倍增）。
    // 渲染线程专用，懒建（首帧任一轨开或到点探测才建）；双轨全关=零建零开销，帧走原 OES 路径零差异。
    private readonly IAuraFrameStage? _frameStage;
    private int _fxProgram, _fxFbo, _fxColorTex, _fxTexOut, _fxTexFi;

    // 变化帧检测账（老板 2026-12-05 令「有变化的帧才加工」）：连续跳过帧计数（诊断留痕）
    private int _fxSkipStreak;

    /// <summary>变化帧判定阈值（老板 00:51 令「卡严」）：SAD 均值低于此=肉眼感知不出，复用上一加工帧。
    /// 压缩噪声典型 ≤0.3、肉眼可感 ≥1.5，取 0.8 留倍余量——宁可多加工，绝不漏肉眼可感变化。</summary>
    private const float SrSkipDiffThreshold = 0.8f;
    /// <summary>静止超限自救线（12-05 v8 冻屏实锤；17:0x 令 250→100）：连续静止达此帧数（25fps≈4 秒）
    /// 强制按有变化加工，防帧差误判把画面冻死；真静止代价=每 4 秒一次推理，冻屏上限从 10 秒压到 4 秒。</summary>
    private const int StaticForceRefreshStreak = 100;
    private float _lastDiffValue; // 最近一拍帧差值（静止日志与强制刷新日志定案用）

    // —— 静止定案三账（2026-12-05 17:0x 令「一次埋好一次修死」）：帧差恒 0 复发只有两假说——
    // ①源真静止 ②读回断账（OES 内容没更新/ReadPixels 静默失败）。三账合诊一锤定音：
    // 进帧账在涨 + OES 时间戳在进 + 读回指纹不变 = 读回断账实锤（自愈重建读回路径）；
    // OES 时间戳停 = 源真静止（强制刷新兜底）。不再挤牙膏等下轮日志。
    private long _lastOesTs = -1;          // 最近一次 OES 时间戳（SurfaceTexture 时间戳=解码器出帧唯一事实）
    private long _oesAdvances;             // OES 时间戳前进次数（内容真换帧的硬账）
    private long _oesAdvancesAtHeal;       // 上次自愈时的 OES 账（自愈后须见新进帧才再自愈）
    private string _lastFingerprint = "";  // 上一帧读回指纹（判内容变没变）
    private int _readbackStaleStreak;      // 指纹连续不变计数（OES 在进而指纹不动=断账）
    private const int ReadbackStaleHealStreak = 100; // 指纹连续 100 帧不变（4 秒）且 OES 在进=断账实锤，重建读回路径
    private int _fxLocTex, _fxLocTexMatrix, _fxLocExposure, _fxLocContrast, _fxLocSaturation, _fxLocPeak, _fxLocLocal, _fxLocStd, _fxLocGamma;
    private IntPtr _fxInBufA, _fxInBufB, _fxOutBuf, _fxFiBuf;             // HGlobal：GL 读回与内核共享（零拷贝；A/B 交替=prev/cur）
    private Java.Nio.ByteBuffer? _fxInBbA, _fxInBbB, _fxOutBb, _fxFiBb;   // DirectBuffer 包装（GlReadPixels/GlTexImage2D 重载只认）
    private bool _fxReadFlip;      // 读回交替旗：false=本轮读 A（prev=B），true=本轮读 B（prev=A）
    private bool _fxPrevValid;     // 首帧无 prev，合成从第二帧起
    private bool _fxResReady;
    // 加工输出有效账（2026-12-05 真机「没画偶尔闪一帧」实锤）：只有成功 GlTexImage2D 过加工输出才算数——
    // 纹理对象建好≠屏上有加工后画面（空纹理=黑屏）。静止帧复用占位以此为准，
    // 账假=屏上黑屏只漏直出帧（真机 14:01 日志实锤：enhance 全 ok=False 时静止帧仍报 fxFrame=true）。
    private bool _fxOutValid;
    private readonly float[] _fxIdentity = { 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f };

    private readonly AuraRenderWatch _renderWatch = new(); // vc167 刀⑤：出口断账器（纯逻辑，控制台可模拟）
    private readonly float[] _texMatrix = new float[16];
    private Java.Nio.FloatBuffer? _texMatrixBuf; // vc167 刀④：矩阵上传缓冲（绑定只认 FloatBuffer 重载）
    private readonly byte[] _statsBuf = new byte[StatsSize * StatsSize * 4];
    private readonly Java.Nio.ByteBuffer _statsBb = Java.Nio.ByteBuffer.AllocateDirect(StatsSize * StatsSize * 4)!;
    private AuraHdrUniforms _uniforms = new(1f, 1.15f, 1.1f, 0f, 0f, 0f, 2.2f);
    private int _frameCount;
    private long _lastHeartbeatMs = Environment.TickCount64; // 渲染线程心跳（R1）：每轮循环刷新，挂起即老化
    private int _fxBusy; // 站内在班旗（2138 班甲）：1=渲染线程正跑站内推理（忙非死，探针放宽判据）

    // —— 进水断流探针（2026-12-05 真机黑屏+帧差恒 0 实锤）——
    // 病灶：换内核/换分辨率重载后，解码器的帧没继续送到本挂点进水面（SurfaceTexture），渲染线程空转
    // （100ms 超时醒来）反复读回同一帧旧画面→帧差精确恒 0→被误判静止→合帧轨冻死→屏幕永远停格
    // （首帧常是黑的=黑屏）。原心跳只证「线程活着」，证不了「进水活着」——补进帧账。
    // 首帧未到账前不算断流（起播缓冲可达 20 秒+，零帧守卫口径管）；收到过帧再断 10 秒=进水实锤。
    private const long InputStarvedMs = 10_000;
    /// <summary>零帧断流线（2026-12-05 16:07 真机日志实锤补盲区）：挂点建好 15 秒一帧未到=解码器输出面
    /// 根本没指到本挂点（拆建竞态/直出旁路），原「收到过帧再断」判据对这种一帧都没到的情况永远失明
    /// （自救未触发根因之二）。正常起播首帧秒级到账（真机 n=1 在挂点建后 1 秒内），零帧必是病灶。
    /// 5 秒线（2026-12-05 16:5x 令：首启动等近半分钟=15 秒线×两次重挂叠出来）：缩到 5 秒，首帧秒级到账
    /// 的正常起播不误伤，真零帧 5 秒即自救，首启动不再叠出半分钟。</summary>
    private const long ZeroInputStarvedMs = 5_000;
    private readonly long _createdAtMs = Environment.TickCount64;
    private long _framesArrived;                              // 真实进帧账：解码器每送到一帧 +1（进水口唯一事实）
    private long _lastArrivalMs = Environment.TickCount64;    // 最近进帧时刻
    private bool _starvedLogged;                              // 断流日志只报一次（重挂后新挂点新账）

    public Surface InputSurface => _inputSurface;

    /// <summary>渲染线程是否已失活（B15）：内核据此摘引擎回直出，不再向死引擎出帧。</summary>
    public bool IsFailed => _failed;

    /// <summary>渲染线程心跳年龄（毫秒）（R1）：线程活着每轮 ≤100ms 刷新；EGL/Surface 阻塞挂起即持续增长，
    /// 内核探针据此识别「卡死但未抛异常」的渲染线程（IsFailed 只认异常置败，挂起期失明）。</summary>
    public long HeartbeatAgeMs => Environment.TickCount64 - Volatile.Read(ref _lastHeartbeatMs);
    public bool StageBusy => Volatile.Read(ref _fxBusy) == 1; // 2138 班甲：忙≠死，内核探针据此放宽心跳判据

    /// <summary>进水断流旗（2026-12-05 真机实锤）：收到过帧后连续 10 秒无新帧=解码器输出面没跟住本挂点；
    /// 或建点 15 秒一帧未到=解码器根本没指到本挂点（零帧盲区补，见常量注）。内核探针据此摘挂点重挂自救。</summary>
    public bool IsInputStarved
    {
        get
        {
            if (_disposed || _failed) return false;
            if (System.Threading.Interlocked.Read(ref _framesArrived) == 0)
                return Environment.TickCount64 - _createdAtMs > ZeroInputStarvedMs;
            return Environment.TickCount64 - Volatile.Read(ref _lastArrivalMs) > InputStarvedMs;
        }
    }

    // 挂点代号（2026-12-05 16:5x 埋点令）：全链路日志带 #序号，多挂点拆建期日志可按挂点串时间线
    private static int _sinkSeq;
    private readonly int _sinkId = Interlocked.Increment(ref _sinkSeq);
    private readonly long _bornMs = Environment.TickCount64;
    private bool _firstOnScreenLogged;
    internal int SinkId => _sinkId;

    public AuraVideoPipeline(Surface target, AuraTier tier, IAuraFrameStage? frameStage = null)
    {
        _tier = tier;
        _frameStage = frameStage;
        AuraLog.Sink?.Invoke($"[Aura] 挂点#{_sinkId} 建（档 {tier}，加工站{(frameStage is null ? "无" : "在班")}）");
        _pendingTarget = target;
        _pendingDirty = true; // 12-05 真机实锤（出音不出画+摘面期30秒未复挂）：构造只设目标不设请求旗，
                              // 渲染线程首轮 faceDirty=false 不建输出面且 pending 已被清空，永不复挂=黑屏。
                              // 修：构造即置换面请求旗，首轮照常 RecreateOutSurface(target) 出画。
        int[] tex = new int[1];
        GLES20.GlGenTextures(1, tex, 0);
        _oesTex = tex[0];
        // 中间面：外部 OES 纹理 + SurfaceTexture，解码器配到 _inputSurface
        _texture = new SurfaceTexture(_oesTex);
        _texture.SetOnFrameAvailableListener(new FrameListener(this));
        _inputSurface = new Surface(_texture);

        _thread = new Thread(RenderLoop) { Name = "AuraVideoPipeline", IsBackground = true };
        _thread.Start();
        if (!_initDone.WaitOne(3000))
        {
            _disposed = true;
            try { _thread.Join(500); } catch { }
            CleanupManaged();
            throw new InvalidOperationException($"Aura 管线初始化超时：{_initError}");
        }
        if (!_initOk)
        {
            _disposed = true;
            try { _thread.Join(500); } catch { }
            CleanupManaged();
            throw new InvalidOperationException($"Aura 管线初始化失败：{_initError}");
        }
    }

    public void SetOutputSurface(Surface? target)
    {
        if (_disposed) return;
        lock (_faceLock) { _pendingTarget = target; _pendingDirty = true; }
        _frameEvent.Set(); // 唤醒渲染线程应用换面
    }

    private static int CreateOesTexture() => 0; // 兼容占位（构造内联生成）

    private sealed class FrameListener(AuraVideoPipeline owner) : Java.Lang.Object, SurfaceTexture.IOnFrameAvailableListener
    {
        public void OnFrameAvailable(SurfaceTexture? texture)
        {
            // 进帧账（进水断流探针）：解码器真送到一帧才记——渲染循环空转不算（100ms 超时也醒）
            System.Threading.Interlocked.Increment(ref owner._framesArrived);
            Volatile.Write(ref owner._lastArrivalMs, Environment.TickCount64);
            owner._starvedLogged = false; // 进水恢复，断流日志账复位（再断再报）
            owner._frameEvent.Set();
        }
    }

    // —— 渲染线程 ——

    /// <summary>灌源视频尺寸（宿主经引擎转接内核 VideoSizeChanged；渲染线程下一帧应用并重建加工资源）。
    /// 老板 2026-12-05 令「源尺寸输入 不要裁剪输入」：输入恒跟源真实分辨率，一切为性能的输入缩样/封顶全撤；
    /// 封顶只落在输出端——输出盒=min(源×4, SrCap) 等比，内核输出超盒时缩进盒，低清源输出仍跟源×4。</summary>
    public void SetStageSourceSize(int w, int h)
    {
        if (w < 1 || h < 1) return;
        // 输入不裁剪（老板令）；输出封顶盒：源×4 超屏账 SrCap 时等比收到盒内，低清源不封顶
        int capW = AuraVideoEngine.SrCapW, capH = AuraVideoEngine.SrCapH;
        int outCapW = 0, outCapH = 0;
        if (capW > 0 && capH > 0 && ((long)w * 4 > capW || (long)h * 4 > capH))
        {
            double scale = Math.Min((double)capW / ((long)w * 4), (double)capH / ((long)h * 4));
            outCapW = Math.Max(1, (int)((long)w * 4 * scale));
            outCapH = Math.Max(1, (int)((long)h * 4 * scale));
        }
        lock (_faceLock)
        {
            bool changed = _pendingFxW != w || _pendingFxH != h;
            _pendingFxW = w;
            _pendingFxH = h;
            _pendingOutCapW = outCapW;
            _pendingOutCapH = outCapH;
            if (changed)
            {
                _pendingSizeChangedAt = Environment.TickCount64; // 稳定门计时起点（爬升期每次变更重置）
                _sizeGateLogPending = true;
                AuraLog.Sink?.Invoke($"[Aura] 源尺寸切换 → {w}x{h}（输出盒 {outCapW}x{outCapH}）");
            }
            _fxSizeDirty = true;
        }
    }

    /// <summary>源尺寸稳定门（2026-12-05 17:0x 令「一次修死」；17:1x 令收紧到含首个尺寸）：真机
    /// 320x180→1080p 爬升期每应用一档付一次预热账（1080p 首帧 6.2s 实锤）。全部尺寸变更须稳住 5 秒
    /// 才应用——爬升期零预热直出（首帧 ≈800ms 直出快出画），稳了才建站付一次预热账。</summary>
    private const long SourceSizeStableMs = 5_000;
    private long _pendingSizeChangedAt; // 最近一次源尺寸变更时刻（稳定门计时）
    private bool _sizeGateLogPending;   // 挂起沿只记一次（每次尺寸变更重置）
    private bool _fxSizeApplied;        // 尺寸账已应用过否（未应用前不建加工资源=爬升期零预热直出）

    /// <summary>渲染线程应用源尺寸账：全部过稳定门（含首个尺寸——爬升期直接直出快出画，
    /// 不付任何中间档预热账），应用即释放旧加工资源（下一轮 EnsureStageResources 按新尺寸重建）。</summary>
    private void ApplyStageSourceSize()
    {
        bool dirty;
        int pw = 0, ph = 0, pocw = 0, poch = 0;
        lock (_faceLock)
        {
            dirty = false;
            if (_fxSizeDirty)
            {
                long stableFor = Environment.TickCount64 - _pendingSizeChangedAt;
                if (stableFor >= SourceSizeStableMs)
                {
                    dirty = true;
                    pw = _pendingFxW; ph = _pendingFxH;
                    pocw = _pendingOutCapW; poch = _pendingOutCapH;
                    _fxSizeDirty = false;
                    _fxSizeApplied = true;
                }
                else if (_pendingFxW != _fxW || _pendingFxH != _fxH)
                {
                    // 爬升期挂起只记一次沿（同尺寸不重复刷屏）
                    if (_sizeGateLogPending)
                    {
                        _sizeGateLogPending = false;
                        AuraLog.Sink?.Invoke($"[Aura] 源尺寸 {_pendingFxW}x{_pendingFxH} 爬升期挂起（稳 {SourceSizeStableMs / 1000} 秒后应用，期间直出不付预热账）");
                    }
                }
            }
        }
        if (dirty)
        {
            _fxW = pw; _fxH = ph;
            _outCapW = pocw; _outCapH = poch;
            if (_fxResReady) FreeStageResources(); // 旧尺寸资源作废，按新源尺寸重建
        }
    }

    private void RenderLoop()
    {
        try
        {
            InitGl();
            _initDone.Set();
            if (!_initOk) return;

            while (!_disposed)
            {
                _frameEvent.WaitOne(100);
                if (_disposed) break;
                Volatile.Write(ref _lastHeartbeatMs, Environment.TickCount64); // 心跳：每轮必刷（R1）
                AuraStepMark.Mark("loop.wake"); // 步进（老板 12-40 令「从进水到出画」）：每轮醒来即记

                // 进水断流上报（一次）：收到过帧再断 10 秒，或建点 15 秒零帧=解码器没指到本挂点，
                // 交内核探针重挂自救
                if (IsInputStarved && !_starvedLogged)
                {
                    _starvedLogged = true;
                    AuraLog.Sink?.Invoke(
                        $"[Aura] 挂点#{_sinkId} 进水断流：{(System.Threading.Interlocked.Read(ref _framesArrived) == 0 ? $"建点 {ZeroInputStarvedMs / 1000} 秒零帧（解码器没指到本挂点）" : $"进帧账停 {InputStarvedMs / 1000} 秒")}（累计进帧 {System.Threading.Interlocked.Read(ref _framesArrived)}），交内核探针重挂自救");
                }

                // 应用换面（输出面变更在渲染线程做，EGL 面与上下文同线程）
                // vc166 刀①：只认显式换面请求（_pendingDirty）——无请求不动面。
                // 原判据 Interlocked.Exchange 后拿 null 与 _target 比对，第二轮起 pending=null≠_target
                // 恒成立 → 每轮 RecreateOutSurface(null) 把窗口面销毁且永不重建（首帧后黑屏）。
                Surface? pending;
                bool faceDirty;
                lock (_faceLock)
                {
                    pending = _pendingTarget;
                    faceDirty = _pendingDirty;
                    _pendingTarget = null;
                    _pendingDirty = false;
                }
                if (faceDirty && !ReferenceEquals(pending, _target))
                {
                    AuraStepMark.Mark("out.face");
                    RecreateOutSurface(pending);
                    _target = pending;
                }

                if (_target is null)
                {
                    // 摘面（B4）：暂停上屏但继续消费帧——SurfaceTexture 缓冲队列不堆积，
                    // 解码器 dequeueOutputBuffer 不被堵死（防「退后台回来画面卡死」）
                    try { _texture.UpdateTexImage(); } catch { /* 摘面期消费失败无害 */ }
                    // vc167 刀⑤：摘面期超 30 秒未复挂=「摘了没人再挂」的冻结模式，上报定位
                    if (_renderWatch.RecordNullLoop())
                        AuraLog.Sink?.Invoke($"[Aura] 摘面期已 {AuraRenderWatch.NullReportLoops * 100 / 1000} 秒未复挂，疑似摘后无人挂回（冻结排查账）");
                    continue;
                }
                _renderWatch.RecordTargetRestored();

                AuraStepMark.Mark("oes.update"); // 步进：解码帧进水（OES 更新）
                _texture.UpdateTexImage();
                _texture.GetTransformMatrix(_texMatrix);
                // OES 时间戳账（静止定案三账之一）：时间戳前进=解码器真换了内容，停=源真静止。
                // 与进帧账、读回指纹三账合诊，帧差恒 0 不再靠猜。
                long oesTs = _texture.Timestamp;
                if (oesTs != _lastOesTs) { _oesAdvances++; _lastOesTs = oesTs; }
                Volatile.Write(ref _lastHeartbeatMs, Environment.TickCount64); // 出帧后补拍心跳（R1）

                _frameCount++;
                if (_frameCount % StatsEveryN == 0) UpdateStats();

                // 加工站插桩（老板 12-03 17:59 令）：取到帧先过站加工，出来后接音画质映射（杜比那套），
                // 再进内核上屏。能力独立（老板 12-04 令）：双轨各自开关——任一轨开或到点探测才做读回，
                // 双轨全关=零开销走原 OES 路径。轨内异常只关那轨，帧照常走完管线（不吞帧、不绕引擎）。
                bool fxFrame = false, blendFrame = false;
                var stage = _frameStage;
                ApplyStageSourceSize(); // 源尺寸账先应用（老板 2026-12-04 令「源是多少就以多少输入」）
                if (stage is not null && (stage.StageActive || stage.BlendActive || stage.ProbeDue))
                {
                    // 站内在班旗（2138 班甲）：推理属「忙」非「死」——整帧直进后单帧耗时长（首帧含 Vulkan
                    // 编译+大分配，CPU 回退机更达数十秒），期间心跳不刷，看门狗按 5 秒线会误判线程挂起
                    // 摘引擎回直出，产出标记永不出现。置旗放宽判据 + 推理返回补拍心跳，双保险。
                    Volatile.Write(ref _fxBusy, 1);
                    try
                    {
                        AuraStepMark.Mark("stage.enter"); // 步进：进加工站
                        // 尺寸稳定门前不建加工资源（2026-12-05 17:1x 令）：爬升期零预热直出快出画，
                        // 稳了才建站付一次预热账——首帧直出 ≈800ms，不再为中间档白等 6 秒。
                        if (!_fxSizeApplied) { Volatile.Write(ref _fxBusy, 0); Volatile.Write(ref _lastHeartbeatMs, Environment.TickCount64); }
                        else
                        {
                            if (!_fxResReady) EnsureStageResources();
                            if (_fxResReady) (fxFrame, blendFrame) = TryStageInsert(stage);
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref _fxBusy, 0);
                        Volatile.Write(ref _lastHeartbeatMs, Environment.TickCount64); // 推理返回即补拍（与 242 行同式）
                    }
                }

                // 插帧加拍（老板 2026-12-05 15:0x 令「3A 改成插帧加拍」拍板，推翻「不相加」定稿）：
                // 变化帧先出合成中间帧、再出本拍帧——输出 25→50，画面更顺；静止帧不加拍（无变化无中间帧）。
                if (fxFrame && blendFrame)
                {
                    RenderOutput(false, true);  // 先拍：中间帧顶上（时间线在前半拍）
                    RenderOutput(true, false);  // 后拍：本拍加工帧占位
                }
                else
                {
                    RenderOutput(fxFrame, blendFrame);
                }
            }
            TeardownGl();
        }
        catch (Exception ex)
        {
            _initError = ex.Message;
            _initOk = false;
            _failed = true; // B15：置失活旗，内核摘引擎回直出（真降级，不再假降级）
            FreeStageResources(); // 幂等：异常退场也释放加工共享内存（GL 对象随上下文销毁，尽力删）
            _initDone.Set();
            AuraLog.Sink?.Invoke($"[Aura] 渲染线程异常降级直出：{ex.Message}");
        }
    }

    private void InitGl()
    {
        _dpy = EGL14.EglGetDisplay(EGL14.EglDefaultDisplay);
        int[] major = new int[1], minor = new int[1];
        if (_dpy is null || !EGL14.EglInitialize(_dpy, major, 0, minor, 0))
            throw new InvalidOperationException("EGL 初始化失败");

        // vc166 刀②：配置补窗口位。原配置只选 PBUFFER_BIT，却拿它建窗口面（RecreateOutSurface）——
        // 真机驱动上窗口面创建失败/挂起（挂起=渲染线程卡死在首个窗口面，SurfaceTexture 无人消费，
        // 解码器输出队列堵死=零帧根因；模拟器 SwiftShader 宽容验不出，云测档位盲区）。
        // 统计 pbuffer 与输出窗口面共用一个双能力配置，两端都合法。
        int[] cfgAttribs = { EglSurfaceType, EglPbufferBit | EglWindowBit, EglNone };
        var configs = new EGLConfig[1];
        int[] num = new int[1];
        if (!EGL14.EglChooseConfig(_dpy, cfgAttribs, 0, configs, 0, 1, num, 0) || num[0] == 0)
            throw new InvalidOperationException("EGL 无可用配置");
        _config = configs[0];

        int[] ctxAttribs = { EglContextClientVersion, 3, EglNone };
        _ctx = EGL14.EglCreateContext(_dpy, _config, EGL14.EglNoContext, ctxAttribs, 0);
        if (_ctx is null) throw new InvalidOperationException("EGL 上下文创建失败");

        // 统计通道：16x16 pbuffer
        int[] pbAttribs = { EglWidth, StatsSize, EglHeight, StatsSize, EglNone };
        var statsSurf = EGL14.EglCreatePbufferSurface(_dpy, _config, pbAttribs, 0);
        if (statsSurf is null) throw new InvalidOperationException("EGL pbuffer 创建失败");
        if (!EGL14.EglMakeCurrent(_dpy, statsSurf, statsSurf, _ctx))
            throw new InvalidOperationException("EGL makeCurrent 失败");

        // GPU 档位复核（方案 07-2：探测到不支持的项直接跳过；仅落台账，档位调整由看门狗管）
        string renderer = GLES10.GlGetString(GlRenderer) ?? string.Empty;
        AuraLog.Sink?.Invoke($"[Aura] GPU={renderer}");

        _statsProgram = BuildProgram(AuraShaders.VertexSrc, AuraShaders.StatsFragSrc);
        _program = BuildProgram(AuraShaders.VertexSrc, AuraShaders.OutputFragSrc);
        // 加工站程序（2D 纹理版输出片元；站关时只编译不使用，开销可忽略）
        _fxProgram = BuildProgram(AuraShaders.VertexSrc, AuraShaders.OutputFragSrc2D);
        _fxLocTex = GLES20.GlGetUniformLocation(_fxProgram, "uTex");
        _fxLocTexMatrix = GLES20.GlGetUniformLocation(_fxProgram, "uTexMatrix");
        _fxLocExposure = GLES20.GlGetUniformLocation(_fxProgram, "uExposure");
        _fxLocContrast = GLES20.GlGetUniformLocation(_fxProgram, "uContrast");
        _fxLocSaturation = GLES20.GlGetUniformLocation(_fxProgram, "uSaturation");
        _fxLocPeak = GLES20.GlGetUniformLocation(_fxProgram, "uPeak");
        _fxLocLocal = GLES20.GlGetUniformLocation(_fxProgram, "uLocal");
        _fxLocStd = GLES20.GlGetUniformLocation(_fxProgram, "uStd");
        _fxLocGamma = GLES20.GlGetUniformLocation(_fxProgram, "uGamma");
        _locTex = GLES20.GlGetUniformLocation(_program, "uTex");
        _locTexMatrix = GLES20.GlGetUniformLocation(_program, "uTexMatrix");          // vc167 刀④
        _statsLocTexMatrix = GLES20.GlGetUniformLocation(_statsProgram, "uTexMatrix"); // vc167 刀④
        _locExposure = GLES20.GlGetUniformLocation(_program, "uExposure");
        _locContrast = GLES20.GlGetUniformLocation(_program, "uContrast");
        _locSaturation = GLES20.GlGetUniformLocation(_program, "uSaturation");
        _locPeak = GLES20.GlGetUniformLocation(_program, "uPeak");
        _locLocal = GLES20.GlGetUniformLocation(_program, "uLocal");
        _locStd = GLES20.GlGetUniformLocation(_program, "uStd");
        _locGamma = GLES20.GlGetUniformLocation(_program, "uGamma");
        _statsLocTex = GLES20.GlGetUniformLocation(_statsProgram, "uTex");

        // vc167 刀④：矩阵上传缓冲（直接内存，渲染线程专用）
        _texMatrixBuf = Java.Nio.ByteBuffer.AllocateDirect(16 * 4)!.Order(Java.Nio.ByteOrder.NativeOrder()!)!.AsFloatBuffer();

        // 统计纹理 + FBO
        int[] tex = new int[1];
        GLES20.GlGenTextures(1, tex, 0);
        _statsTex = tex[0];
        GLES20.GlBindTexture(GLES20.GlTexture2d, _statsTex);
        GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, StatsSize, StatsSize, 0, GlRgba, GlUnsignedByte, null);
        int[] fbo = new int[1];
        GLES20.GlGenFramebuffers(1, fbo, 0);
        _statsFbo = fbo[0];
        GLES20.GlBindFramebuffer(GlFramebuffer, _statsFbo);
        GLES20.GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GLES20.GlTexture2d, _statsTex, 0);
        GLES20.GlBindFramebuffer(GlFramebuffer, 0);

        InitQuadBuffer();
        _initOk = true;
    }

    private static int BuildProgram(string vsrc, string fsrc)
    {
        int vs = GLES20.GlCreateShader(GLES20.GlVertexShader);
        GLES20.GlShaderSource(vs, vsrc);
        GLES20.GlCompileShader(vs);
        CheckShader(vs, "vertex");
        int fs = GLES20.GlCreateShader(GLES20.GlFragmentShader);
        GLES20.GlShaderSource(fs, fsrc);
        GLES20.GlCompileShader(fs);
        CheckShader(fs, "fragment");
        int prog = GLES20.GlCreateProgram();
        GLES20.GlAttachShader(prog, vs);
        GLES20.GlAttachShader(prog, fs);
        GLES20.GlLinkProgram(prog);
        int[] ok = new int[1];
        GLES20.GlGetProgramiv(prog, GLES20.GlLinkStatus, ok, 0);
        if (ok[0] == 0)
            throw new InvalidOperationException($"着色器链接失败：{GLES20.GlGetProgramInfoLog(prog)}");
        GLES20.GlDeleteShader(vs);
        GLES20.GlDeleteShader(fs);
        return prog;
    }

    private static void CheckShader(int shader, string what)
    {
        int[] ok = new int[1];
        GLES20.GlGetShaderiv(shader, GLES20.GlCompileStatus, ok, 0);
        if (ok[0] == 0)
            throw new InvalidOperationException($"{what} 着色器编译失败：{GLES20.GlGetShaderInfoLog(shader)}");
    }

    private void RecreateOutSurface(Surface? target)
    {
        if (_dpy is null) return;
        if (_outSurface is not null)
        {
            EGL14.EglDestroySurface(_dpy, _outSurface);
            _outSurface = null;
        }
        if (target is null || _config is null) return;
        _outSurface = EGL14.EglCreateWindowSurface(_dpy, _config, target, new int[] { EglNone }, 0);
        if (_outSurface is null) throw new InvalidOperationException("EGL 窗口面创建失败");
        int[] w = new int[1], h = new int[1];
        if (EGL14.EglQuerySurface(_dpy, _outSurface, EglWidth, w, 0)) _outW = Math.Max(1, w[0]);
        if (EGL14.EglQuerySurface(_dpy, _outSurface, EglHeight, h, 0)) _outH = Math.Max(1, h[0]);
    }

    /// <summary>输出面尺寸变化（转屏/进出小窗，宿主经引擎转接）：更新出画视口账，下一拍 RenderOutput
    /// 生效——原视口只在挂点创建时定死，转屏后画面缩在输出面左下角（2026-12-05 真机截图实锤）。
    /// 幂等：尺寸未变不动；渲染线程串行喂帧，int 账直写无锁（最坏一拍用旧视口）。</summary>
    public void OnOutSurfaceResized(int width, int height)
    {
        if (width < 1 || height < 1 || (width == _outW && height == _outH)) return;
        _outW = width;
        _outH = height;
        AuraLog.Sink?.Invoke($"[Aura] 出画视口跟新 → {width}x{height}（转屏/小窗尺寸变化）");
    }

    /// <summary>统计通道：缩到 16x16 读回，CPU 算亮度分布 → 映射参数（AuraHdrModel 纯逻辑）。</summary>
    private void UpdateStats()
    {
        AuraStepMark.Mark("stats"); // 步进：统计通道（降频采样）
        try
        {
            GLES20.GlBindFramebuffer(GlFramebuffer, _statsFbo);
            GLES20.GlViewport(0, 0, StatsSize, StatsSize);
            GLES20.GlUseProgram(_statsProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
            GLES20.GlUniform1i(_statsLocTex, 0);
            UploadTexMatrix(_statsLocTexMatrix); // vc167 刀④：统计通道同套变换矩阵
            DrawQuad();
            GLES20.GlReadPixels(0, 0, StatsSize, StatsSize, GlRgba, GlUnsignedByte, _statsBb);
            _statsBb.Rewind();
            _statsBb.Get(_statsBuf);
            _statsBb.Rewind();
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);

            // 亮度分布统计（RGBA8 → 亮度）
            int px = StatsSize * StatsSize;
            float sum = 0, max = 0;
            var luma = new float[px];
            for (int i = 0; i < px; i++)
            {
                float l = (0.2126f * _statsBuf[i * 4] + 0.7152f * _statsBuf[i * 4 + 1] + 0.0722f * _statsBuf[i * 4 + 2]) / 255f;
                luma[i] = l;
                sum += l;
                max = MathF.Max(max, l);
            }
            Array.Sort(luma);
            var stats = new AuraFrameStats(sum / px, max, luma[Math.Min(px - 1, (int)(px * 0.95))]);
            var std = _uniforms.Standard < 0.5f ? AuraHdrStandard.Hlg : AuraHdrStandard.Pq;
            var u = AuraHdrModel.Compute(_tier, std, stats);
            if (u is not null) _uniforms = u.Value;
        }
        catch { /* 统计失败沿用上一次参数，不挡渲染 */ }
    }

    // —— 加工站插桩（帧加工站方案 12-03，老板 17:59 令；能力独立 12-04 双轨化；合成时间线 12-05）——
    // 流程：OES 帧 →（中性 uniform）320x180 FBO → GlReadPixels（双缓冲交替=prev/cur 帧对，免拷贝）→
    // 加工轨吃 cur → 2D 纹理；合成轨吃 prev+cur 出中间帧 → 2D 纹理。
    // 出画走合成时间线（RenderOutput）：每拍取已就绪最高质量帧，不相加不重复不空拍。
    // 音画质映射（HDR uniform）→ 输出面。任何异常返回 false=本帧跳过对应轨，帧照常走原路径，不吞帧。

    /// <summary>喂加工站一帧；返回 (加工帧就绪, 合成中间帧就绪)——加工帧渲 _fxTexOut，合成帧渲 _fxTexFi。
    /// 老板 2026-12-05 12:40 令：每一步都做单独异常处理、每一步都输出步进日志——
    /// 读回/帧差/加工/上纹理/合成五步各自 try/catch，一步挂只跳那一步，不互相吞、不吞帧。</summary>
    private (bool fxFrame, bool blendFrame) TryStageInsert(IAuraFrameStage stage)
    {
        // 内存保护账（老板令「源是多少就以多少输入」的兜底红线）：内核输出固定源×4，
        // 4K 源输出 15360x8640 RGBA≈530MB 超限——不喂站（帧直通），读数注明，播放永不被站挤爆。
        if (_fxOversize) return (false, false);
        bool fxFrame = false, blendFrame = false;

        // 读回交替：本轮 cur=flip?B:A，prev=另一块（首帧无 prev，合成从第二帧起）
        bool flip = _fxReadFlip;
        IntPtr curBuf = flip ? _fxInBufB : _fxInBufA;
        IntPtr prevBuf = flip ? _fxInBufA : _fxInBufB;
        Java.Nio.ByteBuffer curBb = flip ? _fxInBbB! : _fxInBbA!;
        _fxReadFlip = !flip;

        // —— 步1 读回：OES → 加工 FBO（中性 uniform=恒等映射）→ GlReadPixels ——
        try
        {
            StepLog("fx.readback", $"fbo={_fxW}x{_fxH}");
            GLES20.GlBindFramebuffer(GlFramebuffer, _fxFbo);
            GLES20.GlViewport(0, 0, _fxW, _fxH);
            GLES20.GlUseProgram(_fxProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
            GLES20.GlUniform1i(_fxLocTex, 0);
            UploadTexMatrix(_fxLocTexMatrix); // 第一遍套 SurfaceTexture 变换矩阵（翻转/裁切）
            GLES20.GlUniform1f(_fxLocExposure, 1f);   // 中性 uniform：站输入不做音画质加工
            GLES20.GlUniform1f(_fxLocContrast, 1f);
            GLES20.GlUniform1f(_fxLocSaturation, 1f);
            GLES20.GlUniform1f(_fxLocPeak, 0f);
            GLES20.GlUniform1f(_fxLocLocal, 0f);
            GLES20.GlUniform1f(_fxLocStd, 0f);
            GLES20.GlUniform1f(_fxLocGamma, 1f);
            DrawQuad();
            curBb.Rewind();
            GLES20.GlReadPixels(0, 0, _fxW, _fxH, GlRgba, GlUnsignedByte, curBb);
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);
        }
        catch (Exception ex)
        {
            // 读回失败：A/B 交替账已乱，按首帧口径重置（下一帧从严重加工），本帧双轨跳过
            AuraLog.Sink?.Invoke($"[Aura] 步[读回]异常本帧跳过（帧直通引擎）：{ex.Message}");
            _fxPrevValid = false;
            return (false, false);
        }

        // —— 步2 变化帧检测（老板 2026-12-05 00:48 令「有变化的帧才加工」+ 00:51 令「卡严」）——
        bool sceneChanged;
        try
        {
            StepLog("fx.diff", $"prev={(prevBuf == IntPtr.Zero ? "无" : "有")}");
            // 静止超限自救（12-05 v8 真机实锤：连续 400 帧「静止」画面冻死，源在播帧差却恒 0——
            // 读回断账/源冻结无法从日志分辨，超 10 秒强制按有变化加工一次，画面最多冻 10 秒必刷新；
            // 真静止（暂停画面）代价=每 10 秒一次推理，可忽略）。帧差值记账供日志定案。
            bool forceRefresh = _fxSkipStreak >= StaticForceRefreshStreak;
            _lastDiffValue = FrameDiffSad(prevBuf, curBuf, _fxW * _fxH * 4);
            sceneChanged = !_fxPrevValid || forceRefresh || _lastDiffValue > SrSkipDiffThreshold;
            if (forceRefresh && _fxSkipStreak > 0)
                AuraLog.Sink?.Invoke($"[Aura] 静止超 {StaticForceRefreshStreak} 帧强制刷新（帧差={_lastDiffValue:0.000}）——防帧差误判冻屏");
        }
        catch (Exception ex)
        {
            AuraLog.Sink?.Invoke($"[Aura] 步[帧差]异常按有变化处理（从严不漏帧）：{ex.Message}");
            sceneChanged = true; // 从严：检测异常按有变化
        }

        // —— 步3+4 加工轨：EnhanceFrame 推理 → 输出上 2D 纹理（各自独立异常处理）——
        if (sceneChanged)
        {
            bool enhanced = false;
            int outW = 0, outH = 0;
            try
            {
                StepLog("fx.enhance", $"in={_fxW}x{_fxH}");
                enhanced = stage.EnhanceFrame(curBuf, _fxW * _fxH * 4, _fxW, _fxH,
                    _fxOutBuf, (int)_fxOutBytes, _outCapW, _outCapH, out outW, out outH);
                StepLog("fx.enhance.ret", $"ok={enhanced} out={outW}x{outH}"); // 一次性埋点令
            }
            catch (Exception ex)
            {
                AuraLog.Sink?.Invoke($"[Aura] 步[加工推理]异常本帧跳过加工轨（帧直通引擎）：{ex.Message}");
                enhanced = false;
            }
            if (enhanced && outW > 0 && outH > 0)
            {
                try
                {
                    StepLog("fx.upload", $"out={outW}x{outH}");
                    // 加工输出 → 2D 纹理（按内核实际输出尺寸上传）
                    _fxOutBb!.Rewind();
                    GLES20.GlActiveTexture(GLES20.GlTexture0);
                    GLES20.GlBindTexture(GLES20.GlTexture2d, _fxTexOut);
                    GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, outW, outH, 0, GlRgba, GlUnsignedByte, _fxOutBb);
                    StepLog("fx.upload.done", $"{outW}x{outH}"); // 一次性埋点令
                    _fxOutValid = true; // 上屏账：加工输出真上了纹理，静止帧才许占位（空纹理=黑屏，12-05 真机实锤）
                    fxFrame = true;
                    _fxSkipStreak = 0;
                }
                catch (Exception ex)
                {
                    AuraLog.Sink?.Invoke($"[Aura] 步[加工上纹理]异常本帧放弃加工帧（帧直通引擎）：{ex.Message}");
                    fxFrame = false;
                }
            }
        }
        else
        {
            // 静止帧复用上一加工帧：不推理、不重传纹理，合成时间线直接占位（不空拍）；
            // 占位前提=加工输出有效账在班（_fxOutValid）——纹理对象在≠屏上有加工后画面，
            // 账假时占位=黑屏顶掉直出帧（12-05 真机「没画偶尔闪一帧」根因，已修）。
            // 产出账照记（NotifyFrameReused）——屏上仍是加工后值，产出标记不得虚掉（显示准确性口径）
            fxFrame = _fxOutValid;
            if (fxFrame) stage.NotifyFrameReused();
            if (++_fxSkipStreak == 1 || _fxSkipStreak % 100 == 0)
                AuraLog.Sink?.Invoke($"[Aura] 静止帧跳过加工（连续 {_fxSkipStreak} 帧，复用上一加工帧，帧差={_lastDiffValue:0.000}）");

            // —— 静止定案+自愈（2026-12-05 17:0x 令「一次埋好一次修死」）——
            // 每个静止帧都比对读回指纹：OES 时间戳在进而指纹连续 100 帧不变=读回断账实锤，
            // 当场重建读回路径（资源作废下帧重建+账重置），不等下轮日志、不靠强制刷新硬扛。
            string fp = ReadbackFingerprint(curBuf, 4096);
            if (fp == _lastFingerprint && fp != "空" && fp != "读失败") _readbackStaleStreak++; else _readbackStaleStreak = 0;
            _lastFingerprint = fp;
            if (_readbackStaleStreak >= ReadbackStaleHealStreak
                && _oesAdvances > _oesAdvancesAtHeal)
            {
                AuraLog.Sink?.Invoke($"[Aura] 读回断账实锤自愈：OES 时间戳进了 {_oesAdvances - _oesAdvancesAtHeal} 次而读回内容连续 {_readbackStaleStreak} 帧不变（帧差恒 0 根因=读回路径断账），重建加工资源重读");
                _oesAdvancesAtHeal = _oesAdvances;
                _readbackStaleStreak = 0;
                _fxPrevValid = false; // A/B 交替账作废，下帧按首帧口径重读
                if (_fxResReady) FreeStageResources(); // 渲染线程本线程拆建，下帧 EnsureStageResources 重建
            }
            // 诊断日志（每 50 连跳一条）：进帧账/OES 账/指纹/亮度四账同框——
            // 指纹不变+亮度>0=源/解码器真在发同一帧（源侧实锤）；
            // 指纹不变+亮度≈0=读回黑（画坏或源黑），GL 错误码非零=我们画坏实锤。
            if (_fxSkipStreak % 50 == 0)
            {
                long arrived = System.Threading.Interlocked.Read(ref _framesArrived);
                long sinceArrival = Environment.TickCount64 - Volatile.Read(ref _lastArrivalMs);
                int glErr = 0;
                try { glErr = GLES20.GlGetError(); } catch { }
                AuraLog.Sink?.Invoke($"[Aura] 静止诊断（连跳 {_fxSkipStreak}）：进帧账={arrived}（最近进帧距今 {sinceArrival}ms） OES账={_oesAdvances} 读回指纹={fp} 读回亮度={ReadbackLuma(curBuf, 4096)}{(glErr != 0 ? $" GL错=0x{glErr:X}" : "")}");
            }
        }

        // —— 步5 合成轨：prev+cur 帧对喂内核合成口 → 中间帧上 2D 纹理（独立异常处理）——
        if (sceneChanged && _fxPrevValid)
        {
            try
            {
                StepLog("fx.blend", $"pair={_fxW}x{_fxH}");
                if (stage.BlendFrames(prevBuf, curBuf, _fxW, _fxH,
                        _fxFiBuf, _fxW * _fxH * 4))
                {
                    StepLog("fx.fiupload", $"fi={_fxW}x{_fxH}");
                    _fxFiBb!.Rewind();
                    GLES20.GlActiveTexture(GLES20.GlTexture0);
                    GLES20.GlBindTexture(GLES20.GlTexture2d, _fxTexFi);
                    GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, _fxW, _fxH, 0, GlRgba, GlUnsignedByte, _fxFiBb);
                    StepLog("fx.fiupload.done", $"{_fxW}x{_fxH}"); // 一次性埋点令
                    blendFrame = true;
                }
                else
                {
                    StepLog("fx.blend.ret", "ok=False"); // 一次性埋点令
                }
            }
            catch (Exception ex)
            {
                AuraLog.Sink?.Invoke($"[Aura] 步[合成]异常本帧跳过合成轨（帧直通引擎）：{ex.Message}");
                blendFrame = false;
            }
        }
        _fxPrevValid = true;
        return (fxFrame, blendFrame);
    }

    /// <summary>[AI步] 节流日志（老板 2026-12-05 12:40 令「每一步都输出日志」）：步进标记每帧必打
    /// （单槽零开销，崩溃转储随时可读）；日志行轻节流——首 10 帧逐步记、之后每 100 帧记一次。</summary>
    private void StepLog(string step, string detail)
    {
        AuraStepMark.Mark(step);
        if (_frameCount <= 10 || _frameCount % 100 == 0)
            AuraLog.Sink?.Invoke($"[AI步] n={_frameCount} {step} {detail}");
    }

    /// <summary>帧差检测（老板 2026-12-05 令）：两帧 RGBA 缓冲逐字节绝对差均值（0-255 尺度）。
    /// unsafe 指针直读（320x180x4≈230KB，一次线性扫约 0.1ms）；长度不齐或空指针=按「有变化」处理（从严）。</summary>
    private static unsafe float FrameDiffSad(IntPtr a, IntPtr b, int bytes)
    {
        if (a == IntPtr.Zero || b == IntPtr.Zero || bytes <= 0) return float.MaxValue; // 从严：异常按有变化
        byte* pa = (byte*)a, pb = (byte*)b;
        long acc = 0;
        // 8 字节步进快扫 + 尾部逐字节：绝对差按字节算（SaturatingSub 语义手写），RGBA 各通道同权足够判变化
        int i = 0;
        int end8 = bytes - (bytes % 8);
        for (; i < end8; i += 8)
        {
            for (int j = 0; j < 8; j++)
            {
                int d = pa[i + j] - pb[i + j];
                acc += d < 0 ? -d : d;
            }
        }
        for (; i < bytes; i++)
        {
            int d = pa[i] - pb[i];
            acc += d < 0 ? -d : d;
        }
        return (float)((double)acc / bytes);
    }

    /// <summary>读回内容指纹（2026-12-05 17:0x 静止诊断令）：前 n 字节（封顶 4096）简单滚动哈希，
    /// unsafe 指针直读一次线性扫（≈0.01ms）。同指纹连续出现=读回内容没变（读回断账或源真静止，
    /// 结合进帧账区分）；空指针=记「空」。仅诊断日志用，不参与任何判定。</summary>
    private static unsafe string ReadbackFingerprint(IntPtr buf, int maxBytes)
    {
        if (buf == IntPtr.Zero) return "空";
        try
        {
            byte* p = (byte*)buf;
            long h = 17;
            int n = maxBytes;
            for (int i = 0; i < n; i++)
                h = (h * 31 + p[i]) & 0xFFFFFFFFFFFFL;
            return h.ToString("X");
        }
        catch { return "读失败"; }
    }

    /// <summary>读回亮度（2026-12-05 17:1x 黑帧账）：前 n 字节均值（0-255 尺度，RGBA 四通道同权近似）。
    /// ≈0=读回黑帧（源黑或画坏，与指纹/进帧账合诊）；空指针=记「空」。仅诊断日志用。</summary>
    private static unsafe string ReadbackLuma(IntPtr buf, int maxBytes)
    {
        if (buf == IntPtr.Zero) return "空";
        try
        {
            byte* p = (byte*)buf;
            long acc = 0;
            for (int i = 0; i < maxBytes; i++) acc += p[i];
            return (acc / maxBytes).ToString();
        }
        catch { return "读失败"; }
    }

    /// <summary>加工资源懒建（渲染线程一次）：FBO+工作纹理+输出纹理+共享内存（HGlobal+DirectBuffer 包装）。</summary>
    private void EnsureStageResources()
    {
        AuraStepMark.Mark("fx.res.build"); // 步进：建加工资源
        try
        {
            // 加工 FBO + 320x180 颜色纹理（第一遍渲染目标）
            int[] tex = new int[1];
            GLES20.GlGenTextures(1, tex, 0);
            _fxColorTex = tex[0];
            GLES20.GlBindTexture(GLES20.GlTexture2d, _fxColorTex);
            GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, _fxW, _fxH, 0, GlRgba, GlUnsignedByte, null);
            int[] fbo = new int[1];
            GLES20.GlGenFramebuffers(1, fbo, 0);
            _fxFbo = fbo[0];
            GLES20.GlBindFramebuffer(GlFramebuffer, _fxFbo);
            GLES20.GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GLES20.GlTexture2d, _fxColorTex, 0);
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);

            // 内核输出纹理（2D，尺寸按内核实际输出在 TryStageInsert 上传）
            int[] outTex = new int[1];
            GLES20.GlGenTextures(1, outTex, 0);
            _fxTexOut = outTex[0];
            GLES20.GlBindTexture(GLES20.GlTexture2d, _fxTexOut);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);

            // 合成中间帧纹理（2D，320x180 同尺寸；能力独立 12-04）
            int[] fiTex = new int[1];
            GLES20.GlGenTextures(1, fiTex, 0);
            _fxTexFi = fiTex[0];
            GLES20.GlBindTexture(GLES20.GlTexture2d, _fxTexFi);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);

            // 共享内存：GL 读回与内核共用同一块（HGlobal + DirectBuffer 包装，零拷贝）。
            // 读回双缓冲 A/B 逐帧交替=prev/cur 帧对（免拷贝，能力独立 12-04）；加工输出与合成中间帧各一块。
            // 输出缓冲按封顶盒分配（老板 2026-12-05 令「源尺寸输入」：输入跟源，封顶只落输出端）；
            // 超限走内存保护账不建
            long capW4 = _outCapW > 0 ? _outCapW : (long)_fxW * 4;
            long capH4 = _outCapH > 0 ? _outCapH : (long)_fxH * 4;
            _fxOutBytes = capW4 * capH4 * 4;
            if (_fxOutBytes > 384L * 1024 * 1024)
            {
                _fxOversize = true;
                AuraLog.Sink?.Invoke($"[Aura] 加工站内存保护：源 {_fxW}x{_fxH} 输出盒 {capW4}x{capH4} 超限（{_fxOutBytes / 1024 / 1024}MB），加工/合成不喂帧直通");
                return;
            }
            _fxInBufA = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)((long)_fxW * _fxH * 4));
            _fxInBufB = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)((long)_fxW * _fxH * 4));
            _fxOutBuf = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)_fxOutBytes);
            _fxFiBuf = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)((long)_fxW * _fxH * 4));
            _fxInBbA = WrapDirectBuffer(_fxInBufA, (int)((long)_fxW * _fxH * 4));
            _fxInBbB = WrapDirectBuffer(_fxInBufB, (int)((long)_fxW * _fxH * 4));
            _fxOutBb = WrapDirectBuffer(_fxOutBuf, (int)_fxOutBytes);
            _fxFiBb = WrapDirectBuffer(_fxFiBuf, (int)((long)_fxW * _fxH * 4));
            _fxPrevValid = false;
            _fxReadFlip = false;
            _fxResReady = true;
            // 整帧预热（乙令 2026-12-04 拍板）：建站后立即空跑一帧内核，把模型首帧初始化（算子编译/内存池等）
            // 摊在这里，不落到用户第一帧。复用已分配的 _fxInBufA（内容无所谓，只为触发初始化）作输入、_fxOutBuf 作输出；
            // 计时落日志作首帧耗时基线数据点。非致命：预热失败不关站，后续真实帧照常走 TryStageInsert。
            // 本方法在渲染循环站在班旗 try 块内被调（看门狗已按站在班旗放宽），预热耗时不会误摘挂点。
            // 2026-12-05 真机实锤收口：预热改小尺寸（≤320x180 等比）——预热目的只是模型初始化，小帧同样达成；
            // 全尺寸预热在真机=首帧前先冻几秒到几十秒（Sd320 落地前 1080P 预热=几十块切块推理），出音不出画同根。
            try
            {
                AuraStepMark.Mark("fx.preheat"); // 步进：整帧预热（模型初始化）
                int pw = Math.Min(_fxW, 320), ph = Math.Min(_fxH, Math.Max(1, _fxH * 320 / Math.Max(1, _fxW)));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (_frameStage?.EnhanceFrame(_fxInBufA, (int)((long)_fxW * _fxH * 4), pw, ph,
                        _fxOutBuf, (int)_fxOutBytes, 0, 0, out var ow, out var oh) == true)
                {
                    sw.Stop();
                    AuraLog.Sink?.Invoke($"[Aura] 加工站预热完成：首帧内核耗时 {sw.ElapsedMilliseconds}ms（{pw}x{ph} → {ow}x{oh}，乙令整帧预热）");
                }
                else
                {
                    AuraLog.Sink?.Invoke("[Aura] 加工站预热未过（内核返回 false），不关站，真实帧照常尝试");
                }
            }
            catch (Exception preheatEx)
            {
                AuraLog.Sink?.Invoke($"[Aura] 加工站预热异常不致命，帧直通兜底：{preheatEx.Message}");
            }
            AuraLog.Sink?.Invoke($"[Aura] 加工站资源就绪（输入跟源 {_fxW}x{_fxH} → 输出盒 {capW4}x{capH4}{(_outCapW > 0 ? "，封顶生效" : "，不封顶")}，双轨读回双缓冲）");
        }
        catch (Exception ex)
        {
            FreeStageResources();
            AuraLog.Sink?.Invoke($"[Aura] 加工站资源创建失败，帧直通引擎：{ex.Message}");
        }
    }

    /// <summary>把原生内存包成 DirectBuffer（JNIEnv.NewDirectByteBuffer 返回本地引用 nint，
    /// 转托管包装交 GC 托管生命周期；包装失败抛异常交加工站关站兜底）。</summary>
    private static Java.Nio.ByteBuffer WrapDirectBuffer(IntPtr buf, int len)
    {
        nint h = JNIEnv.NewDirectByteBuffer(buf, len);
        if (h == 0) throw new InvalidOperationException("DirectBuffer 包装失败（JNIEnv.NewDirectByteBuffer 不可用）");
        return Java.Lang.Object.GetObject<Java.Nio.ByteBuffer>(h, JniHandleOwnership.TransferLocalRef)
            ?? throw new InvalidOperationException("DirectBuffer 包装转换失败");
    }

    /// <summary>释放加工站资源（GL 对象仅渲染线程调；HGlobal 幂等，异常路径与退场路径都安全）。</summary>
    private void FreeStageResources()
    {
        _fxResReady = false;
        _fxOutValid = false; // 纹理随重建作废，占位账同步清（重建后空纹理不许占位）
        try
        {
            if (_fxFbo != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _fxFbo }, 0); _fxFbo = 0; }
            if (_fxColorTex != 0) { GLES20.GlDeleteTextures(1, new[] { _fxColorTex }, 0); _fxColorTex = 0; }
            if (_fxTexOut != 0) { GLES20.GlDeleteTextures(1, new[] { _fxTexOut }, 0); _fxTexOut = 0; }
            if (_fxTexFi != 0) { GLES20.GlDeleteTextures(1, new[] { _fxTexFi }, 0); _fxTexFi = 0; }
        }
        catch { /* GL 上下文已失等边界：HGlobal 释放不依赖 GL */ }
        foreach (var p in new[] { _fxInBufA, _fxInBufB, _fxOutBuf, _fxFiBuf })
        {
            if (p != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(p);
        }
        _fxInBufA = IntPtr.Zero;
        _fxInBufB = IntPtr.Zero;
        _fxOutBuf = IntPtr.Zero;
        _fxFiBuf = IntPtr.Zero;
        _fxInBbA = null;
        _fxInBbB = null;
        _fxOutBb = null;
        _fxFiBb = null;
        _fxPrevValid = false;
    }

    /// <summary>把任意 4x4 矩阵灌入上传缓冲并喂给着色器（加工第二遍恒等矩阵用）。</summary>
    private void UploadMatrix(int location, float[] m)
    {
        if (location < 0 || _texMatrixBuf is null) return;
        _texMatrixBuf.Clear();
        _texMatrixBuf.Put(m);
        _texMatrixBuf.Position(0);
        GLES20.GlUniformMatrix4fv(location, 1, false, _texMatrixBuf);
    }

    private void RenderOutput(bool fxFrame = false, bool blendFrame = false)
    {
        if (_dpy is null || _ctx is null || _outSurface is null) return;
        // vc167 刀⑤：EGL 出口失败不再静默——MakeCurrent/SwapBuffers 任一失败连续超阈值即置失活旗，
        // 内核看门狗（B15/R1）摘引擎回直出。原实现吞掉失败：首帧后出口失效=引擎活着却永不出画，
        // 心跳照跳看门狗失明，真机 vc166 实锤「只出一帧冻住」。
        if (!EGL14.EglMakeCurrent(_dpy, _outSurface, _outSurface, _ctx))
        {
            MarkEglFailure("MakeCurrent");
            return;
        }
        AuraStepMark.Mark("out.makecurrent"); // 步进：出口就绪（出画段）
        // 合成时间线（老板 2026-12-05 00:2x 令「合」定稿）：加工帧与直出帧按时间戳合成同一条流——
        // 每一拍取「该时刻已就绪的最高质量帧」：加工帧就绪则占位，未就绪由合成中间帧顶上，
        // 再未就绪由直出帧顶上；不相加、不重复、不空拍（旧「加工一次+合成二次出画」相加模式退位）。
        // 已知代价：加工帧锐利/直出帧偏软的「清晰度呼吸感」，缓解=直出帧轻处理对齐 + 高算力机型直出占比趋零。
        bool fxPath;
        int tex;
        if (fxFrame) { fxPath = true; tex = _fxTexOut; }        // 加工帧：最高质量，占位
        else if (blendFrame) { fxPath = true; tex = _fxTexFi; }    // 加工未就绪：合成中间帧顶上
        else { fxPath = false; tex = 0; }                        // 双未就绪：直出帧顶上（不空拍）
        GLES20.GlViewport(0, 0, _outW, _outH);
        AuraStepMark.Mark("out.draw"); // 步进：绘制（fxPath 决定加工帧/中间帧/直出帧）
        DrawFrame(fxPath, tex);
        if (!EGL14.EglSwapBuffers(_dpy, _outSurface))
        {
            MarkEglFailure("SwapBuffers");
            return;
        }
        AuraStepMark.Mark("out.swap"); // 步进：出画完成（上屏）
        _renderWatch.RecordSuccess(); // 出口恢复：清失败账，间歇失败不误伤
        if (!_firstOnScreenLogged)
        {
            _firstOnScreenLogged = true;
            AuraLog.Sink?.Invoke($"[Aura] 挂点#{_sinkId} 首帧上屏：第{_frameCount}帧（{(fxPath ? "加工" : "直出")}），距建 {Environment.TickCount64 - _bornMs}ms");
        }
        AuraVideoEngine.NoteFirstFrameOnScreen(); // 首帧上屏信号（12-05 音画同出令：音频闸门据此放行）
    }

    /// <summary>画一帧到当前出口：fxPath=true 走 2D 纹理（加工/合成输出，恒等矩阵——翻转已在第一遍处理），
    /// false 走原 OES 直渲（站关=零差异零开销）。</summary>
    private void DrawFrame(bool fxPath, int fxTex)
    {
        if (fxPath)
        {
            // 加工帧路径：2D 纹理走同一套音画质映射（OutputFragSrc2D 与 OES 版逐字一致）。
            GLES20.GlUseProgram(_fxProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GLES20.GlTexture2d, fxTex);
            GLES20.GlUniform1i(_fxLocTex, 0);
            UploadMatrix(_fxLocTexMatrix, _fxIdentity);
        }
        else
        {
            // 原路径：外部 OES 纹理直渲（站关=零差异零开销）
            GLES20.GlUseProgram(_program);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
            GLES20.GlUniform1i(_locTex, 0);
            UploadTexMatrix(_locTexMatrix); // vc167 刀④：套变换矩阵，画面正立
        }
        int locExposure = fxPath ? _fxLocExposure : _locExposure;
        int locContrast = fxPath ? _fxLocContrast : _locContrast;
        int locSaturation = fxPath ? _fxLocSaturation : _locSaturation;
        int locPeak = fxPath ? _fxLocPeak : _locPeak;
        int locLocal = fxPath ? _fxLocLocal : _locLocal;
        int locStd = fxPath ? _fxLocStd : _locStd;
        int locGamma = fxPath ? _fxLocGamma : _locGamma;
        GLES20.GlUniform1f(locExposure, _uniforms.Exposure);
        GLES20.GlUniform1f(locContrast, _uniforms.Contrast);
        GLES20.GlUniform1f(locSaturation, _uniforms.Saturation);
        GLES20.GlUniform1f(locPeak, _uniforms.PeakNits);
        GLES20.GlUniform1f(locLocal, _uniforms.LocalStrength);
        GLES20.GlUniform1f(locStd, _uniforms.Standard);
        GLES20.GlUniform1f(locGamma, _uniforms.Gamma);
        DrawQuad();
    }

    /// <summary>vc167 刀⑤：EGL 出口失败计账（断账器纯逻辑见 AuraRenderWatch，控制台可模拟）。
    /// 首败与达限都上报并带 eglGetError 错误码——真机日志据此定位断因（窗口面失效/分配失败/上下文丢失各不同码）。</summary>
    private void MarkEglFailure(string what)
    {
        var err = EGL14.EglGetError();
        if (_renderWatch.RecordFailure())
        {
            _failed = true;
            AuraLog.Sink?.Invoke($"[Aura] EGL 出口连续失败 {_renderWatch.FailStreak} 次（{what}，eglError=0x{err:X}），置失活旗交看门狗回直出");
        }
        else if (_renderWatch.FailStreak == 1)
        {
            AuraLog.Sink?.Invoke($"[Aura] EGL 出口首次失败（{what}，eglError=0x{err:X}）");
        }
    }

    /// <summary>vc167 刀④：把 SurfaceTexture 变换矩阵灌入上传缓冲并喂给着色器（绑定只认 FloatBuffer 重载）。</summary>
    private void UploadTexMatrix(int location)
    {
        if (location < 0 || _texMatrixBuf is null) return;
        _texMatrixBuf.Clear();
        _texMatrixBuf.Put(_texMatrix);
        _texMatrixBuf.Position(0);
        GLES20.GlUniformMatrix4fv(location, 1, false, _texMatrixBuf);
    }

    private void DrawQuad()
    {
        if (_quadBuf == 0) return;
        GLES20.GlClearColor(0f, 0f, 0f, 1f);
        GLES20.GlClear(GlColorBufferBit);
        GLES20.GlBindBuffer(GlArrayBuffer, _quadBuf);
        // stride=16：pos.xy + uv.xy
        GLES20.GlVertexAttribPointer(0, 2, GLES20.GlFloat, false, 16, 0);
        GLES20.GlEnableVertexAttribArray(0);
        GLES20.GlVertexAttribPointer(1, 2, GLES20.GlFloat, false, 16, 8);
        GLES20.GlEnableVertexAttribArray(1);
        // 对角裁切修方（老板 2026-12-05 真机令）：三角带第二三角形在真机整块黑（斜边恰为对角线），
        // 顶点/着色器/状态静态排查均无差异——改显式双三角形（TRIANGLES 6 顶点，几何与 strip 完全等价），
        // 绕开驱动对 strip 折叠序的处理差异；cull 关闭，绕向不影响可见性。
        GLES20.GlDrawArrays(GlTriangles, 0, 6);
        GLES20.GlBindBuffer(GlArrayBuffer, 0);
    }

    private void InitQuadBuffer()
    {
        // 全屏四边形：pos(±1) + uv(0..1)，显式双三角形 6 顶点（T1=v0v1v2 左下半，T2=v2v1v3 右上半，与 strip 等价）
        float[] verts = {
            -1f, -1f, 0f, 0f,
             1f, -1f, 1f, 0f,
            -1f,  1f, 0f, 1f,
            -1f,  1f, 0f, 1f,
             1f, -1f, 1f, 0f,
             1f,  1f, 1f, 1f,
        };
        int[] buf = new int[1];
        GLES20.GlGenBuffers(1, buf, 0);
        _quadBuf = buf[0];
        GLES20.GlBindBuffer(GlArrayBuffer, _quadBuf);
        var bb = Java.Nio.ByteBuffer.AllocateDirect(verts.Length * 4)!.Order(Java.Nio.ByteOrder.NativeOrder()!);
        var fb = bb.AsFloatBuffer();
        fb.Put(verts);
        fb.Position(0);
        GLES20.GlBufferData(GlArrayBuffer, verts.Length * 4, fb, GLES20.GlStaticDraw);
        GLES20.GlBindBuffer(GlArrayBuffer, 0);
    }

    private void TeardownGl()
    {
        try
        {
            FreeStageResources(); // 加工共享内存与 GL 对象（幂等，异常路径已释放则空跑）
            if (_dpy is null) return;
            if (_outSurface is not null) EGL14.EglDestroySurface(_dpy, _outSurface);
            if (_ctx is not null) EGL14.EglDestroyContext(_dpy, _ctx);
            // EglTerminate 已摘（12-05 首启黑屏真机实锤，eglError=0x300D=EGL_BAD_SURFACE）：
            // EGL display 进程全局唯一，挂点拆场 Terminate 会把别的在班挂点的面/上下文一起杀掉——
            // 首启取票轮换+画质爬档挂点连续重建时，每个新挂点的出画面都被上一个的退场终结，
            // SwapBuffers 永久失败=黑屏出声不出画，退出重进（单挂点）才恢复。只拆自己的面和上下文。
        }
        catch { /* 退场竞态无害 */ }
        _outSurface = null;
        _ctx = null;
        _dpy = null;
    }

    public void Dispose()
    {
        lock (_disposeLock)
        {
            if (_disposed) return;
            _disposed = true;
            _frameEvent.Set();
            bool joined = false;
            try { joined = _thread.Join(1000); } catch { }
            // join 超时=渲染线程正跑秒级 AI 推理（真机实锤 1080p 首帧 6320ms）——出口 EGL 面还占着
            // 壳层面的生产者槽位，下一个挂点在同一面上建窗口面首拍 SwapBuffers 必败 0x300D=黑屏
            // （2026-12-05 16:07 真机日志实锤：每次拆建后新挂点首拍必败）。跨线程拆出口面放槽位
            // （EglDestroySurface 线程安全；渲染线程退场 TeardownGl 见 null 幂等跳过）。
            if (!joined)
            {
                TeardownOutSurfaceCrossThread();
                // join 超时后必须等渲染线程真退场再拆资源（2026-12-05 16:5x 真机闪退实锤）：渲染线程还在跑
                // 秒级 AI 推理时本方法提前返回，调用方随即拆共享加工站/进出面——推理中资源被释放=堆踩踏
                // （崩在 ncnn 图层调系统库，si_addr 不在任何映射）。退场方是后台线程，等得起；
                // 10 秒封顶防极端长推理卡死退场（超顶再拆=尽力而为，串行闸已把并发进站堵死）。
                var retireWait = System.Diagnostics.Stopwatch.StartNew();
                try { _thread.Join(10000); } catch { }
                AuraLog.Sink?.Invoke($"[Aura] 挂点#{_sinkId} 退场：渲染线程忙，归位等 {retireWait.ElapsedMilliseconds}ms（10 秒封顶）");
            }
            CleanupManaged();
            AuraLog.Sink?.Invoke($"[Aura] 挂点#{_sinkId} 退场完成（存活 {Environment.TickCount64 - _bornMs}ms）");
        }
    }

    /// <summary>跨线程拆出口 EGL 面（仅退场竞态用）：放还壳层面的生产者槽位，防下一个挂点首拍 0x300D。</summary>
    private void TeardownOutSurfaceCrossThread()
    {
        try
        {
            var dpy = _dpy;
            var outSurface = _outSurface;
            if (dpy is null || outSurface is null) return;
            EGL14.EglDestroySurface(dpy, outSurface);
            _outSurface = null; // 渲染线程退场 TeardownGl 见 null 幂等跳过（_dpy/_ctx 仍归渲染线程拆）
            AuraLog.Sink?.Invoke("[Aura] 退场竞态：渲染线程忙（AI 推理未归），出口面跨线程拆还槽位");
        }
        catch { /* 退场竞态无害 */ }
    }

    private void CleanupManaged()
    {
        try { _inputSurface.Release(); _inputSurface.Dispose(); } catch { }
        try { _texture.Release(); _texture.Dispose(); } catch { }
    }
}
