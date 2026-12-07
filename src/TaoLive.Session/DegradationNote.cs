namespace TaoLive.Session;

/// <summary>降级自查记录：分身额度到顶（tree_node_limit_exceeded），L1 内核适配与 L5 壳层搬运由主班按降级链第二级补位（2026-12-01 加速令期）。</summary>
internal static class DegradationNote
{
    public const string Note =
        "派工失败降级链第二级：分身额度到顶，L1/L5 由主班自查补位；覆盖面=内核抽象+安卓壳搬运+组合根，结论落本档。";
}
