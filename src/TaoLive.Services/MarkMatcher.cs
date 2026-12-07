using System;
using System.Collections.Generic;

namespace TaoLive.Services;

/// <summary>
/// 轻量档取帧识别·台标形状匹配（老板 2026-12-04 14:5x 令「轻量档先做」）。
///
/// 判定口径（写死，宁缺毋滥——老板令「必须写清楚判定，不要加一堆假源错源死源」）：
/// 1. 输入：视频帧像素（ARGB int[]）与内置台标模板（同样 ARGB int[]）。
/// 2. 帧先按四角切台标候选区（各 28% 宽 × 22% 高），灰度二值化（亮部=台标），
///    取连通域外接框为候选块（过滤过小/过大/满块）。
/// 3. 模板与候选块各自归一到 32×32 二值图，逐像素算形状重叠率（对称 F1）。
/// 4. 命中门槛：重叠率 ≥ 0.72 且宽高比偏差 ≤ 0.30；单帧命中只算候选，
///    间隔 ≥1.5 秒的两帧命中同一模板才确认（调用方负责两帧）。
/// 5. 未命中 / 取帧失败 / 超时一律「不动」：不判死、不判错、不归并——识别不了就当没识别。
/// 6. 死活只由探活判定，本匹配不参与死活，两套判定互不干扰。
///
/// 纯算法零依赖（无 SkiaSharp/无 Android 引用），三端共用；像素解码归端壳。
/// </summary>
public static class MarkMatcher
{
    /// <summary>归一化边长：模板与候选块统一缩到 32×32 比形状。</summary>
    public const int NormSize = 32;
    /// <summary>形状重叠率门槛（对称 F1）：低于不动。</summary>
    public const double HitScore = 0.72;
    /// <summary>宽高比偏差门槛：候选块与模板宽高比差超过此值直接淘汰。</summary>
    public const double AspectTolerance = 0.30;
    /// <summary>二值化阈值（0-255）：亮于此算台标像素。台标多为白亮，暗房画面不误判。</summary>
    public const byte LumaThreshold = 180;
    /// <summary>候选块外接框边长下限（原图像素）：过小是噪点。</summary>
    public const int MinBlockPx = 12;
    /// <summary>候选块外接框边长上限（原图像素）：过大是画面主体不是台标。</summary>
    public const int MaxBlockPx = 160;

    /// <summary>匹配结果：模板索引 + 重叠率；无命中返回 -1。</summary>
    public readonly record struct MarkHit(int TemplateIndex, double Score, int Corner);

    /// <summary>模板归一形态：32×32 二值 + 原始宽高比。</summary>
    public sealed class NormTemplate
    {
        public bool[] Bits = new bool[NormSize * NormSize];
        public double Aspect = 1.0;
        public int Index;
    }

    /// <summary>模板制作：ARGB 像素 → 灰度二值 → 最大连通域 → 归一 32×32。</summary>
    public static NormTemplate BuildTemplate(int[] argb, int w, int h, int index)
    {
        var bits = Binarize(argb, w, h);
        var (bx, by, bw, bh) = LargestBlock(bits, w, h);
        var t = new NormTemplate { Index = index };
        if (bw <= 0 || bh <= 0) return t;
        t.Aspect = (double)bw / bh;
        Normalize(bits, w, h, bx, by, bw, bh, t.Bits);
        return t;
    }

    /// <summary>帧匹配：对四角候选区逐模板比对，返回最高分命中（无则 -1）。
    /// 单帧命中只是候选，确认须调用方取第二帧复验同模板。</summary>
    public static MarkMatch Match(ReadOnlySpan<int> frame, int fw, int fh, IReadOnlyList<NormTemplate> templates)
    {
        var best = new MarkMatch();
        int cw = (int)(fw * 0.28), ch = (int)(fh * 0.22); // 角落候选区尺寸
        Span<bool> region = stackalloc bool[0];
        for (int corner = 0; corner < 4; corner++)
        {
            int ox = (corner & 1) == 0 ? 0 : fw - cw;
            int oy = (corner & 2) == 0 ? 0 : fh - ch;
            // 拷出角落区域再二值化（避免跨行索引错乱）
            var sub = new int[cw * ch];
            for (int y = 0; y < ch; y++)
                for (int x = 0; x < cw; x++)
                    sub[y * cw + x] = frame[(oy + y) * fw + ox + x];
            var bits = Binarize(sub, cw, ch);
            foreach (var (bx, by, bw, bh) in FindBlocks(bits, cw, ch))
            {
                if (bw < MinBlockPx || bh < MinBlockPx || bw > MaxBlockPx || bh > MaxBlockPx) continue;
                double aspect = (double)bw / bh;
                var norm = new bool[NormSize * NormSize];
                Normalize(bits, cw, ch, bx, by, bw, bh, norm);
                foreach (var t in templates)
                {
                    double arDiff = Math.Abs(aspect - t.Aspect) / Math.Max(t.Aspect, 1e-6);
                    if (arDiff > AspectTolerance) continue;
                    double score = Overlap(norm, t.Bits);
                    if (score >= HitScore && score > best.Score)
                        best = new MarkMatch { Hit = true, TemplateIndex = t.Index, Score = score, Corner = corner };
                }
            }
        }
        return best;
    }

