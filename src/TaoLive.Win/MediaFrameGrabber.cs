using System.Runtime.InteropServices;

namespace TaoLive.Win;

/// <summary>
/// 轻量档取帧识别·电脑端原生取帧壳（老板 2026-12-04 15:4x 拍板「原生解码取帧」）。
///
/// 链路：P/Invoke taoframe.dll（x64，mingw 交叉编译，Media Foundation Source Reader 独立读流通道）——
/// 只拿网址自开一条流取两帧即关，与播放管线零共享（不碰播放/画面/声音/换台）；
/// 网络卡死只挂本调用（超时由调用侧 Task.WaitAsync 管），播放无感。
/// DLL 缺失/加载失败时调用侧关识别站，播放不受影响（taoai 同款口径）。
///
/// 像素口径：taoframe 输出 RGB32（内存字节序 B,G,R,A），按小端 int32 读即 0xAARRGGBB，
/// 与安卓端 Bitmap.GetPixels / MarkMatcher 的 ARGB 口径一致，零转换。
/// </summary>
internal static class MediaFrameGrabber
{
    private const string Lib = "taoframe";

    /// <summary>取两帧：成功返回 0，outA/outB 为整帧 ARGB 像素（w*h 个）；失败返回负错误码。</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int taoframe_grab(string url, out int outW, out int outH,
        out IntPtr outA, out long ptsA, out IntPtr outB, out long ptsB);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void taoframe_free(IntPtr p);

    /// <summary>取帧结果：两帧 ARGB 像素 + 宽高。</summary>
    public sealed record GrabResult(int[] PixelsA, int[] PixelsB, int Width, int Height);

    /// <summary>取两帧（间隔 ≥1 秒，原生件内定）；任何失败返回 null（宁缺毋滥）。</summary>
    public static GrabResult? GrabTwoFrames(string url)
    {
        try
        {
            int rc = taoframe_grab(url, out int w, out int h, out IntPtr bufA, out _, out IntPtr bufB, out _);
            if (rc != 0 || w <= 0 || h <= 0 || bufA == IntPtr.Zero || bufB == IntPtr.Zero) return null;
            try
            {
                int count = w * h;
                var pxA = ReadArgb(bufA, count);
                var pxB = ReadArgb(bufB, count);
                if (pxA is null || pxB is null) return null;
                return new GrabResult(pxA, pxB, w, h);
            }
            finally
            {
                taoframe_free(bufA);
                taoframe_free(bufB);
            }
        }
        catch
        {
            // DLL 缺失/加载失败/原生崩溃：识别站关，播放不受影响
            return null;
        }
    }

    /// <summary>BGRA 字节缓冲 → ARGB int[]（小端 int32 读即 0xAARRGGBB，逐 int 拷）。</summary>
    private static int[]? ReadArgb(IntPtr buf, int count)
    {
        try
        {
            var result = new int[count];
            Marshal.Copy(buf, result, 0, count);
            return result;
        }
        catch { return null; }
    }
}
