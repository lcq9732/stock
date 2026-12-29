using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;
using Xunit;

namespace StockPlatform.Tests;

/// <summary>【盘前策略】的纯计算：价位、公告分档、预案（2026-12-28，见 doc/premarket-plan-design.md §5）。</summary>
public class PremarketPlanTests
{
    private static Bar B(int day, double close, double? high = null, double? low = null) => new()
    {
        Code = "300990", Granularity = Granularity.DayRaw, PeriodStart = new DateTime(2026, 1, 1).AddDays(day),
        Open = close, Close = close, High = high ?? close, Low = low ?? close,
    };

    // ─────────────────── 价位 ───────────────────

    [Fact]
    public void 价位_上方取两个下方取三个_由近到远()
    {
        // 前 40 根 90，接着 15 根 120，最后 5 根 100：5日线 100、10日线 110、20日线 115、60日线 98.33
        var bars = Enumerable.Range(0, 40).Select(i => B(i, 90)).Concat(Enumerable.Range(40, 15).Select(i => B(i, 120)))
            .Concat(Enumerable.Range(55, 4).Select(i => B(i, 100))).Append(B(59, 100, 104, 97)).ToList();
        var l = KeyPriceLevels.Compute(bars)!;

        Assert.Equal([(104d, "昨高"), (110d, "10日线")], l.Above.Select(x => (x.Price, x.Label)));
        Assert.Equal(["5日线", "60日线", "昨低/20日低点"], l.Below.Select(x => x.Label));
        Assert.Equal(90, l.Low60);
        Assert.Equal(0, l.ChangePct);
    }

    [Fact]
    public void 价位_相距不到千分之五的合并_用离现价近的那个价()
    {
        var bars = Enumerable.Range(0, 5).Select(i => B(i, 100)).Append(B(5, 100, 105, 99.6)).ToList();
        var l = KeyPriceLevels.Compute(bars)!;
        var s = Assert.Single(l.Below);
        Assert.Equal((100d, "5日线/昨低"), (s.Price, s.Label));
    }

    [Fact]
    public void 价位_K线不够就少算几条_没有K线返回空()
    {
        Assert.Null(KeyPriceLevels.Compute([]));
        var l = KeyPriceLevels.Compute([B(0, 10, 11, 9)])!;
        Assert.Equal(["昨高"], l.Above.Select(x => x.Label));
        Assert.Null(l.Low60);
        Assert.Null(l.ChangePct);
    }

    /// <summary>10送10 之后不调的话，除权前的 200 会把均线抬到现价上方，凭空多出一条压力。</summary>
    [Fact]
    public void 价位_除过权的按最新价对齐()
    {
        var raw = new List<Bar> { B(0, 200), B(1, 200), B(2, 100), B(3, 101) };
        var ex = new AdjustFactorCalculator.ExDividend(raw[2].PeriodStart, 1.0, 0);
        var a = KeyPriceLevels.AlignToLatest("300990", raw, [ex]);
        Assert.Equal([100, 100, 100, 101], a.Select(b => Math.Round(b.Close, 6)));
        Assert.Equal(200, raw[0].Close);   // 不改入参
        Assert.Same(raw, KeyPriceLevels.AlignToLatest("300990", raw, []));
    }

    // ─────────────────── 公告分档 ───────────────────

