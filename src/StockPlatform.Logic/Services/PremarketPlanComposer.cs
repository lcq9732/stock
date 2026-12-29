using StockPlatform.Logic.Models;

namespace StockPlatform.Logic.Services;

/// <summary>
/// 把一只票的消息、日程、价位、资金拼成一张盘前卡片（2026-12-28，见 doc/premarket-plan-design.md §5）。
/// 纯计算，不读库；"现在几点"也从外面传进来，历史数据能原样回放。
///
/// 三条硬规矩：
/// · 持仓的止损止盈**只用晨检那一套**，这里不另立；
/// · 总开关关着时，待买的票一律"不建新仓"；
/// · 底仓不给买卖预案。
/// </summary>
public static class PremarketPlanComposer
{
    /// <summary>日程往后看多少天。</summary>
    public const int UpcomingDays = 30;

    /// <summary>已看过的重点公告往回列多少天。</summary>
    public const int RecentKeyDays = 30;

    /// <summary>几天之内的日程算"有事"，排到前面。</summary>
    public const int SoonDays = 7;

    /// <summary>
    /// 数据抓完多久以内算新鲜。晚上 20:30 抓的，第二天中午前都算；
    /// 头天早上抓的到第二天早上就不算了，周五晚上的到周一早上也不算——中间都可能有新消息。
    /// </summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromHours(16);

    private static readonly TimeOnly CloseTime = new(15, 0);

    /// <summary>
    /// 最近一次收盘的时刻——之后才第一次看到的公告算"新"。
    /// 晚上看是当天 15:00，第二天早上看是前一交易日 15:00，周一早上看是周五 15:00。
    /// </summary>
    /// <param name="tradingDays">交易日，升序。</param>
    public static DateTime? LastClose(IReadOnlyList<DateOnly> tradingDays, DateTime now)
    {
        for (int i = tradingDays.Count - 1; i >= 0; i--)
            if (tradingDays[i].ToDateTime(CloseTime) <= now) return tradingDays[i].ToDateTime(CloseTime);
        return null;
    }

    public static MarketGate GateOf(bool? csi300AboveMa60, bool? chinextAboveMa60) =>
        ((csi300AboveMa60 == true ? 1 : 0) + (chinextAboveMa60 == true ? 1 : 0)) switch
        {
            2 => MarketGate.Open, 1 => MarketGate.Half, _ => MarketGate.Closed,   // 数据不足按"线下"算，跟晨检一致
        };

    public static bool IsFresh(DateTime? at, DateTime now) => at is { } t && now - t <= FreshFor;

    public static PremarketCard Compose(PremarketStockInput s, MarketGate gate, DateTime lastClose, DateTime now)
    {
        var today = DateOnly.FromDateTime(now);

        var all = s.Announcements
            .Select(a => (Item: new PremarketNews(DateOnly.FromDateTime(a.PublishTime), a.Title, a.Url,
                                                  AnnouncementTriage.Classify(a.Title)),
                          // 回补进来的那批，第一次看到的时刻全一样，只能按公告日期判
                          IsNew: a.IsBackfill ? a.PublishTime.Date >= lastClose.Date : a.FirstSeen >= lastClose))
            .ToList();
        var news = all.Where(x => x.IsNew && x.Item.Tier != AnnouncementTier.Routine).Select(x => x.Item)
            .OrderBy(n => n.Tier).ThenByDescending(n => n.Date).ToList();
        var routine = all.Where(x => x.IsNew && x.Item.Tier == AnnouncementTier.Routine).Select(x => x.Item).ToList();
        var recentKey = all.Where(x => !x.IsNew && x.Item.Tier == AnnouncementTier.Key
                                       && x.Item.Date >= today.AddDays(-RecentKeyDays))
            .Select(x => x.Item).OrderByDescending(n => n.Date).ToList();

        var problem = s.AnnouncementsOkAt is not { } ok ? "公告没抓到，不代表没消息"
            : IsFresh(ok, now) ? null
            : $"公告只抓到 {ok:MM-dd HH:mm}，之后的不知道";

        var upcoming = s.Upcoming.Where(u => u.Pinned || u.Date >= today && u.Date <= today.AddDays(UpcomingDays))
            .OrderBy(u => !u.Pinned).ThenBy(u => u.Date).ToList();

        // 排序：新的重点公告、触发纪律 → 其它新公告、一周内有日程 → 没事的
        int rank = news.Any(n => n.Tier == AnnouncementTier.Key) || s.Discipline is { IsUrgent: true } ? 0
            : news.Count > 0 || upcoming.Any(u => !u.Pinned && u.Date <= today.AddDays(u.SoonWithin)) ? 1 : 2;

        var note = s.Role == PremarketRole.Holding ? s.Discipline : null;
        return new PremarketCard(s.Code, s.Name, s.Role, s.AlsoCore, s.Levels, news, routine, recentKey, problem,
            upcoming, MoneyOf(s.MainNet), s.MainNet.Count > 0 ? s.MainNet[0].Day : null,
            note?.Items.Where(i => i.Tag is not null).ToList() ?? [], note?.AdviceText ?? "", PlanOf(s, gate, upcoming, today), rank < 2, rank);
    }

