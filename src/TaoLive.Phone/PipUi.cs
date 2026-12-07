using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;

namespace TaoLive.Phone;

/// <summary>
/// 手机版画中画（老板 2026-12-03 11:4x–11:51 逐条拍板定稿）：
/// - 走系统自带画中画（Android 8+/API 26+），零权限，不申请 SYSTEM_ALERT_WINDOW；
/// - 入口只留操作栏（控制条）主动入口一个，不做 Home 键/手势自动进小窗；
/// - 小窗自定义 2 个 RemoteAction=上一台、下一台（PendingIntent.GetBroadcast → PipActionReceiver
///   → 复用既有 SwitchChannel 链路）；不加暂停（直播无暂停语义）、不加静音（走音量键）；
/// - 系统自带展开回全屏+关闭两钮由系统提供，不重复造；
/// - 进小窗收全部 UI 浮层（抽屉/控制条/画质层/设置/确认框/信息条），画面续播；
///   退出小窗恢复 UI（OnPictureInPictureModeChanged）。
/// </summary>
public partial class MainActivity
{
    private const string PipActionPrev = "com.taolive.phone.PIP_PREV";
    private const string PipActionNext = "com.taolive.phone.PIP_NEXT";
    private const int PipRequestPrev = 20471;
    private const int PipRequestNext = 20472;

    private bool _inPipMode;           // 当前是否处于画中画模式（OnPictureInPictureModeChanged 维护）
    private bool _pipUiWasListOpen;    // 进小窗前的浮层账：回全屏恢复用
    private bool _pipUiWasControlBarShown;
    private bool _pipUiWasSettingsOpen;
    private PipActionReceiver? _pipReceiver;
    private int _pipFullScreenWidth;   // 进小窗前的整屏宽（px）：读数等比缩放基准（真机反馈 2026-12-03）
    private float _pipReadoutScale = 1f; // 常驻读数当前缩放（1=原样；进小窗按小窗/整屏宽比缩小，退出恢复）
    private int _pipReadoutPinnedWidth; // 进小窗前钉住的读数容器宽（px）：防小窗压窄→文字重排换行（真机反馈①二修 2026-12-03）
    private ViewTreeObserver.IOnGlobalLayoutListener? _pipLayoutListener; // 小窗期窗口尺寸监听：调整小窗大小实时跟缩（老板 2026-12-03 令）
    private int _pipLastAppliedPipWidth; // 上次已套缩放的小窗宽（px）：同尺寸不重算，防布局回调空转
    private bool _pipReadoutHidden;      // 过小即隐账（老板 2026-12-05 拍板）：小窗<1/4 整屏宽时读数整块隐藏，退出小窗回场

    /// <summary>画中画入口可用性（定稿条目 1+7）：系统能力可用且 API>=26 才显示入口。</summary>
    private bool PipEntryAvailable =>
        OperatingSystem.IsAndroidVersionAtLeast(26) && DeviceCaps.PipSupported;

