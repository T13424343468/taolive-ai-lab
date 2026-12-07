using System;
using System.Runtime.InteropServices;

namespace TaoAura.Video;

/// <summary>
/// 播放内核步进标记（老板 2026-12-05 12:40 令「播放内核也加上，从进水到出画每一步都输出日志」）：
/// 渲染线程每走一步先 Mark 一次——托管单槽必记（LastStep，托管异常日志与崩溃账读取口）；
/// 原生库在班则经 taoai_mark_step_c 镜像进内核 taoai_step_buf，原生崩溃转储的
/// last_step=[...] 即含托管步进，崩在「进水→加工→出画」哪一步一发可见。
/// 单槽无锁化设计取舍：崩溃转储只读最近一步，多线程并发写允许撕裂（诊断用途可接受）。
/// </summary>
public static class AuraStepMark
{
    private static string _step = "boot";
    private static int _nativeState = -1; // -1=未探测 0=原生口不可用 1=可用

    /// <summary>最近一步（崩溃账与异常日志读取口）。</summary>
    public static string LastStep => _step;

    /// <summary>标记一步：托管单槽必记；原生库在班则镜像进崩溃转储缓冲。</summary>
    public static void Mark(string step)
    {
        _step = step;
        if (Volatile.Read(ref _nativeState) == 0) return;
        try
        {
            NativeMark(step);
            Volatile.Write(ref _nativeState, 1);
        }
        catch
        {
            // 原生口不可用（库未加载/无导出/Win 桌面）：只走托管单槽，探测一次后不再重试
            Volatile.Write(ref _nativeState, 0);
        }
    }

    [DllImport("taoai", EntryPoint = "taoai_mark_step_c", CallingConvention = CallingConvention.Cdecl)]
    private static extern void NativeMark(string step);
}
