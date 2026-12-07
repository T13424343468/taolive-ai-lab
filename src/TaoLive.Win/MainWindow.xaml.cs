using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TaoLive.Contracts;

namespace TaoLive.Win;

/// <summary>
/// Win 端主窗：v5 黑底框线沉浸式落码。
/// 界面层只调 L4 契约层接口（IChannelService/IPlaybackService/…），不碰数据层；
/// 内核实例由本壳创建并注入组合根，MediaPlayer 经内核 UnderlyingPlayer 交给 MediaPlayerElement 呈现。
/// </summary>
public sealed partial class MainWindow : Window
{
    public static MainWindow? Instance { get; private set; }

    // 内核由端壳持有（工厂注入组合根），便于音量/静音/交换链接线
    private readonly TaoLive.Kernel.Win.MediaFoundationKernel _kernel = new();

    private IChannelService? _channels;
    private IPlaybackService? _playback;
    private ISourceService? _sources;
    private IFavoriteService? _favorites;
    private IUserEpgService? _epg;
    private IUserSettingsService? _settings;
    private IWatchStatsService? _watchStats;

    private bool _precheckEnabled = true;  // PC对齐批⑱：预检车道运行时账（存档 precheck_enabled，默认开）
    private string? _qualityTier;          // PC对齐批④：当前画质档名（换源重套码率上限用）

    private readonly ObservableCollection<string> _channelItems = new();
    private readonly ObservableCollection<SourceRow> _sourceItems = new();
    private readonly ObservableCollection<string> _epgItems = new();
    private List<SourceInfo> _channelSourceList = new(); // 当前台源清单（在播源标记跟刷用，与备源列表同序）
    private string? _markedSourceUrl; // 在播源标记上一拍（URL 变了才重刷，老板 2026-12-04 令）

    private IReadOnlyList<ChannelInfo> _loaded = [];
    private string? _category;
    private int _offset;
    private bool _hasMore = true;
    private bool _loadingPage;
    private long _currentChannelId;
    private bool _isFavorite;
    private bool _pipOn;
    private bool _muted;
    private DateTime _playRequestedAt;
    private string? _pendingDigits;
    private DispatcherTimer? _digitTimer;
    private DispatcherTimer? _clockTimer;
    private DispatcherTimer? _sessionTimer;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _diagTimer;
    private TaoLive.Session.SessionManager? _sessions;

    // PC对齐批状态账：页签按钮（计数回填）、连播起点、最近错误环形账（⑰诊断用）
    private readonly Dictionary<string, Button> _tabButtons = new();
    private DateTime? _playingSince;
    private readonly Queue<string> _errorRing = new();

