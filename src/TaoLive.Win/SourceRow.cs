using Microsoft.UI.Xaml;

namespace TaoLive.Win;

/// <summary>备源列表行（在播源标记批 2026-12-04）：Text=行文案，Live=在播行（金色+▶ 前缀由 Text 携带）。
/// 云测修红 2026-12-08：自 MainWindow 嵌套类挪出独立文件——XAML x:DataType local:SourceRow 解析失败（WMC0909，Win班7次全挂终极根因）。</summary>
public sealed class SourceRow
{
    public string Text { get; set; } = "";
    public bool Live { get; set; }
    public Microsoft.UI.Xaml.Media.Brush RowBrush => Live
        ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["GoldBrush"]
        : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["Ink2Brush"];
}
