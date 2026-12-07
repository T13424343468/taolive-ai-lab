using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace TaoLive.Win;

/// <summary>
/// 毛玻璃承载（v5 抽屉/浮层=透明底+blur16）：
/// Composition GaussianBlur + BackdropBrush。
/// 修红（2026-12-03 老板真机令）：旧实现把模糊精灵直接挂 host 子视觉——composition
/// 子视觉渲染在宿主 XAML 内容之上，16px 高斯模糊把页签/列表/KPI/控制条全部糊成
/// 「空白遮罩」（老板真机截图实锤，云测帧同现模糊块）。新实现：原内容包进内容层，
/// 模糊精灵挂在无内容的承载 Border 上、与内容层同栅格叠放——模糊只糊背景不糊内容。
/// </summary>
internal static class Glass
{
    public static void Apply(Border host, float blurAmount = 16f)
    {
        // 已挂过不重复挂（Loaded 可能多次触发）
        if (host.Tag is string s && s == "glass") return;
        host.Tag = "glass";

        var visual = ElementCompositionPreview.GetElementVisual(host);
        var compositor = visual.Compositor;

        var blur = new GaussianBlurEffect
        {
            BlurAmount = blurAmount,
            Source = new CompositionEffectSourceParameter("backdrop"),
        };
        var factory = compositor.CreateEffectFactory(blur);
        var brush = factory.CreateBrush();
        brush.SetSourceParameter("backdrop", compositor.CreateBackdropBrush());

        // 模糊承载层：无 XAML 内容，子视觉即其全部渲染——模糊不会盖到任何内容
        var backdropHost = new Border { IsHitTestVisible = false };
        var blurSprite = compositor.CreateSpriteVisual();
        blurSprite.Brush = brush;
        blurSprite.Size = new System.Numerics.Vector2(
            (float)host.ActualWidth, (float)host.ActualHeight);
        ElementCompositionPreview.SetElementChildVisual(backdropHost, blurSprite);

        // 同栅格叠放：第一格=模糊底，第二格=原内容
        var wrap = new Grid();
        wrap.Children.Add(backdropHost);
        if (host.Child is not null)
        {
            var content = host.Child;
            host.Child = null;
            wrap.Children.Add(content);
        }
        host.Child = wrap;

        host.SizeChanged += (_, e) => blurSprite.Size = new System.Numerics.Vector2(
            (float)e.NewSize.Width, (float)e.NewSize.Height);
    }
}
