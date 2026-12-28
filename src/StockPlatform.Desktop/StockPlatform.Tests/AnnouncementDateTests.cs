using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;
using Xunit;

namespace StockPlatform.Tests;

/// <summary>
/// 减持窗口、股东会日期的提取和排日程（2026-12-28，见 doc/premarket-plan-design.md §11）。
/// 正文片段都摘自真实公告，断行和空格照 PDF 转出来的原样留着。
/// </summary>
public class AnnouncementDateTests
{
    private const AnnouncementDateKind Plan = AnnouncementDateKind.ReductionPlan, Meet = AnnouncementDateKind.ShareholderMeeting;

    [Theory]
    [InlineData("关于持股5%以上股东及公司董事、高级管理人员拟减持公司股份的预披露公告", Plan)]
    [InlineData("罗曼股份：董事、高级管理人员减持股份计划公告", Plan)]
    [InlineData("关于回购股份集中竞价减持计划的公告", Plan)]
    [InlineData("股东拟减持股份的预披露公告（再次披露）", Plan)]
    [InlineData("关于召开2027年第一次临时股东会的通知", Meet)]
    [InlineData("康辰药业关于召开2026年第二次临时股东大会的通知", Meet)]
    [InlineData("关于公司董事、高级管理人员减持计划实施完毕的公告", null)]
    [InlineData("董事、高级管理人员提前终止减持计划暨减持股份结果公告", null)]
    [InlineData("关于控股股东之一致行动人减持股份触及1%整数倍的公告", null)]
    [InlineData("关于控股股东及实际控制人自愿承诺未来6个月不减持公司股份的公告", null)]
    [InlineData("控股股东关于本次交易期间股份减持计划的承诺函", null)]
    [InlineData("2026年第一次临时股东会决议公告", null)]
    [InlineData("关于延期召开2026年第二次临时股东会的通知", null)]
    [InlineData("2026年第一次临时股东会会议资料", null)]
    public void 标题(string title, AnnouncementDateKind? kind) => Assert.Equal(kind, AnnouncementDateExtractor.KindOf(title));

    [Fact]
    public void 改期取消_和结束()
    {
        Assert.True(AnnouncementDateExtractor.IsMeetingChange("关于延期召开2026年第二次临时股东会的公告"));
        Assert.False(AnnouncementDateExtractor.IsMeetingChange("关于2026年第二次临时股东会取消部分议案的公告"));
        Assert.True(AnnouncementDateExtractor.IsReductionEnd("股东减持股份结果公告"));
        Assert.False(AnnouncementDateExtractor.IsReductionEnd("关于回购股份集中竞价减持股份进展公告"));
    }

    private static readonly DateOnly[] Days = Enumerable.Range(0, 400).Select(new DateOnly(2026, 6, 1).AddDays)
        .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToArray();

    private static IReadOnlyList<AnnouncementDates> X(AnnouncementDateKind k, string text, string publish) =>
        AnnouncementDateExtractor.Extract(k, text, DateOnly.Parse(publish), Days);

    [Fact]
    public void 减持_同宇_日期被断行劈开_取最大一笔() =>
        Assert.Equal([new(new(2026, 10, 13), new(2027, 1, 12), null, 1.6126)], X(Plan, """
            起15个交易日后的 3 个月内（2026年10月13日至2027年 1 月12日），以集
            中竞价、大宗交易方式减持本公司股份不超过903,035股（占公司总股本比例
            1.6126%）。
            华先生计划自本公告披露之日起15个交易日后的 3 个月内（2026年10月13日
            至2027年 1 月12日），以集中竞价、大宗交易方式减持本公司股份不超过632,135
            股（占公司总股本比例1.1288%）。任意连续90个自然日内，减持股份的总数不得超过公司股份总数的1%
            """, "2026-09-11"));

