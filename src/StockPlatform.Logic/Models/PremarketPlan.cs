using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Services;

namespace StockPlatform.Logic.Models;

/// <summary>这只票在盘前策略页上按哪种身份对待。</summary>
public enum PremarketRole
{
    /// <summary>主动仓里买了还没卖完。</summary>
    Holding,
    /// <summary>主动仓里打算买还没买的。</summary>
    Candidate,
    /// <summary>底仓。**只给消息和日程，不给买卖预案**——短线纪律不能误伤底仓。</summary>
    Core,
}

/// <summary>大盘总开关（跟每日晨检同一条规则：沪深300、创业板指各自在不在 60 日线上）。</summary>
public enum MarketGate { Closed, Half, Open }

/// <summary>接下来要防的一个日子。</summary>
/// <param name="Url">公告原文；不是从公告来的为 null。</param>
/// <param name="Pinned">
/// 一直列着、不受"未来 30 天"限制，也不算"有事"——正开着的减持窗口要挂三个月，天天顶在最前面就没人看了。
/// </param>
public sealed record UpcomingEvent(DateOnly Date, string Text, string? Url = null, bool Pinned = false)
{
    /// <summary>几天之内算"有事"，排到前面。</summary>
    public int SoonWithin { get; init; } = PremarketPlanComposer.SoonDays;
}

/// <summary>晨检的一条纪律，拆成卡片上用得着的几段。</summary>
/// <param name="Text">晨检"今日动作"里的原句——卡片上鼠标停在标签上能看到。</param>
/// <param name="Tag">发生了什么，几个字，做成标签；null＝不出标签。</param>
/// <param name="Do">该怎么办，进预案；null＝只是提醒，没有动作。</param>
/// <param name="IsUrgent">标签要不要用最醒目的颜色。</param>
public sealed record DisciplineItem(string Text, string? Tag, string? Do, bool IsUrgent = false);

/// <summary>晨检已有的纪律，原样搬过来。</summary>
/// <param name="AdviceText">晨检的止损、止盈参考价；没有为空。</param>
/// <param name="IsUrgent">有没有触发止损、止盈、筹码这类要动手的。</param>
public sealed record DisciplineNote(IReadOnlyList<DisciplineItem> Items, string AdviceText, bool IsUrgent);

/// <summary>一段时间的主力净流入。</summary>
public sealed record MoneyPart(string Label, double Net);

/// <summary>算一张卡片要的全部输入。</summary>
/// <param name="AnnouncementsOkAt">这只票公告最近一次抓成功的时刻；null＝从没抓到过。</param>
/// <param name="MainNet">主力净流入（元），按交易日**从新到旧**。</param>
public sealed record PremarketStockInput(
    string Code, string Name, PremarketRole Role, bool AlsoCore,
    KeyPriceLevels? Levels,
    IReadOnlyList<StoredAnnouncement> Announcements, DateTime? AnnouncementsOkAt,
    IReadOnlyList<UpcomingEvent> Upcoming,
    IReadOnlyList<(DateOnly Day, double Net)> MainNet,
    DisciplineNote? Discipline);

/// <summary>卡片上的一条公告。</summary>
public sealed record PremarketNews(DateOnly Date, string Title, string? Url, AnnouncementTier Tier);

/// <summary>一只票的盘前卡片。</summary>
/// <param name="News">上个交易日收盘以来新出的，重点在前；例行的不在里面。</param>
/// <param name="RoutineNews">新出的例行公告，页面上折叠。</param>
/// <param name="RecentKey">最近 30 天里已经看过的重点公告。</param>
/// <param name="NewsProblem">公告没抓到时的说明；null＝抓到了。**有它的时候不能说"没有新消息"。**</param>
/// <param name="Money">主力净流入，近的在前；没有数据为空。</param>
/// <param name="MoneyDay">资金数据到哪一天。</param>
/// <param name="Tags">晨检纪律的标签；底仓为空。</param>
/// <param name="AdviceText">晨检的止损、止盈参考价；没有为空。</param>
/// <param name="Plan">预案，一行一条；底仓为空。</param>
/// <param name="HasSomething">有没有值得先看的事——排序用。</param>
public sealed record PremarketCard(
    string Code, string Name, PremarketRole Role, bool AlsoCore, KeyPriceLevels? Levels,
    IReadOnlyList<PremarketNews> News, IReadOnlyList<PremarketNews> RoutineNews, IReadOnlyList<PremarketNews> RecentKey,
    string? NewsProblem, IReadOnlyList<UpcomingEvent> Upcoming,
    IReadOnlyList<MoneyPart> Money, DateOnly? MoneyDay,
    IReadOnlyList<DisciplineItem> Tags, string AdviceText, IReadOnlyList<string> Plan, bool HasSomething, int Rank);

/// <summary>某类数据截至什么时候。</summary>
/// <param name="IsStale">过期或没抓到——页面标红。</param>
public sealed record DataAsOf(string Label, string Text, bool IsStale);