    [Theory]
    [InlineData("关于持股5%以上股东减持股份预披露公告", AnnouncementTier.Key)]
    [InlineData("关于拟签订液冷项目投资协议的公告", AnnouncementTier.Key)]
    [InlineData("2026年度业绩预告", AnnouncementTier.Key)]
    [InlineData("关于收到深圳证券交易所问询函的公告", AnnouncementTier.Key)]
    [InlineData("关于首次回购公司股份的公告", AnnouncementTier.Key)]
    [InlineData("股票交易异常波动公告", AnnouncementTier.Key)]
    [InlineData("300990同飞股份投资者关系管理信息20261225", AnnouncementTier.Normal)]
    [InlineData("关于召开2027年第一次临时股东会的通知", AnnouncementTier.Normal)]
    [InlineData("关于部分股票期权注销完成的公告", AnnouncementTier.Normal)]
    [InlineData("关于举办2026年半年度业绩说明会的公告", AnnouncementTier.Normal)]
    [InlineData("关于公司新增对外担保额度的公告", AnnouncementTier.Normal)]
    [InlineData("律师事务所关于股东减持股份的法律意见书", AnnouncementTier.Routine)]
    [InlineData("关于向特定对象发行股票申请文件审核问询函回复的核查意见", AnnouncementTier.Routine)]
    [InlineData("关于使用闲置募集资金进行现金管理的公告", AnnouncementTier.Routine)]
    [InlineData("关于修订公司《章程》及《董事会议事规则》的公告", AnnouncementTier.Routine)]
    [InlineData("关于签订募集资金三方监管协议的公告", AnnouncementTier.Routine)]
    [InlineData("独立董事候选人声明与承诺（温素彬）", AnnouncementTier.Routine)]
    [InlineData("天津市依依卫生用品股份有限公司对外投资管理制度", AnnouncementTier.Routine)]
    [InlineData("中信证券股份有限公司关于三河同飞制冷股份有限公司2026年度向特定对象发行股票之上市保荐书", AnnouncementTier.Routine)]
    [InlineData("无锡航亚科技股份有限公司关于使用募集资金置换预先投入募集资金投资项目及已支付发行费用的自筹资金的公告", AnnouncementTier.Normal)]
    [InlineData("关于与三河经济开发区管理委员会签订智算液冷温控项目协议暨对外投资的公告", AnnouncementTier.Key)]
    [InlineData("一份从没见过的公告", AnnouncementTier.Normal)]   // 不认识的不能折叠
    public void 公告分档(string title, AnnouncementTier tier) => Assert.Equal(tier, AnnouncementTriage.Classify(title));

    // ─────────────────── "新"从什么时候算起 ───────────────────

    private static readonly DateOnly[] Days = [new(2026, 12, 24), new(2026, 12, 25), new(2026, 12, 28), new(2026, 12, 29)];

    [Theory]
    [InlineData("2026-12-28T20:30", "2026-12-28T15:00")]   // 当晚看：当天收盘以后
    [InlineData("2026-12-29T07:40", "2026-12-28T15:00")]   // 第二天早上
    [InlineData("2026-12-28T07:40", "2026-12-25T15:00")]   // 周一早上：周五收盘以后
    [InlineData("2026-12-27T10:00", "2026-12-25T15:00")]   // 周末
    [InlineData("2026-12-28T10:00", "2026-12-25T15:00")]   // 盘中
    public void 最近一次收盘(string now, string expected) =>
        Assert.Equal(DateTime.Parse(expected), PremarketPlanComposer.LastClose(Days, DateTime.Parse(now)));

    [Fact]
    public void 日历空时说不出来() => Assert.Null(PremarketPlanComposer.LastClose([], DateTime.Now));

    // ─────────────────── 卡片 ───────────────────

    private static readonly DateTime Now = new(2026, 12, 28, 7, 40, 0);
    private static readonly DateTime LastClose = new(2026, 12, 25, 15, 0, 0);
    private static readonly KeyPriceLevels Levels = new(new(2026, 12, 25), 129.3, 1.8,
        [new(131.9, "昨高"), new(133, "10日线")], [new(127.7, "5日线"), new(124.8, "昨低"), new(123.8, "60日低点")], 123.8);

    private static readonly DisciplineNote Normal = new([new("正常", null, "晨检正常，继续持有")], "止损 110.00　止盈 190.00", false);
    private static readonly DisciplineNote Stopped = new(
        [new("止损纪律", "止损已触发", "止损：减仓或清仓", true), new("筹码警示", "户数 +28%", null)], "止损 298.35", true);