    /// <summary>沪市表格，并且附着过去 12 个月的减持记录——那段日期早于公告日，不能当成窗口。</summary>
    [Fact]
    public void 减持_沪市表格_过去的减持记录不算() =>
        Assert.Equal([new(new(2026, 7, 20), new(2026, 10, 19), null, 1)], X(Plan, """
            股东名称 减持数量（股） 减持比例 减持期间
            某某 1,000,000 0.14% 2026/2/3～2026/4/30
            计划减持数量 不超过：7,170,474股
            计划减持比例 不超过：1%
            减持期间 2026年7月20日～2026年10月19日
            """, "2026-06-27"));

    [Fact]
    public void 减持_只写相对日期的按交易日历推_并标成推算()
    {
        var d = Assert.Single(X(Plan, "计划自本公告披露之日起十五个交易日后的三个月内减持不超过500,000股（占公司总股本的0.1222%）", "2026-10-08"));
        // 10-08 之后第 15 个（工作日）是 10-29，窗口从下一个 10-30 起
        Assert.Equal(new AnnouncementDates(new(2026, 10, 30), new(2027, 1, 29), null, 0.1222, true), d);
        Assert.Empty(AnnouncementDateExtractor.Extract(Plan, "本公告披露之日起15个交易日后的3个月内", new(2026, 5, 1), Days));   // 日历盖不住公告日
    }

    [Fact]
    public void 减持_占自己持股的比例不要_读不出来就是空()
    {
        Assert.Null(Assert.Single(X(Plan, "2026年10月13日至2027年1月12日减持不超过10,500股，占其所持股份的25%", "2026-09-11")).MaxPct);
        Assert.Empty(X(Plan, "计划减 减持 期间 自本 公告 起15 益分派 个交 易日 转增 后的 3个 月内", "2026-10-21"));
    }

    [Fact]
    public void 股东会_深市写法() =>
        Assert.Equal([new(new(2027, 1, 11), new(2027, 1, 11), new DateOnly(2027, 1, 5))], X(Meet, """
            （1）现场会议时间：2027年 1 月11日14:30。
            6、会议的股权登记日：2027年 1 月 5 日。
            """, "2026-12-25"));

    [Fact]
    public void 股东会_沪市写法_登记日在表格里() =>
        Assert.Equal([new(new(2026, 7, 7), new(2026, 7, 7), new DateOnly(2026, 6, 30))], X(Meet, """
             股东会召开日期：2026年7月7日
            (一) 股权登记日下午收市时在中国证券登记结算有限责任公司上海分公司登
            记在册的公司股东有权出席股东会（具体情况详见下表）。该代理人不必是公司股东。
            股份类别 股票代码 股票简称 股权登记日
            Ａ股 601138 工业富联 2026/6/30
            """, "2026-06-19"));

    [Fact]
    public void 股东会_日期不合理就不要() =>
        Assert.Empty(X(Meet, "现场会议时间：2025年1月11日14:30", "2026-12-25"));

    // ─────────────────── 排日程 ───────────────────

    private static readonly DateOnly Today = new(2026, 12, 28);
    private const string PlanTitle = "关于股东减持股份的预披露公告", MeetTitle = "关于召开2027年第一次临时股东会的通知";

    private static DatedAnnouncement A(string id, string day, string title, params AnnouncementDates[] d) =>
        new(id, DateOnly.Parse(day), title, "u" + id, d);
    private static AnnouncementDates W(string a, string b, double? pct = null, bool est = false) =>
        new(DateOnly.Parse(a), DateOnly.Parse(b), null, pct, est);
    private static IReadOnlyList<UpcomingEvent> Build(params DatedAnnouncement[] rows) => AnnouncementSchedule.Build(rows, Today);

    [Fact]
    public void 窗口开着_一直列着()
    {
        var e = Assert.Single(Build(A("1", "2026-09-11", PlanTitle, W("2026-10-13", "2027-01-12", 1.6126))));
        Assert.Equal(("减持窗口中：10-13 至 01-12，最大一笔不超过 1.6126%", "u1", true), (e.Text, e.Url, e.Pinned));
    }

