using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using TaoLive.Contracts;
using TaoLive.Session.Standby;

namespace TaoLive.Win;

/// <summary>
/// WiFi 辅路（双通道竞速，老板 2026-12-03 拍板「网线主路+WiFi 辅路」，PC 端对齐批）：
/// PC 网线走系统默认路由（主路照旧不动），WiFi 网卡常被闲置——本类把辅助攒水路的套接字
/// 显式绑到 WiFi 网卡的本地地址（Socket.Bind(IPEndPoint)，Windows 托管套接字可直接绑），
/// 两条物理通道一起拉流。
/// - 出手/退下按水位滞回（对齐手机蜂窝辅助/电视 WiFi 辅路定稿条 3）：低于 8 秒出手、回到 15 秒退下；
/// - 攒水路只供水不换屏（ReadyWaterMs=long.MaxValue，永不「就绪」），进水进共享段库喂主画面；
/// - 双通道前提：网线与 WiFi 同时在线（只接一条时绑了也是同一条道，辅助路惰性旁路不白拉）；
/// - WiFi 网卡不在/断开：静默等下一拍重试，不误拉不致命。
/// </summary>
public sealed class NetAssist : IAsyncDisposable
{
    /// <summary>出手线（毫秒）：水位低于此线 → WiFi 辅路补拉。</summary>
    public const long AssistOnWaterMs = 8_000;
    /// <summary>退下线（毫秒）：水位回到此线以上 → 主路缓过来了，辅路退下。</summary>
    public const long AssistOffWaterMs = 15_000;
    /// <summary>网卡账刷新间隔（毫秒）：接口枚举有开销，账内直接读快照。</summary>
    public const int ProbeRefreshMs = 5_000;

    private readonly Func<SourceInfo?> _sourceReader;      // 当前源（会话层读数）
    private readonly SharedSegmentLibrary _library;
    private readonly object _lock = new();
    private StandbyWater? _route;                          // WiFi 攒水路（0 或 1 条）
    private System.Net.Http.HttpClient? _routeHttp;        // 路所配 HTTP 客户端（退下随路回收，防换源泄漏）
    private SourceInfo? _routeSource;                      // 路所挂源（换源重建）
    private bool _disposed;

    public NetAssist(Func<SourceInfo?> sourceReader, SharedSegmentLibrary library)
    {
        _sourceReader = sourceReader;
        _library = library;
    }

    private static (IPAddress? Wifi, IPAddress? Ethernet) _probeCache = (null, null);
    private static long _probedAtMs = long.MinValue;
    private static readonly object _probeLock = new();

    /// <summary>网卡账（5 秒缓存）：WiFi 与网线各取第一个「Up+有网关+有 IPv4」接口的本地地址。</summary>
    private static (IPAddress? Wifi, IPAddress? Ethernet) Probe()
    {
        lock (_probeLock)
        {
            var now = Environment.TickCount64;
            if (now - _probedAtMs < ProbeRefreshMs) return _probeCache;
            IPAddress? wifi = null;
            IPAddress? eth = null;   // 分开声明：逗号连写时 eth 吃不到可空标注（云测 CS8619 实修）
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (nic.GetIPProperties()?.GatewayAddresses.Count is not > 0) continue;   // 无网关=不通外网
                    var ip = nic.GetIPProperties()?.UnicastAddresses
                        .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;
                    if (ip is null) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) wifi ??= ip;
                    else if (nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                             or NetworkInterfaceType.GigabitEthernet) eth ??= ip;
                }
            }
            catch { /* 枚举失败按单通道走：辅助路惰性旁路，不致命 */ }
            _probeCache = (wifi, eth);
            _probedAtMs = now;
            return _probeCache;
        }
    }

    /// <summary>双通道就绪：网线与 WiFi 同时在线（缺一条=单通道，辅助路不起不白拉）。</summary>
    public static bool DualChannelOnline
    {
        get
        {
            var (wifi, eth) = Probe();
            return wifi is not null && eth is not null;
        }
    }

    /// <summary>水位采样（会话泵 1 秒拍内调）：按水位档决定辅路出手/退下（滞回口径对齐两端同款）。</summary>
    public void OnWaterSample(long? waterMs, bool isPlaying)
    {
        if (_disposed || !SharedSegmentLibrary.MasterEnabled || !DualChannelOnline) { StopRoute(); return; }
        if (!isPlaying) { StopRoute(); return; }
        var water = waterMs ?? AssistOffWaterMs;   // 读不出按有水走：不因读数缺口误起辅路
        if (water >= AssistOffWaterMs) { StopRoute(); return; }   // 主路缓过来了，退下
        if (water >= AssistOnWaterMs) return;                      // 带内观察：不动
        _ = EnsureRouteAsync();   // 单飞：起路异常自吞（辅助不致命，下一拍重试）
    }

    private async Task EnsureRouteAsync()
    {
        var source = _sourceReader();
        if (source is null) { StopRoute(); return; }
        lock (_lock)
        {
            if (_disposed) return;
            if (_route is { } live && !live.IsDead && _routeSource?.SourceId == source.SourceId) return;
            StopRouteLocked();
            try
            {
                var (fetcher, http) = CreateWifiFetcher();
                var route = new StandbyWater(source, fetcher, options: new StandbyWaterOptions
                {
                    Library = _library,             // 辅路进水进共享段库喂主画面（定稿条 6）
                    ReadyWaterMs = long.MaxValue,   // 辅路不当换屏目标：永不「就绪」，只供水
                });
                _ = route.StartAsync(CancellationToken.None);
                _route = route;
                _routeHttp = http;
                _routeSource = source;
            }
            catch { /* 辅助路起失败不致命：下一拍重试 */ }
        }
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }

    private void StopRoute()
    {
        lock (_lock) StopRouteLocked();
    }

    private void StopRouteLocked()
    {
        var route = _route;
        var http = _routeHttp;
        _route = null;
        _routeHttp = null;
        _routeSource = null;
        if (route is null) return;
        _ = Task.Run(async () =>
        {
            try { await route.DisposeAsync().ConfigureAwait(false); }
            catch { /* 退下异常不致命 */ }
            try { http?.Dispose(); } catch { /* 客户端回收异常不致命（修红自查 2026-12-03：换源重建不再泄漏） */ }
        });
    }

    /// <summary>WiFi 绑定抓取器：套接字绑 WiFi 网卡本地地址（Socket.Bind(IPEndPoint)），流量走 WiFi 道
    /// 不蹭默认路由；WiFi 网卡不在了抛异常，攒水路按失败自判。返回客户端随路回收（StopRouteLocked）。</summary>
    private static (SegmentFetcher Fetcher, System.Net.Http.HttpClient Http) CreateWifiFetcher()
    {
        var (wifi, _) = Probe();
        var localIp = wifi ?? throw new InvalidOperationException("wifi interface unavailable");
        var handler = new System.Net.Http.SocketsHttpHandler
        {
            ConnectCallback = async (ctx, ct) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(localIp, 0));   // 绑 WiFi 网卡：流量走辅路
                    await socket.ConnectAsync(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        SegmentFetcher fetcher = async (url, headers, ct) =>
        {
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
            if (headers is not null)
                foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        };
        return (fetcher, http);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        StopRoute();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }
}