    private static StoredAnnouncement Ann(string title, string day, string? seen = null, bool backfill = false) =>
        new(title, "301630", DateTime.Parse(day), title, null, DateTime.Parse(seen ?? "2026-12-28 07:31"), backfill);

    private static PremarketStockInput In(PremarketRole role, IReadOnlyList<StoredAnnouncement>? ann = null,
        DateTime? okAt = null, IReadOnlyList<UpcomingEvent>? upcoming = null, DisciplineNote? note = null,
        KeyPriceLevels? levels = null, string code = "301630", bool never = false,
        IReadOnlyList<(DateOnly, double)>? money = null) =>
        new(code, "同宇新材", role, false, levels ?? Levels, ann ?? [], never ? null : okAt ?? Now.AddMinutes(-9),
            upcoming ?? [], money ?? [], note);

    private static PremarketCard Card(PremarketStockInput i, MarketGate gate = MarketGate.Open) =>
        PremarketPlanComposer.Compose(i, gate, LastClose, Now);

    /// <summary>设计文档的验收例子：首次回补进来的 90 天公告里，12-25 的调研记录算新、12-10 的项目公告进"近期重点"。</summary>
    [Fact]
    public void 回补进来的按公告日期判新旧()
    {
        var c = Card(In(PremarketRole.Holding,
        [
            Ann("投资者关系活动记录表", "2026-12-25", backfill: true),
            Ann("关于对外投资液冷项目的公告", "2026-12-10", backfill: true),
            Ann("关于对外投资旧项目的公告", "2026-10-10", backfill: true),
            Ann("第一届董事会决议公告", "2026-12-10", backfill: true),
        ]));
        Assert.Equal("投资者关系活动记录表", Assert.Single(c.News).Title);
        Assert.Equal("关于对外投资液冷项目的公告", Assert.Single(c.RecentKey).Title);
    }

    /// <summary>平时抓的按"第一次看到"判：日期写着 12-24、但今早才抓到的，对我就是新的；反过来早就看过的不算。</summary>
    [Fact]
    public void 平时抓的按第一次看到判新旧_重点排前_例行单列()
    {
        var c = Card(In(PremarketRole.Holding,
        [
            Ann("关于召开股东会的通知", "2026-12-28"),
            Ann("股东减持预披露公告", "2026-12-24"),
            Ann("某律师的法律意见书", "2026-12-28"),
            Ann("关于重大合同的公告", "2026-12-28", seen: "2026-12-25 11:00"),
        ]));
        Assert.Equal(["股东减持预披露公告", "关于召开股东会的通知"], c.News.Select(n => n.Title));
        Assert.Single(c.RoutineNews);
        Assert.Equal("关于重大合同的公告", Assert.Single(c.RecentKey).Title);
        Assert.Equal(0, c.Rank);
    }

    [Fact]
    public void 没抓到要说出来_不能当成没消息()
    {
        Assert.Contains("没抓到", Card(In(PremarketRole.Core, never: true)).NewsProblem);
        Assert.Contains("12-25 20:31", Card(In(PremarketRole.Core, okAt: new(2026, 12, 25, 20, 31, 0))).NewsProblem);
        Assert.Null(Card(In(PremarketRole.Core)).NewsProblem);
    }

    [Fact]
    public void 持仓_晨检纪律在最前_价位只作补充()
    {
        var c = Card(In(PremarketRole.Holding, note: Normal), MarketGate.Closed);
        Assert.Equal(
        [
            "晨检正常，继续持有",
            "放量站上 131.90 → 转强，按原计划拿着", "跌破 127.70 → 不加仓", "跌破 123.80 → 60日新低，复核买入理由",
        ], c.Plan);
        Assert.Empty(c.Tags);
        Assert.Equal("止损 110.00　止盈 190.00", c.AdviceText);
    }

