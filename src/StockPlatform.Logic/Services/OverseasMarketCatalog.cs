namespace StockPlatform.Logic.Services;

/// <summary>
/// 盘前要看的外盘标的（2026-12-28，见 doc/premarket-plan-design.md §3.2）。
///
/// ⚠ 费城半导体**指数**（us.SOX）腾讯取不到，用跟踪它的 ETF（SOXX）代替，名字里写明是 ETF。
/// </summary>
public static class OverseasMarketCatalog
{
    /// <param name="Symbol">腾讯的代码。</param>
    /// <param name="IsHongKong">true＝港股；false＝美股。决定收盘时刻怎么算。</param>
    public sealed record Entry(string Symbol, string Name, bool IsHongKong);

    /// <summary>顺序就是页面上的顺序。</summary>
    public static readonly IReadOnlyList<Entry> All =
    [
        new("us.IXIC", "纳指", false),
        new("us.INX", "标普500", false),
        new("usSOXX", "半导体ETF", false),
        new("usNVDA", "英伟达", false),
        new("usMU", "美光", false),
        new("usTSM", "台积电", false),
        new("hkHSI", "恒生", true),
        new("hkHSTECH", "恒生科技", true),
    ];

    /// <summary>
    /// <paramref name="now"/> 这一刻，当地 <paramref name="tradeDate"/> 那天的行情定稿了没有。
    ///
    /// 收盘后各留 15~20 分钟：美股 16:00 收盘、港股 16:10 收市竞价结束。美股节前会提前到 13:00 收盘，
    /// 那种日子在 13:00~16:15 之间抓会被多标一次"盘中"——只是标得保守，值没错。
    /// </summary>
    public static bool IsFinal(bool isHongKong, DateOnly tradeDate, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, isHongKong ? HongKong : NewYork);
        var today = DateOnly.FromDateTime(local.DateTime);
        if (tradeDate != today) return tradeDate < today;
        return TimeOnly.FromDateTime(local.DateTime) >= (isHongKong ? new TimeOnly(16, 30) : new TimeOnly(16, 15));
    }

    private static readonly TimeZoneInfo HongKong = TimeZoneInfo.FindSystemTimeZoneById("Asia/Hong_Kong");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
}