    /// <summary>有事的在前；一样轻重时持仓在前、底仓在后。</summary>
    public static IReadOnlyList<PremarketCard> Order(IEnumerable<PremarketCard> cards) =>
        cards.OrderBy(c => c.Rank).ThenBy(c => c.Role).ThenBy(c => c.Code, StringComparer.Ordinal).ToList();

    private static List<string> PlanOf(
        PremarketStockInput s, MarketGate gate, IReadOnlyList<UpcomingEvent> upcoming, DateOnly today)
    {
        var plan = new List<string>();
        if (s.Role == PremarketRole.Core) return plan;

        if (s.Role == PremarketRole.Holding && s.Discipline is { } d)
            plan.AddRange(d.Items.Where(i => i.Do is not null).Select(i => i.Do!));

        if (upcoming.FirstOrDefault(u => !u.Pinned && u.Date <= today.AddDays(3)) is { } soon)
            plan.Add($"三天内有事：{soon.Date:MM-dd} {soon.Text}");

        if (s.Role == PremarketRole.Candidate && gate == MarketGate.Closed)
        {
            plan.Add("大盘总开关关闭 → 不建新仓");
            return plan;
        }

        if (s.Levels is not { } lv)
        {
            plan.Add("本地没有K线，算不出价位");
            return plan;
        }

        bool holding = s.Role == PremarketRole.Holding;
        if (!holding && gate == MarketGate.Half) plan.Add("大盘总开关半开 → 只轻仓试");
        // 晨检已经叫止损、止盈或清仓了，就不能再说"站上某价就继续拿着"——两句话打架，人只会挑爱听的那句
        bool told = holding && s.Discipline is { IsUrgent: true };
        if (lv.Above.Count > 0 && !told)
            plan.Add($"放量站上 {lv.Above[0].Price:F2} → " + (holding ? "转强，按原计划拿着" : "可按计划操作"));

        // 60 日低点是最后一道线，单独说；最近的支撑正好就是它时只说一次
        var near = lv.Below.FirstOrDefault(b => lv.Low60 is not { } low || Math.Abs(b.Price / low - 1) >= KeyPriceLevels.MergeWithin);
        if (near is not null) plan.Add($"跌破 {near.Price:F2} → " + (holding ? "不加仓" : "先不买"));
        if (lv.Low60 is { } low60) plan.Add($"跌破 {low60:F2} → 60日新低，" + (holding ? "复核买入理由" : "放弃这次计划"));
        return plan;
    }

    private static IReadOnlyList<MoneyPart> MoneyOf(IReadOnlyList<(DateOnly Day, double Net)> net)
    {
        if (net.Count == 0) return [];
        if (net.Count == 1) return [new("当天", net[0].Net)];
        var parts = new List<MoneyPart> { new("近2日", net.Take(2).Sum(x => x.Net)) };
        if (net.Count >= 10) parts.Add(new("近10日", net.Take(10).Sum(x => x.Net)));
        return parts;
    }
}