    [Fact]
    public void 窗口还没开_开始那天列出来_推算的加约()
    {
        var e = Assert.Single(Build(A("1", "2026-12-15", PlanTitle, W("2027-01-06", "2027-04-05", null, true))));
        Assert.Equal((new DateOnly(2027, 1, 6), "减持窗口开始（约 01-06 至 04-05）", false, 3), (e.Date, e.Text, e.Pinned, e.SoonWithin));
        Assert.True(Assert.Single(Build(A("1", "2026-12-25", PlanTitle, W("2027-02-10", "2027-05-09")))).Pinned);   // 超出 30 天也不能漏
    }

    [Fact]
    public void 有了结果公告_窗口不撤只加注_更早的结果不算()
    {
        var plan = A("1", "2026-09-07", PlanTitle, W("2026-09-30", "2026-12-29"));
        Assert.EndsWith("；12-24 已有减持结果公告", Assert.Single(Build(plan, A("2", "2026-12-24", "股东减持股份结果公告"))).Text);
        Assert.DoesNotContain("结果", Assert.Single(Build(plan, A("2", "2026-08-24", "股东减持股份结果公告"))).Text);
    }

    [Fact]
    public void 过期的不列_同一窗口发两遍的只列一条()
    {
        Assert.Empty(Build(A("1", "2026-08-25", PlanTitle, W("2026-09-16", "2026-12-15"))));
        var e = Assert.Single(Build(A("1", "2026-10-08", PlanTitle, W("2026-10-30", "2027-01-29", 2)),
                                    A("2", "2026-10-09", PlanTitle, W("2026-10-30", "2027-01-29", 3))));
        Assert.Contains("3%", e.Text);
    }

    [Fact]
    public void 没读出来和没下载到_都要说()
    {
        Assert.Contains("日期没读出来", Assert.Single(Build(A("1", "2026-10-21", PlanTitle))).Text);
        Assert.Contains("还没下载到", Assert.Single(Build(new DatedAnnouncement("1", new(2026, 12, 21), MeetTitle, null, null))).Text);
        Assert.Empty(Build(A("1", "2026-11-05", MeetTitle)));   // 会早开完了
    }

    [Fact]
    public void 股东会_登记日和开会日各一行_延期的提醒看原文()
    {
        var m = A("1", "2026-12-25", MeetTitle, new AnnouncementDates(new(2027, 1, 11), new(2027, 1, 11), new DateOnly(2027, 1, 5)));
        Assert.Equal([(new DateOnly(2027, 1, 5), "股权登记日（临时股东会）"), (new DateOnly(2027, 1, 11), "临时股东会")],
                     Build(m).Select(e => (e.Date, e.Text)));
        Assert.All(Build(m, A("2", "2026-12-27", "关于延期召开2027年第一次临时股东会的公告")), e => Assert.Contains("延期或取消", e.Text));
    }

    [Fact]
    public void 卡片_一直挂着的不算有事_开始前三天才算()
    {
        PremarketCard Card(params DatedAnnouncement[] rows) => PremarketPlanComposer.Compose(
            new("301630", "同宇新材", PremarketRole.Core, false, null, [], new DateTime(2026, 12, 28, 7, 31, 0), Build(rows), [], null),
            MarketGate.Open, new DateTime(2026, 12, 25, 15, 0, 0), new DateTime(2026, 12, 28, 7, 40, 0));

        var open = Card(A("1", "2026-09-11", PlanTitle, W("2026-10-13", "2027-06-12")));
        Assert.Equal((1, false), (open.Upcoming.Count, open.HasSomething));
        Assert.False(Card(A("1", "2026-12-08", PlanTitle, W("2027-01-02", "2027-04-01"))).HasSomething);
        Assert.True(Card(A("1", "2026-12-08", PlanTitle, W("2026-12-31", "2027-03-30"))).HasSomething);
    }
}
