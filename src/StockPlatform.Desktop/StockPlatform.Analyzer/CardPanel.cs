using System.Windows;
using System.Windows.Controls;

namespace StockPlatform.Analyzer;

/// <summary>
/// 卡片一行放两张，窗口窄到放不下时一行一张（2026-12-29，【盘前策略】用）。
/// 同一行的两张拉成一样高；**行与行之间各算各的**——UniformGrid 会让所有行都跟最高那张一样高，
/// 展开一张卡片的公告，整页就都撑开了。
/// </summary>
public sealed class CardPanel : Panel
{
    /// <summary>每张卡片至少这么宽，再窄价位条就挤成一团了。</summary>
    public double MinCardWidth { get; set; } = 460;

    private int ColumnsFor(double width) => width >= MinCardWidth * 2 ? 2 : 1;

    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsInfinity(available.Width) ? MinCardWidth * 2 : available.Width;
        int columns = ColumnsFor(width);
        double height = 0;
        for (int i = 0; i < InternalChildren.Count; i += columns)
        {
            for (int j = i; j < Math.Min(i + columns, InternalChildren.Count); j++)
                InternalChildren[j].Measure(new Size(width / columns, double.PositiveInfinity));
            height += RowHeight(i, columns);
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        int columns = ColumnsFor(final.Width);
        double cell = final.Width / columns, top = 0;
        for (int i = 0; i < InternalChildren.Count; i += columns)
        {
            double height = RowHeight(i, columns);
            for (int j = i; j < Math.Min(i + columns, InternalChildren.Count); j++)
                InternalChildren[j].Arrange(new Rect((j - i) * cell, top, cell, height));
            top += height;
        }
        return final;
    }

    private double RowHeight(int first, int columns)
    {
        double height = 0;
        for (int j = first; j < Math.Min(first + columns, InternalChildren.Count); j++)
            height = Math.Max(height, InternalChildren[j].DesiredSize.Height);
        return height;
    }
}