    /// <summary>匹配结果。</summary>
    public readonly struct MarkMatch
    {
        public bool Hit { get; init; }
        public int TemplateIndex { get; init; }
        public double Score { get; init; }
        public int Corner { get; init; }
    }

    /// <summary>灰度二值化：亮部 true。</summary>
    private static bool[] Binarize(int[] argb, int w, int h)
    {
        var bits = new bool[w * h];
        for (int i = 0; i < argb.Length; i++)
        {
            int c = argb[i];
            int r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
            bits[i] = (r * 299 + g * 587 + b * 114) / 1000 >= LumaThreshold;
        }
        return bits;
    }

    /// <summary>连通域搜索（4 邻接，迭代栈防深递归）：返回全部外接框。</summary>
    private static List<(int x, int y, int w, int h)> FindBlocks(bool[] bits, int w, int h)
    {
        var res = new List<(int, int, int, int)>();
        var seen = new bool[w * h];
        var stack = new Stack<int>();
        for (int i = 0; i < bits.Length; i++)
        {
            if (!bits[i] || seen[i]) continue;
            int minX = w, minY = h, maxX = 0, maxY = 0;
            stack.Push(i);
            seen[i] = true;
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int px = p % w, py = p / w;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;
                if (px > 0 && bits[p - 1] && !seen[p - 1]) { seen[p - 1] = true; stack.Push(p - 1); }
                if (px < w - 1 && bits[p + 1] && !seen[p + 1]) { seen[p + 1] = true; stack.Push(p + 1); }
                if (py > 0 && bits[p - w] && !seen[p - w]) { seen[p - w] = true; stack.Push(p - w); }
                if (py < h - 1 && bits[p + w] && !seen[p + w]) { seen[p + w] = true; stack.Push(p + w); }
            }
            res.Add((minX, minY, maxX - minX + 1, maxY - minY + 1));
        }
        return res;
    }

    /// <summary>最大连通域外接框（模板制作用）。</summary>
    private static (int x, int y, int w, int h) LargestBlock(bool[] bits, int w, int h)
    {
        var blocks = FindBlocks(bits, w, h);
        int best = -1, bestArea = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            int area = blocks[i].Item3 * blocks[i].Item4;
            if (area > bestArea) { bestArea = area; best = i; }
        }
        return best < 0 ? (0, 0, 0, 0) : blocks[best];
    }

    /// <summary>外接框内容最近邻缩放到 norm×norm 二值图。</summary>
    private static void Normalize(bool[] bits, int w, int h, int bx, int by, int bw, int bh, bool[] dst)
    {
        Array.Clear(dst, 0, dst.Length);
        if (bw <= 0 || bh <= 0) return;
        for (int y = 0; y < NormSize; y++)
        {
            int sy = by + y * bh / NormSize;
            if (sy >= by + bh) sy = by + bh - 1;
            for (int x = 0; x < NormSize; x++)
            {
                int sx = bx + x * bw / NormSize;
                if (sx >= bx + bw) sx = bx + bw - 1;
                dst[y * NormSize + x] = bits[sy * w + sx];
            }
        }
    }

    /// <summary>对称形状重叠率（F1）：命中像素与覆盖像素双向都算，抗模板偏胖偏瘦。</summary>
    private static double Overlap(bool[] a, bool[] b)
    {
        int inter = 0, ca = 0, cb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i]) ca++;
            if (b[i]) cb++;
            if (a[i] && b[i]) inter++;
        }
        if (ca + cb == 0) return 0;
        return 2.0 * inter / (ca + cb);
    }
}