    /// <summary>进画中画（控制条画中画钮）：16:9 参数、收浮层、画面续播。</summary>
    private void EnterPipMode()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return; // 画中画系 API 26+ 口（编译器平台门）
        if (!PipEntryAvailable || InPipMode) return;
        // 先置画中画账再进小窗：系统回调顺序是 OnPause → OnPictureInPictureModeChanged(true)，
        // OnPause 判账时标志必须已置真，否则走后台冻结路（小窗画面冻结无声，红1 审查项）
        SetPipMode(true);
        try
        {
            RegisterPipReceiverOnce();
            var builder = new PictureInPictureParams.Builder();
            builder.SetAspectRatio(new Rational(16, 9)); // 定稿条目 5：16:9 一套通吃
            EnterPictureInPictureMode(builder.Build()!);
        }
        catch (Exception ex)
        {
            SetPipMode(false); // 系统拒绝进小窗：回滚 UI 账，回全屏原状
            CrashNet.Record($"[画中画] 进入失败：{ex.Message}");
        }
    }

    /// <summary>进小窗收全部 UI 浮层（定稿条目 5）：抽屉/控制条/画质层/设置/确认框/信息条全收，画面续播。</summary>
    private void CollapseUiForPip()
    {
        _pipUiWasListOpen = _listOpen;
        _pipUiWasControlBarShown = _controlBarShown;
        _pipUiWasSettingsOpen = _settingsPanelOpen;
        if (_listOpen) ShowPlayer();          // 收抽屉回播放页（画面本就没停）
        CloseSettingsPanel();                 // 收设置面板
        CloseQualitySheet();                  // 收画质档位层
        CloseConfirmOverlay();                // 收自绘确认框
        EnforceSingleWindow();                // 窗口唯一令兜底：许可/诊断/进阶等子页全收
        HideControlBar();                     // 收控制条
        _main.RemoveCallbacks(_toastHide);    // 收信息条（同 _toastHide 收起口径）
        _toast.Visibility = ViewStates.Invisible;
        UpdatePersistentReadoutVisibility();
    }

    /// <summary>退出小窗恢复 UI（定稿条目 5）：进前开着的浮层原样回场。</summary>
    private void RestoreUiAfterPip()
    {
        if (_pipUiWasListOpen) ShowList();
        else if (_pipUiWasSettingsOpen) OpenSettingsPanel();
        else if (_pipUiWasControlBarShown) ShowControlBar();
        _pipUiWasListOpen = false;
        _pipUiWasControlBarShown = false;
        _pipUiWasSettingsOpen = false;
    }

    /// <summary>画中画模式账（OnPictureInPictureModeChanged 维护）：进小窗置真、退出置假。</summary>
    private bool InPipMode => _inPipMode;

    private void SetPipMode(bool inPip)
    {
        if (_inPipMode == inPip) return;
        _inPipMode = inPip;
        if (inPip)
        {
            CollapseUiForPip();
            ApplyPipReadoutScale(); // 真机反馈①（老板拍板缩放方案）：进小窗读数按小窗尺寸等比缩小
        }
        else
        {
            RestoreUiAfterPip();
            ResetPipReadoutScale(); // 退出小窗读数恢复原样
        }
    }

    /// <summary>常驻读数小窗等比缩放（真机反馈① 2026-12-03，老板拍板缩放方案；同日二修+持续跟窗令）：
    /// 一修只做缩放但没防重排——进小窗窗口先压窄、文字先被挤成竖排再缩小，缩的是坏排版等于白缩
    /// （老板 14:25 真机截图实锤）。二修：进小窗瞬间（窗口仍整屏）先把容器宽钉死在整屏宽，
    /// 文字保持整屏行宽排版不换行；等窗口真缩到小窗尺寸后再整体等比缩小（重试量窗防竞态），
    /// 退出小窗解钉恢复原样。持续跟窗（老板令：调整小窗大小应实时跟着变）：小窗期挂
    /// DecorView 布局监听，窗口尺寸一变即重算缩放，退出时摘除。主线程 Post 等系统把窗口
    /// 缩到小窗尺寸后再量，量不到重试（夹限防极端）。</summary>
    private void ApplyPipReadoutScale()
    {
        if (_persistentReadout is null) return;
        // 此刻窗口仍是整屏（EnterPipMode 先置账后进小窗）：先钉宽防重排，再记整屏宽做缩放基准
        if (_pipReadoutPinnedWidth <= 0)
        {
            _pipReadoutPinnedWidth = _persistentReadout.Width;
            if (_pipReadoutPinnedWidth <= 0)
                _pipReadoutPinnedWidth = Resources?.DisplayMetrics?.WidthPixels ?? 0;
            if (_persistentReadout.LayoutParameters is { } lpPin && _pipReadoutPinnedWidth > 0)
            {
                lpPin.Width = _pipReadoutPinnedWidth; // 钉宽：小窗里文字仍按整屏行宽排版，不换行
                _persistentReadout.LayoutParameters = lpPin;
            }
            if (_pipFullScreenWidth <= 0)
                _pipFullScreenWidth = Resources?.DisplayMetrics?.WidthPixels ?? 0;
        }
        _main.Post(() => TryApplyPipScale(0));
    }

    /// <summary>等窗口真缩到小窗尺寸后套等比缩放（量不到重试，最多 10 拍×50ms）；首进即挂布局监听，此后窗口尺寸一变实时跟缩。</summary>
    private void TryApplyPipScale(int attempt)
    {
        if (!InPipMode || _persistentReadout is null) return;
        AttachPipLayoutListener(); // 持续跟窗：小窗期窗口尺寸一变即重算（老板 2026-12-03 令）
        int pipW = Window?.DecorView?.Width ?? 0; // 布局完成后窗口已缩到小窗宽
        int fullW = _pipFullScreenWidth;
        if (pipW <= 0 || fullW <= 0 || pipW >= fullW)
        {
            if (attempt < 10) _main.PostDelayed(() => TryApplyPipScale(attempt + 1), 50); // 窗口还没缩完：重试
            return;
        }
        ApplyPipScaleNow(pipW, fullW);
    }

    /// <summary>按当前小窗宽套等比缩放（同尺寸且已缩过则跳过，防布局回调空转）。
    /// 过小即隐（老板 2026-12-05 拍板）：小窗窄到读数看不清（低于整屏 1/4）整块隐藏，回全屏自动回场。</summary>
    private void ApplyPipScaleNow(int pipW, int fullW)
    {
        if (_persistentReadout is null) return;
        if (pipW == _pipLastAppliedPipWidth && _pipReadoutScale < 1f) return; // 同尺寸且已缩过：跳过
        float scale = Math.Max(0.15f, Math.Min(1f, (float)pipW / fullW)); // 夹限防极端
        _pipReadoutScale = scale;
        _pipLastAppliedPipWidth = pipW;
        bool landscape = Resources?.Configuration?.Orientation == Android.Content.Res.Orientation.Landscape;
        _persistentReadout.PivotX = landscape ? 0f : _persistentReadout.Width / 2f;
        _persistentReadout.PivotY = landscape ? _persistentReadout.Height / 2f : 0f;
        _persistentReadout.ScaleX = scale;
        _persistentReadout.ScaleY = scale;
        // 过小即隐：缩完仍看不清（<1/4 整屏宽）就整块藏，不占画面；显隐单点跟 _pipReadoutHidden 账走
        _pipReadoutHidden = scale < 0.25f;
        UpdatePersistentReadoutVisibility();
        CrashNet.Record($"[画中画] 常驻读数等比缩放 {scale:0.00}（小窗 {pipW}px / 整屏 {fullW}px，钉宽 {_pipReadoutPinnedWidth}px）{(_pipReadoutHidden ? "·过小已隐" : "")}");
    }

    /// <summary>挂 DecorView 布局监听（小窗期）：窗口尺寸一变即重算缩放，实现调整小窗大小实时跟缩。</summary>
    private void AttachPipLayoutListener()
    {
        if (_pipLayoutListener is not null) return;
        var decor = Window?.DecorView;
        if (decor is null) return;
        _pipLayoutListener = new PipLayoutWatcher(this);
        decor.ViewTreeObserver?.AddOnGlobalLayoutListener(_pipLayoutListener);
    }

    /// <summary>摘 DecorView 布局监听（退出小窗）：不留全局钩子。</summary>
    private void DetachPipLayoutListener()
    {
        if (_pipLayoutListener is null) return;
        Window?.DecorView?.ViewTreeObserver?.RemoveOnGlobalLayoutListener(_pipLayoutListener);
        _pipLayoutListener = null;
    }

    /// <summary>小窗期窗口布局监听：每次布局完成量当前小窗宽，变了就重算缩放。</summary>
    private sealed class PipLayoutWatcher : Java.Lang.Object, ViewTreeObserver.IOnGlobalLayoutListener
    {
        private readonly MainActivity _host;
        public PipLayoutWatcher(MainActivity host) { _host = host; }
        public void OnGlobalLayout()
        {
            if (!_host.InPipMode) return;
            int pipW = _host.Window?.DecorView?.Width ?? 0;
            int fullW = _host._pipFullScreenWidth;
            if (pipW <= 0 || fullW <= 0 || pipW >= fullW) return; // 窗口还没缩到小窗：等下一拍
            _host.ApplyPipScaleNow(pipW, fullW);
        }
    }

    /// <summary>退出小窗读数恢复原样（真机反馈①：退出小窗恢复原样）：摘监听、解钉回自适应，几何交落位钩子重算。</summary>
    private void ResetPipReadoutScale()
    {
        DetachPipLayoutListener();
        _pipReadoutScale = 1f;
        _pipFullScreenWidth = 0;
        _pipReadoutPinnedWidth = 0;
        _pipLastAppliedPipWidth = 0;
        _pipReadoutHidden = false; // 过小即隐账清（退出小窗读数回场）
        if (_persistentReadout is null) return;
        _persistentReadout.ScaleX = 1f;
        _persistentReadout.ScaleY = 1f;
        if (_persistentReadout.LayoutParameters is { } lpReset)
        {
            lpReset.Width = ViewGroup.LayoutParams.MatchParent; // 解钉：竖屏口径交落位钩子重算（横屏钩子按黑区重设）
            _persistentReadout.LayoutParameters = lpReset;
        }
        PositionPersistentReadout(); // 退出即按当前窗口重算黑区几何（防吃旧钉宽账）
    }

    /// <summary>小窗 RemoteAction 接收器（定稿条目 4）：收到上一台/下一台广播走既有 SwitchChannel 链路。</summary>
    [BroadcastReceiver(Name = "com.taolive.phone.PipActionReceiver", Enabled = true, Exported = false)]
    private sealed class PipActionReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (context is not MainActivity host || intent?.Action is null) return;
            switch (intent.Action)
            {
                case PipActionPrev:
                    host.RunOnUiThread(() => host.SwitchChannel(-1));
                    break;
                case PipActionNext:
                    host.RunOnUiThread(() => host.SwitchChannel(1));
                    break;
            }
        }
    }

    private void RegisterPipReceiverOnce()
    {
        if (_pipReceiver is not null || !OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        _pipReceiver = new PipActionReceiver();
        var filter = new IntentFilter();
        filter.AddAction(PipActionPrev);
        filter.AddAction(PipActionNext);
        // 审查红项修（2026-12-03 码审）：targetSdk 34+ 注册非系统广播必须显式导出标志，否则 SecurityException 进小窗即崩
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            RegisterReceiver(_pipReceiver, filter, ReceiverFlags.NotExported);
        else
            RegisterReceiver(_pipReceiver, filter);
    }

    /// <summary>小窗自定义动作组（定稿条目 4）：上一台、下一台两枚 RemoteAction，图标几何自绘同风格。</summary>
    private Android.App.RemoteAction[] BuildPipActions()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return new Android.App.RemoteAction[] { }; // RemoteAction 系 API 26+ 口，调用方均已有 26 门
        var prev = new Android.App.RemoteAction(
            Icon.CreateWithBitmap(PipActionIcon(prevArrow: true)),
            "上一台",
            "上一台",
            PendingIntent.GetBroadcast(this, PipRequestPrev,
                new Intent(PipActionPrev).SetPackage(PackageName!),
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!);
        var next = new Android.App.RemoteAction(
            Icon.CreateWithBitmap(PipActionIcon(prevArrow: false)),
            "下一台",
            "下一台",
            PendingIntent.GetBroadcast(this, PipRequestNext,
                new Intent(PipActionNext).SetPackage(PackageName!),
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!);
        return new[] { prev, next };
    }

    /// <summary>小窗按钮图标（几何自绘同风格）：◀/▶ 实心三角，单色白（小窗深底）。</summary>
    private static Bitmap PipActionIcon(bool prevArrow)
    {
        var bmp = Bitmap.CreateBitmap(48, 48, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bmp);
        var paint = new Paint(PaintFlags.AntiAlias) { Color = Color.White };
        var tri = prevArrow
            ? new float[] { 32, 12, 32, 36, 12, 24 }   // ◀ 左三角
            : new float[] { 16, 12, 16, 36, 36, 24 };  // ▶ 右三角
        canvas.DrawPath(ToPipPath(tri), paint);
        return bmp;
    }

    private static Android.Graphics.Path ToPipPath(float[] pts)
    {
        var path = new Android.Graphics.Path();
        path.MoveTo(pts[0], pts[1]);
        path.LineTo(pts[2], pts[3]);
        path.LineTo(pts[4], pts[5]);
        path.Close();
        return path;
    }
}
