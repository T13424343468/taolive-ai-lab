// 画质档位（新写，2026-12-02 接线4 落码）：按源码率上限记账 + 智能档账本。
// 老板 2026-12-02 令「按源设置」：档位 智能（默认）/流畅1M/标清2M/高清4M/超清8M/蓝光16M；
// 点当前档反选回智能；智能档真智能——事前兆头提前降档、事后出错兜底降档、
// 稳定逐档回升（降快升慢有冷静期）、识设备内存起步、手动优先。
namespace TaoLive.Session;

/// <summary>画质档位表：智能=无固定上限（交智能账自适应），手动档按档钳码率。</summary>
public static class BitrateCapLadder
{
    public const long Fluent = 1_000_000;   // 流畅 1M
    public const long Sd = 2_000_000;       // 标清 2M
    public const long Hd = 4_000_000;       // 高清 4M
    public const long Fhd = 8_000_000;      // 超清 8M
    public const long Bluray = 16_000_000;  // 蓝光 16M

    public static readonly long[] Caps = [Fluent, Sd, Hd, Fhd, Bluray];
    public static readonly string[] Names = ["流畅 1M", "标清 2M", "高清 4M", "超清 8M", "蓝光 16M"];
    public const string SmartName = "智能（默认）";

    /// <summary>手动档名（越界按智能兜底，不抛）。</summary>
    public static string NameOf(long? capBps)
        => capBps is { } cap && Array.FindIndex(Caps, c => c == cap) is { } i && i >= 0 ? Names[i] : SmartName;
}

/// <summary>按源画质记账（源键持久化）：手动档落 bps，智能档不落值（删键=回智能）。
/// 读写委托由端壳注入（SharedPreferences 同一份偏好），键=源 URL 的 FNV-1a 摘要（不落明文长 URL）。</summary>
public sealed class BitrateCapStore
{
    private const string Prefix = "brcap_";
    private readonly Func<string, string?> _read;
    private readonly Action<string, string?> _write;
    private readonly Dictionary<string, long?> _cache = new(StringComparer.Ordinal);

    public BitrateCapStore(Func<string, string?> read, Action<string, string?> write)
    {
        _read = read; _write = write;
    }

    public static string KeyOf(string sourceUrl)
        => Prefix + Fnv1a64(sourceUrl ?? "").ToString("x16");

    private static ulong Fnv1a64(string s)
    {
        unchecked
        {
            ulong h = 0xcbf29ce484222325UL;
            foreach (var c in s) { h ^= c; h *= 0x100000001b3UL; }
            return h;
        }
    }

    /// <summary>取源上限：null=智能（无记账或记账为智能）。</summary>
    public long? GetCap(string sourceUrl)
    {
        if (_cache.TryGetValue(sourceUrl, out var v)) return v;
        var raw = _read(KeyOf(sourceUrl));
        v = long.TryParse(raw, out var bps) && bps > 0 ? bps : null;
        _cache[sourceUrl] = v;
        return v;
    }

    /// <summary>落源上限：null=回智能（删键）。同源重复落同值幂等。</summary>
    public void SetCap(string sourceUrl, long? capBps)
    {
        _cache[sourceUrl] = capBps;
        _write(KeyOf(sourceUrl), capBps is { } c && c > 0 ? c.ToString() : null);
    }
}

/// <summary>智能档账本（接线4 智能档真智能 + 老板 2026-12-02 令「逐片爬升过智能闸」）：单源单实例，随源换新。
/// 出画取片逐片爬档：第 1 片最低档，此后每取完一片过一道智能判断闸——判据与智能档同一套
/// （水位快跌/间歇断水/抖动疑点/内核报错），近期无坏兆头才放行升一档，不放行保持当前，爬到设定档位封顶。
/// 降档沿：坏兆头立即降（智能档）；手动档只冻结爬升不降档（手动优先）。降快升慢有冷静期。</summary>
public sealed class SmartBitrate
{
    /// <summary>升档冷静期：降档后至少静默 2 分钟才准回升，回升间隔 5 分钟（降快升慢）。</summary>
    public const long SettleToRaiseMs = 120_000;
    public const long RaiseIntervalMs = 300_000;
    /// <summary>快跌判据：3 秒窗（FastDrainWindow 口径）内水位跌去 2/3 即记快跌兆头。</summary>
    public const long FastDrainWindowMs = 3_000;
    public const long FastDrainDropRatioNum = 1; // 快跌=现存 < 峰值×1/3
    public const long FastDrainDropRatioDen = 3;

    private readonly long[] _caps = BitrateCapLadder.Caps;
    private int _index;
    private long _lastDropAtMs;
    private long _lastRaiseAtMs;
    private long _waterPeakMs;   // 快跌窗峰值水位
    private long _waterPeakAtMs;

