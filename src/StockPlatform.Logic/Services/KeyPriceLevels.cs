using StockPlatform.Logic.Models;

namespace StockPlatform.Logic.Services;

/// <summary>一个参考价位，以及它是怎么来的（"昨高"、"昨高/10日线"）。</summary>
public sealed record PriceLevel(double Price, string Label);

/// <summary>
/// 一只票的压力、支撑参考价位（2026-12-28，见 doc/premarket-plan-design.md §5）。
///
/// ⚠ **这些是参考线，没有回测过**，只说明"价格在哪儿跟大家都看得见的线碰上"，不是买卖信号。
/// </summary>
/// <param name="Above">现价上方最近的两个，近的在前。</param>
/// <param name="Below">现价下方最近的三个，近的在前。</param>
/// <param name="Low60">最近 60 个交易日的最低价；不足 60 根时为 null。</param>
public sealed record KeyPriceLevels(
    DateTime Date, double Close, double? ChangePct,
    IReadOnlyList<PriceLevel> Above, IReadOnlyList<PriceLevel> Below, double? Low60)
{
    public const int MaxAbove = 2;
    public const int MaxBelow = 3;

    /// <summary>两个价位相距不到这个比例就合并成一个——差几分钱分成两条只会添乱。</summary>
    public const double MergeWithin = 0.005;

    /// <summary>"昨"＝<paramref name="bars"/> 的最后一根，也就是下一次开盘前最近的那个交易日。没有K线返回 null。</summary>
    /// <param name="bars">日线，升序。要传**跟现价同一个基准**的（见 <see cref="AlignToLatest"/>）。</param>
    public static KeyPriceLevels? Compute(IReadOnlyList<Bar> bars)
    {
        if (bars.Count == 0) return null;
        var last = bars[^1];
        double close = last.Close;
        if (close <= 0) return null;

        var all = new List<PriceLevel> { new(last.High, "昨高"), new(last.Low, "昨低") };
        foreach (var n in new[] { 5, 10, 20, 60 })
            if (bars.Count >= n) all.Add(new(bars.TakeLast(n).Average(b => b.Close), $"{n}日线"));
        double? low60 = bars.Count >= 60 ? bars.TakeLast(60).Min(b => b.Low) : null;
        if (bars.Count >= 20) all.Add(new(bars.TakeLast(20).Min(b => b.Low), "20日低点"));
        if (low60 is { } l) all.Add(new(l, "60日低点"));

        double? change = bars.Count >= 2 && bars[^2].Close > 0 ? (close / bars[^2].Close - 1) * 100 : null;
        return new KeyPriceLevels(last.PeriodStart, close, change,
            Nearest(all.Where(x => x.Price > close).OrderBy(x => x.Price), MaxAbove),
            // 正好等于现价的算支撑（收在当天最低价时，"昨低"就是现价）
            Nearest(all.Where(x => x.Price > 0 && x.Price <= close).OrderByDescending(x => x.Price), MaxBelow),
            low60);
    }

    /// <summary>
    /// 由近到远合并相邻的价位。合并后用**离现价最近的那个价**，不取平均——平均出来的数谁都不认识。
    /// </summary>
    private static List<PriceLevel> Nearest(IEnumerable<PriceLevel> ordered, int max)
    {
        var result = new List<PriceLevel>();
        foreach (var x in ordered)
        {
            if (result.Count > 0 && Math.Abs(x.Price / result[^1].Price - 1) < MergeWithin)
                result[^1] = result[^1] with { Label = $"{result[^1].Label}/{x.Label}" };
            else if (result.Count == max) break;
            else result.Add(x);
        }
        return result;
    }

    /// <summary>
    /// 不复权日线 → 以最新一天为基准往回调整。只有近期除过权的票才会变；不调的话，
    /// 除权前的高价会把均线整体抬高，算出一堆假压力。
    /// 用不复权加本地除权记录自己算，不用数据源的前复权（那套是减法式的，历史价会失真）。
    /// </summary>
    public static IReadOnlyList<Bar> AlignToLatest(
        string code, IReadOnlyList<Bar> rawBars, IReadOnlyList<AdjustFactorCalculator.ExDividend> events)
    {
        if (rawBars.Count == 0 || events.Count == 0) return rawBars;
        var adjusted = AdjustFactorCalculator.BuildAdjusted(code, rawBars, events, out _);
        if (adjusted.Count == 0 || adjusted[^1].Close <= 0) return rawBars;
        double k = rawBars[^1].Close / adjusted[^1].Close;
        foreach (var b in adjusted) { b.Open *= k; b.High *= k; b.Low *= k; b.Close *= k; }
        return adjusted;
    }
}