    public MainWindow()
    {
        InitializeComponent();
        Instance = this;
        ExtendsContentIntoTitleBar = true;
        Title = "TaoLive";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "TaoLive.ico"));
        // 标题栏修红（老板真机令 2026-12-03）：自绘区声明为拖拽区；系统三键透明底+主题前景色，
        // 不再「一块黑浮三个原生按钮」；自绘按钮右侧已留 148px 避让（XAML）。
        SetTitleBar(TitleBar);
        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        // 色结构体是 Windows.UI.Color（WinRT 投影保留），Colors 静态类才在 Microsoft.UI 下——
        // 两轮云测 CS0234 实锤口径：命名色用 Microsoft.UI.Colors，自定色用 Windows.UI.Color.FromArgb
        tb.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 160, 168, 180);
        tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, 96, 102, 112);
        tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(255, 42, 48, 58);
        tb.ButtonHoverForegroundColor = Microsoft.UI.Colors.White;
        tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(255, 56, 64, 76);
        tb.ButtonPressedForegroundColor = Microsoft.UI.Colors.White;

        ChannelList.ItemsSource = _channelItems;
        SourceList.ItemsSource = _sourceItems;
        EpgList.ItemsSource = _epgItems;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => ClockText.Text = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        _clockTimer.Start();

        // 弱灌检测泵（静默重连极致化批，老板 2026-12-03 拍板 D）：PC 端此前未跑会话 Tick，
        // 弱灌检测/热备预热/变速追帧全空转；1 秒拍与手机/电视同口径。
        // 会话管理器在 OnHostReady 装配（组合根 InitHostAsync 完成前 Services 为空，云测 NRE 实修），
        // 泵先空转，_sessions 就绪即自然接上。
        _sessionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _sessionTimer.Tick += (_, _) =>
        {
            try { _sessions?.Tick(); } catch { }
            PumpNetAssist(); // 双通道竞速（老板 2026-12-03 拍板）：WiFi 辅路按水位档出手/退下
            UpdateKpis();    // 水位/状态灯/连播 KPI（PC对齐批⑩⑫）：1 秒拍同泵刷新
        };
        _sessionTimer.Start();

        HookChannelListScroll();
    }

    /// <summary>组合根初始化失败红灯（Internal 口径），不让用户对黑屏猜。</summary>
    public void ShowHostError(string message)
    {
        NowPlayingText.Text = $"初始化失败：{message}";
        NowPlayingText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Microsoft.UI.Colors.IndianRed);
    }

    /// <summary>UI 派发：后台线程事件统一入队 UI 线程（关停期入队失败即丢，不致命）。</summary>
    private void OnUi(Action action) => DispatcherQueue.TryEnqueue(() => action());

    /// <summary>组合根就绪：解析 L4 服务、挂事件、灌首屏频道。</summary>
    public void OnHostReady()
    {
        var sp = TaoLive.App.AppHost.Services;
        _channels = (IChannelService)sp.GetService(typeof(IChannelService))!;
        _playback = (IPlaybackService)sp.GetService(typeof(IPlaybackService))!;
        _sources = (ISourceService)sp.GetService(typeof(ISourceService))!;
        _favorites = (IFavoriteService)sp.GetService(typeof(IFavoriteService))!;
        _epg = (IUserEpgService)sp.GetService(typeof(IUserEpgService))!;
        _settings = (IUserSettingsService)sp.GetService(typeof(IUserSettingsService))!;
        _watchStats = (IWatchStatsService)sp.GetService(typeof(IWatchStatsService))!;
        _sessions = (TaoLive.Session.SessionManager)sp.GetService(typeof(TaoLive.Session.SessionManager))!;

        // 播放事件统一派发 UI 线程（修红自查 2026-12-03）：会话层状态事件在线程池/内核线程触发
        // （PlaybackSession.SetState 调用链带 ConfigureAwait(false)），直更 XAML 即跨线程——
        // WinUI3 跨线程碰控件是 0xc000027b stowed exception 同源写法，且 KPI/浮层/按钮文案静默失效。
        _playback.StateChanged += (s, e) => OnUi(() => OnStateChanged(s, e));
        _playback.SourceSwitched += (s, e) => OnUi(() => OnSourceSwitched(s, e));
        _playback.ErrorOccurred += (s, e) => OnUi(() => OnPlaybackError(s, e));

        // 多源叠加加速总闸读档（定稿条 1，老板 2026-12-03 拍板；PC 端对齐批）：开关默认关；
        // 总闸开=主装载走共享水代理，几路进水叠着喂画面；关=回单链路
        _ = ReadBoostGateAsync();
        // 音画质增强读档（Win 端 AI 落地批 2026-12-04，老板令「Win端也要全面对齐上云」）：
        // 开关默认开（老板 2026-12-04 00:54 令全线默认开），读档即生效并回填开关显示
        _ = ReadAuraGateAsync();
        // 双通道竞速（老板 2026-12-03 拍板「网线主路+WiFi 辅路」）：网线走系统默认路由不动，
        // WiFi 辅路套接字绑 WiFi 网卡本地地址，两条物理通道一起拉流；进程级一份，会话泵喂水位账
        _netAssist = new NetAssist(() => _sessions?.Current?.CurrentSource, TaoLive.Session.Standby.SharedSegmentLibrary.Shared);

        BuildCategoryTabs();
        BuildSettingsDrawer();
        StartBackgroundJobs();                    // 后台调度补齐（PC对齐批 2026-12-04）：探活/订阅两拍，手机电视同款
        _ = StartupSubscriptionRefreshAsync();    // 源订阅启动刷新（PC对齐批 2026-12-04）：开关默认开
        _ = LoadChannelsAsync(reset: true);
        _ = ApplyTuningFromStoreAsync();          // 死旋钮下发（PC对齐批③）：启动读档即生效
        _ = ApplyAppearanceFromStoreAsync();      // 主题/字号档（PC对齐批⑤）：启动读档
        _ = CountCategoriesAsync();               // 页签计数（PC对齐批⑦）：后台点数回填
        if (TaoLive.Win.App.AutoplayIndex > 0)
            _ = RunAutoplayAsync(TaoLive.Win.App.AutoplayIndex);
        else
            _ = StartHabitAutoplayAsync();        // 开机默认台（PC对齐批②）：无 --autoplay 时按常看习惯起播
    }

    // ============ 设置抽屉（原型同构：档位即选即存，跨启动记忆） ============

    /// <summary>多源叠加加速总闸读档（PC 端对齐批）：设置档跨启动记忆，读档即生效并回填开关显示。</summary>
    private async Task ReadBoostGateAsync()
    {
        if (_settings is null) return;
        try
        {
            // 默认开令迁移（老板 2026-12-04 令「所有开关默认都开启的你要确认好」）：旧版默认关曾写档
            // "0" 的，升级后一次性纠正为开；迁移只跑一次，此后显式关闭照常尊重（与手机/电视端一比一）
            var migrated = await _settings.GetSettingAsync("migrated_switches_default_on", CancellationToken.None);
            if (migrated != "1")
            {
                await _settings.SetSettingAsync("multisource_boost", "1", CancellationToken.None);
                await _settings.SetSettingAsync("autostart", "1", CancellationToken.None);
                await _settings.SetSettingAsync("migrated_switches_default_on", "1", CancellationToken.None);
            }
            var v = await _settings.GetSettingAsync("multisource_boost", CancellationToken.None);
            var on = v != "0"; // 默认开令 2026-12-04 重申：未存档=开，显式关过才关（对齐音画质口径）
            TaoLive.Session.Standby.SharedSegmentLibrary.MasterEnabled = on;
            SwBoost.IsOn = on;   // 回填显示（触发 Toggled 写回同值，幂等无害）
        }
        catch { /* 读档失败按默认关走 */ }
    }

    /// <summary>多源叠加加速开关（PC 端对齐批，老板 2026-12-03 拍板）：即时生效不打断播放；
    /// 关=库清账回单链路。双通道：网线主路+WiFi 辅路（NetAssist 按水位档出手/退下）。</summary>
    private async void OnBoostToggled(object sender, RoutedEventArgs args)
    {
        var on = ((ToggleSwitch)sender).IsOn;
        TaoLive.Session.Standby.SharedSegmentLibrary.MasterEnabled = on;
        if (!on) TaoLive.Session.Standby.SharedSegmentLibrary.Shared.Clear();   // 关=回单链路：库清账一点不多拉
        if (_settings is not null)
            await _settings.SetSettingAsync("multisource_boost", on ? "1" : "0", CancellationToken.None);
    }

    /// <summary>双通道竞速泵（会话泵 1 秒拍内调）：WiFi 辅路按水位档出手/退下；
    /// 网线与 WiFi 只在线一条时辅助路惰性旁路，单通道不白拉。</summary>
    private void PumpNetAssist()
    {
        if (_netAssist is null) return;
        var session = _sessions?.Current;
        var concrete = session as TaoLive.Session.PlaybackSession;
        long? water = concrete is null ? null : Math.Max(0, concrete.BufferedStockMs);
        _netAssist.OnWaterSample(water, session?.State == PlaybackState.Playing);
    }

    private NetAssist? _netAssist; // WiFi 辅路（双通道竞速；OnHostReady 建，进程级一份）

    private async void BuildSettingsDrawer()
    {
        // 死旋钮下发（PC对齐批③）：每个档位选择即落档并即时下发运行时（AdvancedTuning/内核/调度器）
        BuildSeg(SegBufTier, new[] { "1.2s", "7s", "30s", "120s", "不限制" }, "buf_tier", "7s", ApplyBufTier); // 老板 12-04 令：加 7s 档并设为默认
        BuildSeg(SegQuality, new[] { "智能", "流畅", "标清", "高清", "超清", "蓝光" }, "quality", "智能", ApplyQualityCap);
        BuildSeg(SegCap, new[] { "4", "6", "8" }, "cap_per_min", "6", ApplyCapPerMin);
        BuildSeg(SegProbeHunger, new[] { "30s", "60s", "120s", "300s" }, "probe_hunger", "60s", ApplyProbeHunger);
        BuildSeg(SegPreheatHunger, new[] { "60s", "120s", "300s", "600s" }, "preheat_hunger", "60s", ApplyPreheatHunger);
        // 主题/字号档（PC对齐批⑤）：墨=浅底、夜=深底（出厂夜）；字号 小14/中16/大18
        BuildSeg(SegTheme, new[] { "夜", "墨" }, "theme", "夜", v => ApplyTheme(v));
        BuildSeg(SegFont, new[] { "小", "中", "大" }, "font_size", "中", v => ApplyFont(v));
        if (_settings is not null)
        {
            var v = await _settings.GetSettingAsync("autostart", CancellationToken.None);
            SwAutostart.IsOn = v != "0"; // 默认开令 2026-12-04 重申：未存档=开，对齐手机/电视口径
            var pc = await _settings.GetSettingAsync("precheck_enabled", CancellationToken.None);
            SwPrecheck.IsOn = pc != "0"; // 预检开关（PC对齐批⑱）：对齐电视版口径默认开
            _precheckEnabled = pc != "0";
            var q = await _settings.GetSettingAsync("quality", CancellationToken.None);
            ApplyQualityCap(q); // PC对齐批④：启动按存档画质档套码率上限
        }
    }

    // ============ 画质档→码率上限（PC对齐批④）：对齐电视版 ApplyKernelBitrateCap 口径 ============

    /// <summary>档位→码率上限：智能=null 不设限，其余按 BitrateCapLadder 档位表钳制；选档即下发内核。</summary>
    private void ApplyQualityCap(string? opt)
    {
        _qualityTier = opt;
        long? cap = opt switch
        {
            "流畅" => TaoLive.Session.BitrateCapLadder.Fluent,
            "标清" => TaoLive.Session.BitrateCapLadder.Sd,
            "高清" => TaoLive.Session.BitrateCapLadder.Hd,
            "超清" => TaoLive.Session.BitrateCapLadder.Fhd,
            "蓝光" => TaoLive.Session.BitrateCapLadder.Bluray,
            _ => null, // 智能或未知档：不设限
        };
        _kernel.ApplyMaxVideoBitrate(cap);
    }

    /// <summary>档位构建：选中即存档并回调下发（onPicked 可空=纯存档档位）。</summary>
    private void BuildSeg(StackPanel host, string[] options, string key, string fallback, Action<string>? onPicked = null)
    {
        host.Children.Clear();
        foreach (var opt in options)
        {
            var b = new Button { Content = opt, Style = (Style)Application.Current.Resources["GhostButton"] };
            b.Click += async (_, _) =>
            {
                foreach (var c in host.Children.OfType<Button>()) c.Opacity = 0.5;
                b.Opacity = 1.0;
                if (_settings is not null)
                    await _settings.SetSettingAsync(key, opt, CancellationToken.None);
                onPicked?.Invoke(opt);
            };
            host.Children.Add(b);
        }
        _ = MarkSegAsync(host, key, fallback);
    }

    private async Task MarkSegAsync(StackPanel host, string key, string fallback)
    {
        var cur = fallback;
        if (_settings is not null)
        {
            var v = await _settings.GetSettingAsync(key, CancellationToken.None);
            if (!string.IsNullOrEmpty(v)) cur = v;
        }
        foreach (var c in host.Children.OfType<Button>())
            c.Opacity = (c.Content as string) == cur ? 1.0 : 0.5;
    }

    private void OnAutostartToggled(object sender, RoutedEventArgs args)
    {
        var ts = (ToggleSwitch)sender;
        using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
        if (run is null) return;
        if (ts.IsOn)
        {
            var exe = Environment.ProcessPath ?? string.Empty;
            if (exe.Length > 0) run.SetValue("TaoLive", $"\"{exe}\"");
        }
        else if (run.GetValue("TaoLive") is not null) run.DeleteValue("TaoLive");
        _ = _settings?.SetSettingAsync("autostart", ts.IsOn ? "1" : "0", CancellationToken.None);
    }

    // ============ 死旋钮下发（PC对齐批③）：档位 → AdvancedTuning → 内核/会话/调度器 ============

    /// <summary>启动读档：四个旋钮 + 外观两档统一从设置库恢复并即时下发（改档即生效，重启不回默认）。</summary>
    private async Task ApplyTuningFromStoreAsync()
    {
        if (_settings is null) return;
        try
        {
            var buf = await _settings.GetSettingAsync("buf_tier", CancellationToken.None);
            if (!string.IsNullOrEmpty(buf)) ApplyBufTier(buf);
            var cap = await _settings.GetSettingAsync("cap_per_min", CancellationToken.None);
            if (!string.IsNullOrEmpty(cap)) ApplyCapPerMin(cap);
            var probe = await _settings.GetSettingAsync("probe_hunger", CancellationToken.None);
            if (!string.IsNullOrEmpty(probe)) ApplyProbeHunger(probe);
            var preheat = await _settings.GetSettingAsync("preheat_hunger", CancellationToken.None);
            if (!string.IsNullOrEmpty(preheat)) ApplyPreheatHunger(preheat);
        }
        catch { /* 读档失败按出厂档走 */ }
    }

    /// <summary>缓冲档位（PC对齐批③）：档值=出画门槛（起播水位），映射缓冲三档后即时下发内核——
    /// 7s=出厂默认（老板 12-04 令）；1.2s=快出画；30s/120s 抬门槛换更稳起播；不限制=不设出画门槛立即出画。
    /// ApplyBuffer 内部钳制 起播≤播放中≤上限，乱序档位自动归位。</summary>
    private void ApplyBufTier(string opt)
    {
        var startMs = opt switch
        {
            "7s" => 7_000L,
            "1.2s" => 1_200L,
            "30s" => 30_000L,
            "120s" => 120_000L,
            _ => 0L, // 不限制=不设出画门槛
        };
        TaoLive.Foundation.AdvancedTuning.ApplyBuffer(startMs,
            TaoLive.Foundation.AdvancedTuning.OngoingWatermarkMs,
            TaoLive.Foundation.AdvancedTuning.MaxBufferMs);
        PushBufferToKernel();
    }

    /// <summary>防快切闸档（PC对齐批③）：次/分钟 → AdvancedTuning.FailoverCapPerMin，会话覆盖档同步。</summary>
    private void ApplyCapPerMin(string opt)
    {
        if (!int.TryParse(opt, out var cap)) return;
        TaoLive.Foundation.AdvancedTuning.Apply(
            TaoLive.Foundation.AdvancedTuning.SelfHealFailGate, TaoLive.Foundation.AdvancedTuning.SelfHealReprobeMs,
            TaoLive.Foundation.AdvancedTuning.ListCacheSec, TaoLive.Foundation.AdvancedTuning.RetryBaseMs,
            TaoLive.Foundation.AdvancedTuning.RetryMaxMs, TaoLive.Foundation.AdvancedTuning.PrefetchWindowSec,
            TaoLive.Foundation.AdvancedTuning.LiveLagSec, cap,
            TaoLive.Foundation.AdvancedTuning.StarveProbeSec, TaoLive.Foundation.AdvancedTuning.StarvePreheatSec);
        PushTuningToRuntime();
    }

    /// <summary>探活道饥饿阈值（PC对齐批③）：秒 → AdvancedTuning.StarveProbeSec，统一发令处同步。</summary>
    private void ApplyProbeHunger(string opt)
    {
        var sec = ParseSecOpt(opt, 60);
        TaoLive.Foundation.AdvancedTuning.Apply(
            TaoLive.Foundation.AdvancedTuning.SelfHealFailGate, TaoLive.Foundation.AdvancedTuning.SelfHealReprobeMs,
            TaoLive.Foundation.AdvancedTuning.ListCacheSec, TaoLive.Foundation.AdvancedTuning.RetryBaseMs,
            TaoLive.Foundation.AdvancedTuning.RetryMaxMs, TaoLive.Foundation.AdvancedTuning.PrefetchWindowSec,
            TaoLive.Foundation.AdvancedTuning.LiveLagSec, TaoLive.Foundation.AdvancedTuning.FailoverCapPerMin,
            sec, TaoLive.Foundation.AdvancedTuning.StarvePreheatSec);
        PushTuningToRuntime();
    }

    /// <summary>预热/订阅道饥饿阈值（PC对齐批③）：秒 → AdvancedTuning.StarvePreheatSec，统一发令处同步。</summary>
    private void ApplyPreheatHunger(string opt)
    {
        var sec = ParseSecOpt(opt, 60);
        TaoLive.Foundation.AdvancedTuning.Apply(
            TaoLive.Foundation.AdvancedTuning.SelfHealFailGate, TaoLive.Foundation.AdvancedTuning.SelfHealReprobeMs,
            TaoLive.Foundation.AdvancedTuning.ListCacheSec, TaoLive.Foundation.AdvancedTuning.RetryBaseMs,
            TaoLive.Foundation.AdvancedTuning.RetryMaxMs, TaoLive.Foundation.AdvancedTuning.PrefetchWindowSec,
            TaoLive.Foundation.AdvancedTuning.LiveLagSec, TaoLive.Foundation.AdvancedTuning.FailoverCapPerMin,
            TaoLive.Foundation.AdvancedTuning.StarveProbeSec, sec);
        PushTuningToRuntime();
    }

    private static int ParseSecOpt(string opt, int fallback)
        => int.TryParse(opt.TrimEnd('s', 'S'), out var v) ? v : fallback;

    /// <summary>缓冲三档即时下发内核（电视版 PushBufferToKernel 同口径）：改档后新开的台/换源即生效。</summary>
    private void PushBufferToKernel()
    {
        try
        {
            if (_kernel is TaoLive.Contracts.IPlayerKernelExtensions ext)
                _ = ext.SetBufferConfigAsync(new BufferConfig
                {
                    StartPlaybackWatermarkMs = TaoLive.Foundation.AdvancedTuning.StartWatermarkMs,
                    OngoingWatermarkMs = TaoLive.Foundation.AdvancedTuning.OngoingWatermarkMs,
                    MaxBufferMs = TaoLive.Foundation.AdvancedTuning.MaxBufferMs,
                }, CancellationToken.None);
        }
        catch { /* 内核未就绪不挡改档存档 */ }
    }

    /// <summary>旋钮下发 L3（电视版 PushTuningToRuntime 同口径）：防快切闸/断流重试进会话覆盖档，
    /// 饥饿阈值进统一发令处。改档即时生效，不必重开台。</summary>
    private void PushTuningToRuntime()
    {
        // AdvancedTuning 为静态类：直接按类型取值（云测 CS0119/CS0723/CS0176 实修）
        TaoLive.Session.PlaybackSession.FailoverCapOverride = TaoLive.Foundation.AdvancedTuning.FailoverCapPerMin;
        TaoLive.Session.PlaybackSession.WeakFillFloorOverride = Math.Min(7000, TaoLive.Foundation.AdvancedTuning.LiveLagSec * 500);
        TaoLive.Session.PlaybackSession.FatalErrorStreakCapOverride = TaoLive.Foundation.AdvancedTuning.SelfHealFailGate;
        if (TaoLive.App.AppHost.Scheduler is { } sched)
        {
            sched.StarveProbeMs = TaoLive.Foundation.AdvancedTuning.StarveProbeSec * 1000;
            sched.StarvePreheatMs = TaoLive.Foundation.AdvancedTuning.StarvePreheatSec * 1000;
        }
    }

    // ============ 外观（PC对齐批⑤）：主题 墨/夜 + 字号 小/中/大 ============

    private async Task ApplyAppearanceFromStoreAsync()
    {
        if (_settings is null) return;
        try
        {
            var theme = await _settings.GetSettingAsync("theme", CancellationToken.None);
            ApplyTheme(string.IsNullOrEmpty(theme) ? "夜" : theme);
            var font = await _settings.GetSettingAsync("font_size", CancellationToken.None);
            ApplyFont(string.IsNullOrEmpty(font) ? "中" : font);
        }
        catch { /* 读档失败按出厂走 */ }
    }

    /// <summary>主题档：夜=深底（出厂）、墨=浅底。最简口径：只切 RequestedTheme，
    /// 自绘画刷不随主题翻色（浅底下深底浮层对比度可能降低，回报已标注）。</summary>
    private void ApplyTheme(string opt)
        => Root.RequestedTheme = opt == "墨" ? ElementTheme.Light : ElementTheme.Dark;

    /// <summary>字号档：小14/中16/大18，经 TextElement.FontSize 继承值下发；
    /// 显式字号资源（SizeBody 等 StaticResource）处不随档——回报已标注该边界。</summary>
    private void ApplyFont(string opt)
    {
        var size = opt switch { "小" => 14.0, "大" => 18.0, _ => 16.0 };
        Root.SetValue(Microsoft.UI.Xaml.Documents.TextElement.FontSizeProperty, size);
    }

    // ============ 开机默认台（PC对齐批②）：无 --autoplay 时按常看习惯起播 ============

    /// <summary>常看 Top1 起播：观看习惯无记录（返回空表）则不起播，保持素底待客。</summary>
    private async Task StartHabitAutoplayAsync()
    {
        if (_watchStats is null || _playback is null) return;
        try
        {
            for (var i = 0; i < 100 && !_loaded.Any(); i++) await Task.Delay(100); // 等首屏频道灌完
            var ids = await _watchStats.GetTopHabitChannelsAsync(1, CancellationToken.None);
            if (ids.Count == 0)
            {
                // 修红（老板真机令 2026-12-03「打开全黑」）：无观看记录不再素底待客，
                // 自动起播频道列表第一台，打开即有画面。
                var first = _loaded.FirstOrDefault();
                if (first is null) return;
                await _playback.PlayAsync(first.ChannelId, CancellationToken.None);
                SetNowPlayingName(first.Name);
                return;
            }
            await _playback.PlayAsync(ids[0], CancellationToken.None);
            var ch = _loaded.FirstOrDefault(c => c.ChannelId == ids[0]);
            if (ch is not null) SetNowPlayingName(ch.Name);
        }
        catch { /* 习惯台起播失败不挡正常使用 */ }
    }

    // ============ 页签计数（PC对齐批⑦）：后台点数回填页签文本 ============

    private async Task CountCategoriesAsync()
    {
        if (_channels is null) return;
        try
        {
            // 全部：翻页点数；分类：GetByCategoryAsync 一次回全量，直接取 Count
            int total = 0, offset = 0;
            while (true)
            {
                var page = await _channels.GetChannelsAsync(null, offset, 500, CancellationToken.None);
                total += page.Count;
                if (page.Count < 500) break;
                offset += page.Count;
            }
            if (_tabButtons.TryGetValue("全部", out var bAll)) bAll.Content = $"全部 {total}";

            int favTotal = 0;
            foreach (var cat in new[] { "央视", "卫视", "地方", "纪录", "少儿" })
            {
                var list = await _channels.GetChannelsAsync(cat, 0, 1, CancellationToken.None);
                if (_tabButtons.TryGetValue(cat, out var b)) b.Content = $"{cat} {list.Count}";
            }
            if (_favorites is not null)
                favTotal = (await _favorites.GetAllFavoritesAsync(CancellationToken.None)).Count;
            if (_tabButtons.TryGetValue("收藏", out var bFav)) bFav.Content = $"收藏 {favTotal}";
        }
        catch { /* 计数失败页签保持纯文本，不挡使用 */ }
    }

    // ============ KPI 泵（PC对齐批⑩⑫）：水位秒数 + 状态灯 + 连播时长 ============

    private void UpdateKpis()
    {
        var session = _sessions?.Current as TaoLive.Session.PlaybackSession;
        if (session is null || session.State != PlaybackState.Playing)
        {
            KpiWater.Text = "—";
            KpiLight.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["Ink3Brush"];
        }
        else
        {
            var sec = Math.Max(0, session.BufferedStockMs) / 1000.0;
            KpiWater.Text = $"{sec:0}s";
            // 状态灯：绿≥8s 水位足；黄 4–8s 偏低；红<4s 将断（对齐 NetAssist 出手线 8s 口径）
            KpiLight.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
                sec >= 8 ? "BamBrush" : sec >= 4 ? "GoldBrush" : "CinBrush"];
        }
        KpiDuration.Text = _playingSince is { } since
            ? $"{(DateTime.UtcNow - since).TotalSeconds:0}s"
            : "—";
        RefreshNowPlayingTitle(); // 标题栏画质尾部跟刷（真实画质显示批，老板 2026-12-04 令）
        RefreshSourceHighlight(); // 在播源标记跟刷（老板 2026-12-04 令：电脑版补在播源标记，1 秒拍实时跟）
        if (DiagPanel.Visibility == Visibility.Visible) RefreshDiag();
    }

    // ============ 真实画质读数（真实画质显示批，老板 2026-12-04 令）============

    private string _nowPlayingBase = "";                 // 标题栏节目名基底（画质尾部追加用）
    private (string Url, int W, int H)? _srcSize;        // 当前源尺寸账（taoframe 短流探得，换源清账）
    private bool _srcProbing;                            // 探账进行中（防重复起探）
    private string _lastTitleLine = "";                  // 上一拍标题全文（未变零开销）

    /// <summary>画质读数单点（老板 12-04 令「显示 AI 优化后画面」，兜底链=AI 后值→源数据→「—」）：
    /// Win 帧通路未接（MF 无逐帧回调，AI 站接帧待帧通路批），AI 后值实际未产出——不虚标，
    /// AI 分支待帧通路批接通后按帧流动判据启用；当前读源数据=taoframe 短流探当前在播源宽高
    /// （后台探账缓存，逐拍复用不重探；帧率 taoframe 未回，补帧率读取后排批接）；
    /// 连源数据都拿不到才「—」。任何异常不外溢（站口径）。</summary>
    private string QualityReadout()
    {
        try
        {
            int w = 0, h = 0;
            var src = (_sessions?.Current as TaoLive.Session.PlaybackSession)?.CurrentSource?.Url;
            if (src is not null)
            {
                if (_srcSize is { } c && c.Url == src) { w = c.W; h = c.H; }
                else if (!_srcProbing) StartSrcProbe(src);
            }
            if (w <= 0) return "—";
            // 2026-12-05 老板令改口径：长边超 1080 用 K 制（长边÷1000 一位小数、整去 .0，1580→1.6K）；
            // 长边 ≤1080 仍按短边 P 制（888P/720P/1080P）（Win 端同步手机/电视）
            return ResLabel(Math.Max(w, h), Math.Min(w, h));
        }
        catch { return "—"; }
    }

    /// <summary>分辨率档标签（2026-12-05 老板令改口径：长边 &gt;1080 用 K 制=长边÷1000 一位小数、
    /// 四舍五入整除去 .0（1580→1.6K、2160→2.2K、4320→4.3K、2000→2K，3840→3.8K 不取整）；
    /// 长边 ≤1080 仍按短边 P 制（888P/720P/1080P，1080 本身不显 1.08K）。</summary>
    private static string ResLabel(int longSide, int shortSide)
        => longSide > 1080 ? (longSide / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "K" : $"{shortSide}P";

    /// <summary>后台探当前源尺寸账（taoframe 短流，20 秒让路超时；独立通道与播放零共享）。</summary>
    private void StartSrcProbe(string url)
    {
        _srcProbing = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var r = await Task.Run(() => MediaFrameGrabber.GrabTwoFrames(url))
                    .WaitAsync(TimeSpan.FromSeconds(20));
                if (r is not null) _srcSize = (url, r.Width, r.Height);
            }
            catch { /* 探账失败不外溢：下一拍按需再探 */ }
            finally { _srcProbing = false; }
        });
    }

    /// <summary>标题栏全文单点：节目名 + 画质尾部（真实值才挂，「—」不挂，对齐手机控制条口径）。</summary>
    private string TitleLine(string name)
    {
        var q = QualityReadout();
        return q == "—" ? name : $"{name} · {q}";
    }

    /// <summary>标题栏跟刷（1 秒拍）：基底名不变且画质未变则零开销，变了才落 Text。</summary>
    private void RefreshNowPlayingTitle()
    {
        if (_nowPlayingBase.Length == 0) return; // 初始化失败等系统文案不覆盖
        var line = TitleLine(_nowPlayingBase);
        if (line == _lastTitleLine) return;
        _lastTitleLine = line;
        NowPlayingText.Text = line;
    }

    /// <summary>节目名落账单点：三处起播赋值统一走此口，画质尾部由 1 秒拍跟刷。</summary>
    private void SetNowPlayingName(string name)
    {
        _nowPlayingBase = name;
        _lastTitleLine = TitleLine(name);
        NowPlayingText.Text = _lastTitleLine;
    }

    /// <summary>在播源标记跟刷（老板 2026-12-04 令「电脑版补在播源标记」）：读当前会话在播源 URL，
    /// 与备源列表同序比对，在播行加「▶」前缀并提亮金色；URL 没变零开销，换源一拍内换行。</summary>
    private void RefreshSourceHighlight()
    {
        var cur = (_sessions?.Current as TaoLive.Session.PlaybackSession)?.CurrentSource?.Url;
        if (cur == _markedSourceUrl) return;
        _markedSourceUrl = cur;
        for (int i = 0; i < _channelSourceList.Count && i < _sourceItems.Count; i++)
            _sourceItems[i] = BuildSourceRow(_channelSourceList[i]);
    }

    private SourceRow BuildSourceRow(SourceInfo s)
    {
        bool live = _markedSourceUrl is not null && s.Url == _markedSourceUrl; // 在播行=URL 与当前会话在播源一致
        return new SourceRow
        {
            Text = (live ? "▶ " : "") + $"#{s.Priority} {s.SourceType} {s.Status} 评分{s.QualityScore:0.0}",
            Live = live,
        };
    }

    /// <summary>备源列表行（在播源标记批 2026-12-04）：Text=行文案，Live=在播行（金色+▶ 前缀由 Text 携带）。</summary>
    public sealed class SourceRow
    {
        public string Text { get; set; } = "";
        public bool Live { get; set; }
        public Microsoft.UI.Xaml.Media.Brush RowBrush => Live
            ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["GoldBrush"]
            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["Ink2Brush"];
    }

    // ============ 缓冲/换线浮层（PC对齐批⑨） ============

    private void SetStateOverlay(PlaybackState state)
    {
        switch (state)
        {
            case PlaybackState.Loading:
                OverlayText.Text = "正在缓冲…";
                StateOverlay.Visibility = Visibility.Visible;
                break;
            case PlaybackState.Recovering:
                OverlayText.Text = "正在换线…";
                StateOverlay.Visibility = Visibility.Visible;
                break;
            default:
                StateOverlay.Visibility = Visibility.Collapsed; // Playing/Error/Idle 即撤
                break;
        }
    }

    // ============ 吐司（PC对齐批⑭）：底部居中 2 秒自撤 ============

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        if (_toastTimer is null)
        {
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBorder.Visibility = Visibility.Collapsed; }; // 只挂一次
        }
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void OnCheckUpdate(object sender, RoutedEventArgs e) => ShowToast("已是最新");

    // ============ 预检开关（PC对齐批⑱）：对齐电视版口径存档（precheck_enabled，默认开） ============

    private void OnPrecheckToggled(object sender, RoutedEventArgs args)
    {
        _precheckEnabled = ((ToggleSwitch)sender).IsOn; // PC对齐批⑱：开关即时生效，不等重启
        _ = _settings?.SetSettingAsync("precheck_enabled", _precheckEnabled ? "1" : "0", CancellationToken.None);
    }

    // ============ 后台调度 + 源订阅（PC对齐批 2026-12-04，老板令「差的东西盘清楚补上」） ============
    // 手机/电视同款两拍：探活 60 秒一拍（侦察档，供血基建不随预检开关走）、订阅同步 24 小时一拍（常规档）。
    // 源订阅开关（sub_enabled，默认开令 2026-12-04）：关=不拉源不并入（启动+手动同停），探活照跑。

    private TaoLive.Scheduler.BackgroundScheduler? _bgScheduler;
    private bool _subEnabled = true;

    /// <summary>后台调度两拍（手机/电视同款移植）：进程级常驻，随进程生死。</summary>
    private void StartBackgroundJobs()
    {
        _bgScheduler = new TaoLive.Scheduler.BackgroundScheduler((tier, work, ct) => work(ct));
        _bgScheduler.Register(new TaoLive.Scheduler.BackgroundScheduler.Job
        {
            Name = "probe-scheduler",
            Interval = TimeSpan.FromSeconds(60),
            Tier = TaoLive.Scheduler.BackgroundScheduler.ScheduleTier.Scout,
            Work = async ct =>
            {
                if (!TaoLive.App.AppHost.Initialized) return;
                // AppHost.Services 是 System.IServiceProvider（非泛型 GetService(Type)），云测实锤 CS0308
                var probe = (TaoLive.Contracts.IProbeScheduler?)TaoLive.App.AppHost.Services
                    .GetService(typeof(TaoLive.Contracts.IProbeScheduler));
                if (probe is TaoLive.Services.ProbeScheduler ps)
                {
                    HookFrameProbe(ps); // 进程级幂等订阅（电视端同款，防重跑翻倍）
                    await probe.RunDueAsync(ct).ConfigureAwait(false);
                }
            },
        });
        _bgScheduler.Register(new TaoLive.Scheduler.BackgroundScheduler.Job
        {
            Name = "feed-sync",
            Interval = TimeSpan.FromHours(24),
            Tier = TaoLive.Scheduler.BackgroundScheduler.ScheduleTier.Standard,
            Work = async ct =>
            {
                if (!TaoLive.App.AppHost.Initialized) return;
                var feedSync = (TaoLive.Contracts.IFeedSyncService?)TaoLive.App.AppHost.Services
                    .GetService(typeof(TaoLive.Contracts.IFeedSyncService));
                if (feedSync is not null) await feedSync.SyncAllDueAsync(ct).ConfigureAwait(false);
            },
        });
        _ = Task.Run(() => _bgScheduler.RunAsync(CancellationToken.None));
    }

    /// <summary>源订阅启动刷新（对齐手机 KickSubscriptionRefresh 口径）：读档回填开关，开机让路 20 秒再拉。</summary>
    private async Task StartupSubscriptionRefreshAsync()
    {
        try
        {
            if (_settings is null) return;
            var sub = await _settings.GetSettingAsync("sub_enabled", CancellationToken.None);
            _subEnabled = sub != "0"; // 默认开令 2026-12-04：未存档=开，显式关过才关
        }
        catch { _subEnabled = true; }
        SwSub.IsOn = _subEnabled; // 回填显示（触发 Toggled 写回同值，幂等无害）
        if (!_subEnabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20)); // 启动让路：首屏与起播稳住再拉
            if (!_subEnabled || !TaoLive.App.AppHost.Initialized) return;
            await _channels!.RefreshChannelsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch { /* 订阅刷新失败不挡启动：下个周期再拉 */ }
    }

    /// <summary>源订阅开关：即时生效，关=停拉源（进行中的拉取并入前再查一道）。</summary>
    private void OnSubToggled(object sender, RoutedEventArgs args)
    {
        _subEnabled = ((ToggleSwitch)sender).IsOn;
        _ = _settings?.SetSettingAsync("sub_enabled", _subEnabled ? "1" : "0", CancellationToken.None);
    }

    // ============ 轻量档取帧识别（原生取帧批 2026-12-04，老板拍板「开工」）：电视端同款接线 ============
    // 探活批次收尾喂活源，后台串行取帧匹配台标，确认只增挂链；未命中/失败一律不动，宁缺毋滥。
    // 进程级只订阅一次，防调度器重建事件翻倍。

    private static bool _frameProbeHooked;
    private static void HookFrameProbe(TaoLive.Services.ProbeScheduler probe)
    {
        if (_frameProbeHooked) return;
        _frameProbeHooked = true;
        probe.BatchCompleted += () => FrameProbeService.EnqueueAliveSources();
    }

    // ============ 音画质增强开关（Win 端 AI 落地批 2026-12-04）：对齐手机/电视版口径（aura_enabled，默认开） ============

    /// <summary>音画质增强读档（Win 端 AI 落地批 2026-12-04）：默认开（老板 2026-12-04 00:54 令全线默认开），
    /// 读档即生效并回填开关显示（对齐 ReadBoostGateAsync 口径）。</summary>
    private async Task ReadAuraGateAsync()
    {
        if (_settings is null) return;
        await AuraWiring.AttachAsync(_settings).ConfigureAwait(true);
        SwAura.IsOn = AuraWiring.Enabled; // 回填显示（触发 Toggled 写回同值，幂等无害）
    }

    /// <summary>音画质增强开关（Win 端 AI 落地批 2026-12-04）：开关即时生效（站开关沿接缝重判），不等重启；
    /// Toast 对齐电视版文案。</summary>
    private void OnAuraToggled(object sender, RoutedEventArgs args)
    {
        var on = ((ToggleSwitch)sender).IsOn;
        AuraWiring.SetEnabled(_settings, on);
        ShowToast(on ? "音画质增强：开" : "音画质增强：关");
    }

    // ============ 画中画迷你操作条（PC对齐批⑬） ============

    private void OnPipExit(object sender, RoutedEventArgs e) => SetPip(false);
    private void OnPipMute(object sender, RoutedEventArgs e) => OnToggleMute(sender, e);
    private void OnPipNext(object sender, RoutedEventArgs e) => SwitchChannel(+1);

    // ============ 诊断面板（PC对齐批⑰）：内核水位/会话状态/双通道/最近错误环形账 ============

    private void OnToggleDiag(object sender, RoutedEventArgs e)
    {
        var open = DiagPanel.Visibility == Visibility.Collapsed;
        DiagPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            RefreshDiag();
            if (_diagTimer is null)
            {
                _diagTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _diagTimer.Tick += (_, _) => RefreshDiag(); // 只挂一次（修红自查 2026-12-03）：重复挂每秒刷 N 遍
            }
            _diagTimer.Start();
        }
        else _diagTimer?.Stop();
    }

    private void OnCloseDiag(object sender, RoutedEventArgs e)
    {
        DiagPanel.Visibility = Visibility.Collapsed;
        _diagTimer?.Stop();
    }

    private void RefreshDiag()
    {
        var session = _sessions?.Current;
        var concrete = session as TaoLive.Session.PlaybackSession;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"版本：TaoLive Win 1.0.0（新一代）");
        sb.AppendLine($"会话状态：{session?.State.ToString() ?? "空闲"}　缓冲水位：{(concrete is null ? "—" : $"{Math.Max(0, concrete.BufferedStockMs) / 1000.0:0.#}s")}");
        sb.AppendLine($"双通道：{(NetAssist.DualChannelOnline ? "网线主路+WiFi 辅路在线" : "单通道（辅路旁路）")}");
        sb.AppendLine($"画质档：{KpiQuality.Text}　画质：{QualityReadout()}　备源：{KpiSources.Text}");
        sb.AppendLine("最近错误：");
        if (_errorRing.Count == 0) sb.AppendLine("　（无）");
        foreach (var line in _errorRing) sb.AppendLine($"　{line}");
        DiagText.Text = sb.ToString();
    }

    /// <summary>云测自动起播：等首屏频道灌完按序号起播，供云机真出画取证，不影响正常启动路径。</summary>
    private async Task RunAutoplayAsync(int index)
    {
        for (var i = 0; i < 300 && _loaded.Count == 0; i++) await Task.Delay(100);
        if (_loaded.Count == 0 || _playback is null) return;
        var ch = _loaded[Math.Clamp(index - 1, 0, _loaded.Count - 1)];
        await PlayAsync(ch);
    }

    // ============ 频道总览 ============

    private void BuildCategoryTabs()
    {
        CategoryTabs.Children.Clear();
        _tabButtons.Clear();
        foreach (var cat in new[] { "全部", "央视", "卫视", "地方", "纪录", "少儿", "收藏" }) // 收藏页签（PC对齐批①）
        {
            var key = cat;
            var b = new Button
            {
                Content = cat,
                Style = (Style)Application.Current.Resources["GhostButton"],
            };
            b.Click += (_, _) =>
            {
                _category = key == "全部" ? null : key;
                _ = LoadChannelsAsync(reset: true);
            };
            _tabButtons[key] = b;
            CategoryTabs.Children.Add(b);
        }
    }

    private async Task LoadChannelsAsync(bool reset)
    {
        if (_channels is null || _loadingPage) return;
        if (reset) { _offset = 0; _hasMore = true; _loaded = new List<ChannelInfo>(); _channelItems.Clear(); }
        if (!_hasMore) { UpdateEmptyHint(); return; }

        _loadingPage = true;
        try
        {
            // 收藏页签（PC对齐批①）：收藏夹全量直出，不翻页
            if (_category == "收藏")
            {
                IReadOnlyList<ChannelInfo> favs = _favorites is null
                    ? []
                    : await _favorites.GetAllFavoritesAsync(CancellationToken.None);
                _loaded = favs.ToList();
                foreach (var c in _loaded) _channelItems.Add(RowText(c));
                _hasMore = false;
            }
            else
            {
                var page = await _channels.GetChannelsAsync(_category, _offset, 60, CancellationToken.None);
                var acc = new List<ChannelInfo>(_loaded); // 修红自查 2026-12-03：页内逐台 Append+ToList 是 O(n²)，整页攒一次
                foreach (var c in page)
                {
                    acc.Add(c);
                    _channelItems.Add(RowText(c));
                }
                _loaded = acc;
                _offset += page.Count;
                // 分类查询一次回全量（L4 GetByCategoryAsync 不翻页），只有「全部」按页大小判续页——
                // 恰好 60 台的分类原判 page.Count==60 会整页重复灌（修红自查 2026-12-03）
                _hasMore = _category is null && page.Count == 60;
            }
        }
        finally
        {
            _loadingPage = false;
            UpdateEmptyHint(); // 空态引导（PC对齐批⑧）
        }
    }

    /// <summary>频道行富信息（PC对齐批⑥）：收藏台加 ★ 前缀（模型 IsFavorite 直读，不另查账）。</summary>
    private static string RowText(ChannelInfo c) => (c.IsFavorite ? "★ " : "") + c.Name;

    private void UpdateEmptyHint()
        => EmptyHint.Visibility = _channelItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void HookChannelListScroll()
    {
        ChannelList.Loaded += (_, _) =>
        {
            var sv = FindDescendant<ScrollViewer>(ChannelList);
            if (sv is null) return;
            sv.ViewChanged += async (_, e) =>
            {
                if (e.IsIntermediate) return;
                if (sv.ScrollableHeight <= 0) return;
                if (sv.VerticalOffset >= sv.ScrollableHeight - 80) await LoadChannelsAsync(reset: false);
            };
        };
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            var deeper = FindDescendant<T>(child);
            if (deeper is not null) return deeper;
        }
        return null;
    }

    private async void OnChannelClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not string name) return;
        var ch = _loaded.FirstOrDefault(c => c.Name == name);
        if (ch is null) return;
        await PlayAsync(ch);
    }

    private async Task PlayAsync(ChannelInfo ch)
    {
        if (_playback is null) return;
        _currentChannelId = ch.ChannelId;
        _playRequestedAt = DateTime.UtcNow;
        _playingSince = null;          // 连播时长（PC对齐批⑫）：换台清零，出画重计
        KpiDuration.Text = "—";
        DigitPill.Visibility = Visibility.Collapsed; // 起播即撤频道号胶囊（PC对齐批⑪）
        KpiFirstFrame.Text = "…";
        SetNowPlayingName(ch.Name);
        await PlayWithPrecheckAsync(ch.ChannelId); // PC对齐批⑱：预检车道接管起播
        await LoadChannelDetailAsync(ch.ChannelId);
    }

    // ============ 预检握手车道（PC对齐批⑱）：开关开启时先探活再钉源起播 ============

    /// <summary>预检车道：按优先级逐源轻探（GET Range 0-1023，4 秒超时），取第一条活源钉线起播；
    /// 总预算 6 秒（审查 Y-B2 修：多死源台无总预算换台延迟可达 N×4 秒，超预算即停，已探得活源照钉）；
    /// 全源探死不钉（走默认链路，让会话层自救）；预检自身失败降级直起，不阻塞播放。
    /// 直调会话层起播，事件仍由 SessionChanged 透传（PlaybackService 事件源在会话层）。</summary>
    private async Task PlayWithPrecheckAsync(long channelId)
    {
        if (!_precheckEnabled || _sessions is null || _sources is null)
        {
            await _playback!.PlayAsync(channelId, CancellationToken.None);
            return;
        }
        try
        {
            var sources = await _sources.GetSourcesAsync(channelId, CancellationToken.None);
            string? pinUrl = null;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6)); // 总预算：超时即停不再逐源探
            foreach (var s in sources)
            {
                if (budget.IsCancellationRequested) break;
                if (await ProbeSourceAliveAsync(s.Url, budget.Token)) { pinUrl = s.Url; break; }
            }
            if (pinUrl is null)
            {
                // 全源探死：记账进诊断环形账，不钉源走默认链路（会话层自救）
                _errorRing.Enqueue($"{DateTime.Now:HH:mm:ss} 预检全源探死，走默认链路");
                while (_errorRing.Count > 5) _errorRing.Dequeue();
            }
            await _sessions.StartOrSwitchAsync(channelId, CancellationToken.None, pinUrl);
        }
        catch
        {
            await _playback!.PlayAsync(channelId, CancellationToken.None); // 预检失败降级直起
        }
    }

    /// <summary>单源探活：GET Range 0-1023，4 秒超时，2xx/3xx 视为活（对齐预检口径）；
    /// 外部总预算令牌随探传入（Y-B2），预算到点在途请求即断，未探得按死源处理。</summary>
    private static async Task<bool> ProbeSourceAliveAsync(string url, CancellationToken budget)
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(4000) };
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1023);
            using var resp = await http.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, budget);
            return (int)resp.StatusCode < 400;
        }
        catch { return false; }
    }

    private async Task LoadChannelDetailAsync(long channelId)
    {
        try
        {
            var sources = _sources is null ? [] : await _sources.GetSourcesAsync(channelId, CancellationToken.None);
            _channelSourceList = sources.ToList();
            _markedSourceUrl = null; // 换台重挂标记账，下一拍跟刷到位
            _sourceItems.Clear();
            foreach (var s in sources)
                _sourceItems.Add(BuildSourceRow(s));
            KpiSources.Text = sources.Count.ToString(CultureInfo.InvariantCulture);

            var fav = _favorites is null
                ? false
                : (await _favorites.GetAllFavoritesAsync(CancellationToken.None))
                    .Any(f => f.ChannelId == channelId);
            _isFavorite = fav;
            BtnFav.Content = fav ? "已收藏" : "收藏";

            if (_epg is not null)
            {
                var now = await _epg.GetCurrentProgramAsync(channelId, CancellationToken.None);
                EpgNowText.Text = now is null ? "—" : $"{now.StartTime:HH:mm}-{now.EndTime:HH:mm} {now.Title}";
                var programs = await _epg.GetProgramsAsync(channelId, CancellationToken.None);
                _epgItems.Clear();
                foreach (var p in programs.Take(24))
                    _epgItems.Add($"{p.StartTime:HH:mm}  {p.Title}");
            }
        }
        catch (Exception)
        {
            // 详情加载失败不阻塞播放：KPI 保持占位，红灯走播放错误事件口径
        }
    }

    // ============ 播放事件 → KPI ============

    private void OnStateChanged(object? sender, PlaybackStateChangedEventArgs e)
    {
        KpiHealth.Text = e.NewState switch
        {
            PlaybackState.Playing => "良好",
            PlaybackState.Loading => "起播",
            PlaybackState.Recovering => "自救",
            PlaybackState.Error => "故障",
            _ => "空闲",
        };
        SetStateOverlay(e.NewState); // 缓冲/换线浮层（PC对齐批⑨）
        if (e.NewState == PlaybackState.Playing)
        {
            KpiFirstFrame.Text = $"{(DateTime.UtcNow - _playRequestedAt).TotalMilliseconds:0}ms";
            BtnPlayPause.Content = "停止"; // 暂停钮清理（PC对齐批⑯）：直播无暂停，播放中=停止语义
            _playingSince = DateTime.UtcNow; // 连播计时起点（PC对齐批⑫）
            EnsureStagePlayer();
        }
        else if (e.NewState == PlaybackState.Loading)
        {
            BtnPlayPause.Content = "停止";
        }
        else if (e.NewState is PlaybackState.Idle or PlaybackState.Error)
        {
            BtnPlayPause.Content = "播放";
            _playingSince = null;
        }
    }

    private void OnSourceSwitched(object? sender, SourceSwitchedEventArgs e)
    {
        KpiQuality.Text = e.NewSource.QualityScore > 0
            ? e.NewSource.QualityScore.ToString("0.0", CultureInfo.InvariantCulture)
            : "自动";
        ApplyQualityCap(_qualityTier); // PC对齐批④：换源后对新源重套当前画质档码率上限
        _srcSize = null; // 换源清画质源数据账（真实画质显示批）：新源探得前读数回落
    }

    private void OnPlaybackError(object? sender, PlaybackErrorEventArgs e)
    {
        // 终态口径同步（c443458 手机/TV 同批）：全链路不可达救不回=真断联，全程无字——
        // 不写错误文案；出过画由 MediaPlayerElement 保持最后一帧，未出画舞台即素底。
        KpiHealth.Text = "故障";
        // 最近错误环形账（PC对齐批⑰）：诊断面板读数，最多留 5 条
        _errorRing.Enqueue($"{DateTime.Now:HH:mm:ss} {e.Message}");
        while (_errorRing.Count > 5) _errorRing.Dequeue();
    }

    /// <summary>内核 MediaPlayer 就绪后交给 MediaPlayerElement（Win 交换链口径，重复设置无害）。</summary>
    private void EnsureStagePlayer()
    {
        var p = _kernel.UnderlyingPlayer;
        if (p is not null && !ReferenceEquals(Stage.MediaPlayer, p)) Stage.SetMediaPlayer(p);
    }

    // ============ 控制条 ============

    private async void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (_playback is null) return;
        var state = await _playback.GetStateAsync(CancellationToken.None);
        if (state == PlaybackState.Playing)
        {
            await _playback.StopAsync(CancellationToken.None);
            BtnPlayPause.Content = "播放";
        }
        else if (_currentChannelId != 0)
        {
            var ch = _loaded.FirstOrDefault(c => c.ChannelId == _currentChannelId);
            if (ch is not null) await PlayAsync(ch);
        }
    }

    private void OnVolumeChanged(object sender, RoutedEventArgs e)
    {
        var p = _kernel.UnderlyingPlayer;
        if (p is not null) p.Volume = VolumeSlider.Value / 100.0;
    }

    private void OnToggleMute(object sender, RoutedEventArgs e)
    {
        var p = _kernel.UnderlyingPlayer;
        if (p is null) return;
        _muted = !_muted;
        p.IsMuted = _muted;
        BtnMute.Content = _muted ? "取消静音 M" : "静音 M"; // 保留快捷键提示后缀（UIA 断言口径对齐）
    }

    private async void OnToggleFavorite(object sender, RoutedEventArgs e)
    {
        if (_favorites is null || _currentChannelId == 0) return;
        if (_isFavorite) await _favorites.RemoveFavoriteAsync(_currentChannelId, CancellationToken.None);
        else await _favorites.AddFavoriteAsync(_currentChannelId, CancellationToken.None);
        _isFavorite = !_isFavorite;
        BtnFav.Content = _isFavorite ? "已收藏" : "收藏";
    }

    private void OnToggleFullscreen(object sender, RoutedEventArgs e)
    {
        // 全屏/还原：按当前呈现器类型切换（FullScreen ↔ Overlapped）
        var kind = AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen
            ? Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped
            : Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen;
        AppWindow.SetPresenter(kind);
    }

    // ============ 画中画（主播放元素重定位右下角 288px，同流续播） ============

    private void OnTogglePip(object sender, RoutedEventArgs e) => SetPip(!_pipOn);

    private void SetPip(bool on)
    {
        if (on == _pipOn) return;
        _pipOn = on;
        if (on)
        {
            Root.Children.Remove(Stage);
            PipStageHost.Child = Stage; // 画中画操作条（PC对齐批⑬）：舞台挂进宿主内层，操作条常驻
            PipHost.Visibility = Visibility.Visible;
            InfoPanel.Visibility = Visibility.Collapsed;
            BtnPip.Content = "退出画中画";
        }
        else
        {
            PipStageHost.Child = null;
            Root.Children.Insert(0, Stage);
            PipHost.Visibility = Visibility.Collapsed;
            InfoPanel.Visibility = Visibility.Visible;
            BtnPip.Content = "画中画 P";
        }
    }

    // ============ 抽屉与面板 ============

    private void OnToggleOverview(object sender, RoutedEventArgs e)
    {
        var open = OverviewDrawer.Visibility == Visibility.Collapsed;
        OverviewDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) SettingsDrawer.Visibility = Visibility.Collapsed;
    }

    private void OnToggleSettings(object sender, RoutedEventArgs e)
    {
        var open = SettingsDrawer.Visibility == Visibility.Collapsed;
        SettingsDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) OverviewDrawer.Visibility = Visibility.Collapsed;
    }

    private void OnCloseDrawers(object sender, RoutedEventArgs e)
    {
        OverviewDrawer.Visibility = Visibility.Collapsed;
        SettingsDrawer.Visibility = Visibility.Collapsed;
        ShortcutPanel.Visibility = Visibility.Collapsed;
    }

    private void OnShowShortcuts(object sender, RoutedEventArgs e) =>
        ShortcutPanel.Visibility = ShortcutPanel.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;

    private void OnCloseShortcutPanel(object sender, RoutedEventArgs e) => ShortcutPanel.Visibility = Visibility.Collapsed;

    private async void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter || _channels is null) return;
        var kw = SearchBox.Text?.Trim();
        if (string.IsNullOrEmpty(kw)) return;
        var hits = await _channels.SearchChannelsAsync(kw, CancellationToken.None);
        _channelItems.Clear();
        _loaded = hits.ToList();
        foreach (var c in hits) _channelItems.Add(RowText(c));
        UpdateEmptyHint(); // 空态引导（PC对齐批⑧）：搜索无结果也指路
        e.Handled = true;
    }

    private async void OnSourceClicked(object sender, ItemClickEventArgs e)
    {
        // 点源=手动选源（老板令 12-02 19:2x 展开选源，手机同批口径同步）：
        // 同台在播原地切线，否则钉住该线起播；面板按序号对应 GetSourcesAsync 结果
        if (_playback is null || _currentChannelId == 0) return;
        var idx = e.ClickedItem is SourceRow row ? _sourceItems.IndexOf(row) : -1;
        if (idx < 0) return;
        var list = await _sources!.GetSourcesAsync(_currentChannelId, CancellationToken.None);
        if (idx < list.Count) await _playback.PlaySourceAsync(_currentChannelId, list[idx].SourceId, CancellationToken.None);
    }

    private void OnGlassLoaded(object sender, RoutedEventArgs e) => Glass.Apply((Border)sender);

    // ============ 键盘快捷键（Space/↑↓/←→/数字/F/M/P///Esc/?） ============

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (FocusInTextBox()) return; // 修红自查 2026-12-03：搜索框打字不抢快捷键（空格误触停播/数字误触切台实修）
        // '/' 呼出总览（'?' 快捷键面板走标题栏按钮，云机焦点链简化不判 Shift）
        if (e.Key == (Windows.System.VirtualKey)0xBF)
        {
            OnToggleOverview(sender, e);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Space:
                OnPlayPause(sender, e); e.Handled = true; break;
            case Windows.System.VirtualKey.Up:
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 5); e.Handled = true; break;
            case Windows.System.VirtualKey.Down:
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 5); e.Handled = true; break;
            case Windows.System.VirtualKey.Left: SwitchChannel(-1); e.Handled = true; break;
            case Windows.System.VirtualKey.Right: SwitchChannel(+1); e.Handled = true; break;
            case Windows.System.VirtualKey.F: OnToggleFullscreen(sender, e); e.Handled = true; break;
            case Windows.System.VirtualKey.M: OnToggleMute(sender, e); e.Handled = true; break;
            case Windows.System.VirtualKey.P: OnTogglePip(sender, e); e.Handled = true; break;
            case Windows.System.VirtualKey.Escape: OnCloseDrawers(sender, e); e.Handled = true; break;
            default:
                HandleDigitOrHelp(e);
                break;
        }
    }

    private void HandleDigitOrHelp(KeyRoutedEventArgs e)
    {
        var c = MapToChar(e);
        if (c == '\0') return;
        _pendingDigits = (_pendingDigits ?? string.Empty) + c;
        DigitPillText.Text = $"正在输入：{_pendingDigits}_"; // 频道号提示胶囊（PC对齐批⑪）
        DigitPill.Visibility = Visibility.Visible;
        if (_digitTimer is null)
        {
            _digitTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _digitTimer.Tick += DigitTimeout; // 只挂一次（修红自查 2026-12-03）：重复挂 N 次超时起播 N 遍
        }
        _digitTimer.Stop();
        _digitTimer.Start();
        e.Handled = true;
    }

    private void DigitTimeout(object? sender, object args)
    {
        _digitTimer?.Stop();
        DigitPill.Visibility = Visibility.Collapsed; // 超时即撤胶囊（PC对齐批⑪）
        var digits = _pendingDigits;
        _pendingDigits = null;
        if (digits is null || _loaded.Count == 0) return;
        if (!int.TryParse(digits, out var n) || n < 1 || n > _loaded.Count) return;
        _ = PlayAsync(_loaded[n - 1]); // 数字直达：按总览列表序号
    }

    private static char MapToChar(KeyRoutedEventArgs e)
    {
        // 数字行与数字小键盘 → '0'..'9'；Shift+/ → '?'
        return e.Key switch
        {
            Windows.System.VirtualKey.Number0 or Windows.System.VirtualKey.NumberPad0 => '0',
            Windows.System.VirtualKey.Number1 or Windows.System.VirtualKey.NumberPad1 => '1',
            Windows.System.VirtualKey.Number2 or Windows.System.VirtualKey.NumberPad2 => '2',
            Windows.System.VirtualKey.Number3 or Windows.System.VirtualKey.NumberPad3 => '3',
            Windows.System.VirtualKey.Number4 or Windows.System.VirtualKey.NumberPad4 => '4',
            Windows.System.VirtualKey.Number5 or Windows.System.VirtualKey.NumberPad5 => '5',
            Windows.System.VirtualKey.Number6 or Windows.System.VirtualKey.NumberPad6 => '6',
            Windows.System.VirtualKey.Number7 or Windows.System.VirtualKey.NumberPad7 => '7',
            Windows.System.VirtualKey.Number8 or Windows.System.VirtualKey.NumberPad8 => '8',
            Windows.System.VirtualKey.Number9 or Windows.System.VirtualKey.NumberPad9 => '9',
            _ => '\0',
        };
    }

    /// <summary>焦点是否在文本输入框（搜索框等）：在输入则全局快捷键让路。</summary>
    private bool FocusInTextBox()
    {
        try { return Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox; }
        catch { return false; } // 焦点链未就绪按不在输入框走
    }

    private void SwitchChannel(int delta)
    {
        if (_loaded.Count == 0) return;
        var idx = 0;
        for (var i = 0; i < _loaded.Count; i++)
        {
            if (_loaded[i].ChannelId != _currentChannelId) continue;
            idx = i;
            break;
        }
        idx = (idx + delta + _loaded.Count) % _loaded.Count;
        _ = PlayAsync(_loaded[idx]);
    }
}