    /// <summary>爬升封顶档索引（老板令「对应档位停升」）：智能档=顶档；手动档=设定档索引。</summary>
    public int CeilingIndex { get; private set; }

    /// <summary>手动档=true：坏兆头只冻结爬升不降档（手动优先，档位归老板定）。</summary>
    public bool HoldOnly { get; private set; }

    public SmartBitrate(int startIndex, long nowMs)
    {
        _index = Math.Clamp(startIndex, 0, _caps.Length - 1);
        CeilingIndex = _caps.Length - 1;
        _lastDropAtMs = 0; // 起爬闸开放（老板令「第 1 片最低，第 2 片升」）：坏兆头入账后才进冷静期
        _lastRaiseAtMs = nowMs;
        _waterPeakAtMs = nowMs;
    }

    /// <summary>当前生效码率上限（智能账永远有上限，顶档=蓝光 16M）。</summary>
    public long CurrentCap => _caps[_index];
    public int Index => _index;

    /// <summary>换源起爬（老板令「第 1 片=最低档」）：档位归零重爬，封顶/手动口径随源设定；
    /// 冷静期账保留——刚降过档的源回台不立刻放开爬升（降档不白降）。</summary>
    public void ResetForSourceLoad(int ceilingIndex, bool holdOnly)
    {
        _index = 0;
        CeilingIndex = Math.Clamp(ceilingIndex, 0, _caps.Length - 1);
        HoldOnly = holdOnly;
        _waterPeakMs = 0;
    }

    /// <summary>同源换档（画质弹层）：封顶与手动口径即时生效；目标下调立即降到位，上调保持当前继续爬。</summary>
    public void Retarget(int ceilingIndex, bool holdOnly)
    {
        CeilingIndex = Math.Clamp(ceilingIndex, 0, _caps.Length - 1);
        HoldOnly = holdOnly;
        if (_index > CeilingIndex) _index = CeilingIndex;
    }

    /// <summary>逐片爬升闸（老板 2026-12-02 令「每一次爬升先过智能判断闸」）：每取完一片尝试升一档，
    /// 判据与智能档同一套——近期无坏兆头（快跌/断水/抖动/报错，冷静期口径）才放行；封顶或冷静期未满保持当前。</summary>
    public bool OnSegmentLoaded(long nowMs)
    {
        if (_index >= CeilingIndex) return false;                  // 已到设定档位：停升
        if (nowMs - _lastDropAtMs < SettleToRaiseMs) return false; // 智能闸：近期有坏兆头，保持当前
        _index++;
        _lastRaiseAtMs = nowMs;
        return true;
    }

    /// <summary>水位读数喂账（守卫泵 3 秒一拍）：窗内快跌/间歇断水在此判。</summary>
    /// <returns>true=本拍判出降档且已降一档（手动档只冻结爬升，返回 false）。</returns>
    public bool OnWaterSample(long waterMs, long nowMs)
    {
        // 间歇断水：水位见底（<1 秒）即兆头，不等快跌窗
        if (waterMs < 1_000) return Drop(nowMs);
        // 快跌：3 秒窗内水位跌去 2/3
        if (nowMs - _waterPeakAtMs > FastDrainWindowMs) { _waterPeakMs = waterMs; _waterPeakAtMs = nowMs; }
        else if (waterMs * FastDrainDropRatioDen < _waterPeakMs * FastDrainDropRatioNum && _waterPeakMs >= 4_000)
        {
            _waterPeakMs = waterMs; _waterPeakAtMs = nowMs; // 兆头记后重立峰，防同峰连发
            return Drop(nowMs);
        }
        return false;
    }

    /// <summary>抖动疑点（帧判 Stutter/帧脉 P95 超阈）——事前兆头提前降档。</summary>
    public void OnJitter(long nowMs) => Drop(nowMs);

    /// <summary>内核报错（事后兜底降档）。</summary>
    public void OnFault(long nowMs) => Drop(nowMs);

    /// <summary>稳定喂账兜底（守卫泵每拍）：取片脉冲缺失时的慢速回升沿（5 分钟一档），同样封顶过闸。</summary>
    /// <returns>true=本拍回升一档。</returns>
    public bool TickStable(long nowMs)
    {
        if (_index >= CeilingIndex) return false;                           // 已到设定档位
        if (nowMs - _lastDropAtMs < SettleToRaiseMs) return false;          // 降档后冷静期未满
        if (nowMs - _lastRaiseAtMs < RaiseIntervalMs) return false;         // 距上次回升未满间隔
        _index++;
        _lastRaiseAtMs = nowMs;
        return true;
    }

    /// <summary>坏兆头入账：智能档降一档，手动档只冻结爬升（冷静期重起算）。</summary>
    private bool Drop(long nowMs)
    {
        _lastDropAtMs = nowMs;
        if (HoldOnly || _index <= 0) return false;
        _index--;
        return true;
    }
}
