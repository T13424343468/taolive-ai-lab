using Microsoft.UI.Xaml;
using TaoLive.App;
using TaoLive.Kernel.Win;

namespace TaoLive.Win;

/// <summary>
/// Win 端壳入口：OnLaunched 先亮窗，后台线程跑组合根初始化（建库/灌种子/装配服务图），
/// 就绪后回调主窗口接线 L4。内核工厂注入 MediaFoundationKernel（系统栈优先口径）。
/// </summary>
public partial class App : Application
{
    public static MainWindow? Main { get; private set; }

    /// <summary>云测自动起播序号（--autoplay N，1 基），0 表示不自动播。</summary>
    public static int AutoplayIndex { get; private set; }

    public App()
    {
        InitializeComponent();
        HookCrashLog(this);
    }

    /// <summary>崩溃取证（云测 0xc000027b 实修）：XAML 未处理异常落盘 crash.log，
    /// 云测失败时工作流回捞托管栈；XAML 异常标记 Handled 保进程，不让冒烟盲崩。</summary>
    private static void HookCrashLog(Application app)
    {
        app.UnhandledException += (s, e) =>
        {
            LogCrash($"XAML UnhandledException: {e.Message}\n{e.Exception}");
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            LogCrash($"AppDomain UnhandledException: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (s, e) =>
            LogCrash($"UnobservedTaskException: {e.Exception}");
    }

    private static void LogCrash(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaoLive");
            Directory.CreateDirectory(dir);
            lock (typeof(App))
            {
                File.AppendAllText(Path.Combine(dir, "crash.log"),
                    $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n\n");
            }
        }
        catch { /* 取证失败不再抛 */ }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var argv = Environment.GetCommandLineArgs();
        var ai = Array.IndexOf(argv, "--autoplay");
        if (ai >= 0 && ai + 1 < argv.Length && int.TryParse(argv[ai + 1], out var n) && n > 0)
            AutoplayIndex = n;

        Main = new MainWindow();
        Main.Activate();
        _ = InitHostAsync();
    }

    private static async Task InitHostAsync()
    {
        var dbDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaoLive");
        try
        {
            await AppHost.InitAsync(() => new MediaFoundationKernel(), dbDir).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 初始化失败不静默吞：主窗口报红灯（错误码 Internal 口径），不让用户对着黑屏猜。
            Main?.DispatcherQueue.TryEnqueue(() => Main.ShowHostError(ex.Message));
            return;
        }
        Main?.DispatcherQueue.TryEnqueue(() => Main.OnHostReady());
    }
}