    /// <summary>真跑时发现的：已触发止损的票，预案里还写着"转强，按原计划拿着"。</summary>
    [Fact]
    public void 晨检已经叫动手的_不再说继续拿着()
    {
        var c = Card(In(PremarketRole.Holding, note: Stopped));
        var plan = c.Plan;
        Assert.Equal("止损：减仓或清仓", plan[0]);
        Assert.Equal(["止损已触发", "户数 +28%"], c.Tags.Select(t => t.Tag));   // 只提醒、没动作的不进预案
        Assert.DoesNotContain(plan, p => p.Contains("户数"));
        Assert.DoesNotContain(plan, p => p.Contains("拿着"));
        Assert.Contains(plan, p => p.Contains("60日新低"));
    }

    [Fact]
    public void 待买_总开关关着只说不建新仓_半开提醒轻仓()
    {
        Assert.Equal(["大盘总开关关闭 → 不建新仓"], Card(In(PremarketRole.Candidate), MarketGate.Closed).Plan);
        var half = Card(In(PremarketRole.Candidate), MarketGate.Half).Plan;
        Assert.Contains("只轻仓试", half[0]);
        Assert.Contains("可按计划操作", half[1]);
    }

    [Fact]
    public void 底仓不给买卖预案()
    {
        var c = Card(In(PremarketRole.Core, upcoming: [new(new(2026, 12, 29), "除权除息")], note: Stopped));
        Assert.Empty(c.Plan);
        Assert.Empty(c.Tags);
        Assert.Equal("", c.AdviceText);
        Assert.Single(c.Upcoming);
    }

    [Fact]
    public void 最近的支撑就是60日低点时只说一次()
    {
        var lv = Levels with { Below = [new(123.8, "昨低/60日低点")] };
        Assert.Single(Card(In(PremarketRole.Holding, levels: lv)).Plan, p => p.StartsWith("跌破"));
    }

    [Fact]
    public void 日程只列30天内_三天内的写进预案()
    {
        var c = Card(In(PremarketRole.Holding, upcoming:
            [new(new(2027, 3, 1), "太远"), new(new(2026, 12, 30), "限售解禁"), new(new(2026, 12, 20), "过去了")]));
        Assert.Equal("限售解禁", Assert.Single(c.Upcoming).Text);
        Assert.Contains(c.Plan, p => p == "三天内有事：12-30 限售解禁");
    }

    [Fact]
    public void 资金_近2日和近10日()
    {
        var ten = Enumerable.Range(0, 10).Select(i => (new DateOnly(2026, 12, 25).AddDays(-i), i < 2 ? 17_655_000d : -10_000_000d)).ToList();
        var c = Card(In(PremarketRole.Holding, money: ten));
        Assert.Equal([new("近2日", 35_310_000), new("近10日", -44_690_000)], c.Money);
        Assert.Equal(new DateOnly(2026, 12, 25), c.MoneyDay);
        Assert.Equal("当天", Assert.Single(Card(In(PremarketRole.Holding, money: ten.Take(1).ToList())).Money).Label);
        Assert.Empty(Card(In(PremarketRole.Holding)).Money);
    }

    [Fact]
    public void 排序_有事的在前_同样轻重持仓在底仓前()
    {
        var cards = new[]
        {
            Card(In(PremarketRole.Core, code: "000001")),
            Card(In(PremarketRole.Holding, code: "000002")),
            Card(In(PremarketRole.Core, [Ann("股东减持预披露公告", "2026-12-28")], code: "000003")),
            Card(In(PremarketRole.Holding, note: Stopped, code: "000004")),
            Card(In(PremarketRole.Holding, upcoming: [new(new(2027, 1, 3), "解禁")], code: "000005")),
        };
        Assert.Equal(["000004", "000003", "000005", "000002", "000001"], PremarketPlanComposer.Order(cards).Select(c => c.Code));
    }

    [Theory]
    [InlineData(true, true, MarketGate.Open)]
    [InlineData(true, false, MarketGate.Half)]
    [InlineData(null, null, MarketGate.Closed)]
    public void 总开关(bool? a, bool? b, MarketGate g) => Assert.Equal(g, PremarketPlanComposer.GateOf(a, b));
}
