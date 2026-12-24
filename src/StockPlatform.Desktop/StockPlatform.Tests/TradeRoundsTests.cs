using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;
using Xunit;

namespace StockPlatform.Tests;

/// <summary>清仓后又买回的票，成本和首次买入日只算最近一轮（2026-12-24，起因是 300990 晨检误报）。</summary>
public class TradeRoundsTests
{
    private static TradeLot Buy(string date, double price, int shares) =>
        new() { Side = TradeSide.Buy, Date = DateTime.Parse(date), Price = price, Shares = shares };

    private static TradeLot Sell(string date, double price, int shares) =>
        new() { Side = TradeSide.Sell, Date = DateTime.Parse(date), Price = price, Shares = shares };

    private static int[] Sizes(params TradeLot[] lots) => TradeRounds.Split(lots).Select(r => r.Count).ToArray();

    [Fact]
    public void 没有成交时没有轮次() => Assert.Empty(TradeRounds.Split([]));

    [Fact]
    public void 部分卖出和加仓仍是同一轮() =>
        Assert.Equal(new[] { 4 }, Sizes(Buy("2026-01-05", 10, 1000), Sell("2026-01-08", 11, 500), Buy("2026-01-12", 9, 500), Sell("2026-01-15", 12, 300)));

    [Fact]
    public void 清仓后买回是新一轮_来回几次就是几轮() =>
        Assert.Equal(new[] { 2, 3, 1 }, Sizes(
            Buy("2026-01-05", 10, 1000), Sell("2026-01-08", 11, 1000),
            Buy("2026-02-05", 10, 600), Buy("2026-02-06", 9, 400), Sell("2026-02-09", 11, 1000),
            Buy("2026-03-05", 10, 200)));

    [Fact]
    public void 已全部清仓时最后一轮就是最近那次() =>
        Assert.Equal(new[] { 2, 2 }, Sizes(Buy("2026-01-05", 10, 100), Sell("2026-01-08", 11, 100), Buy("2026-02-05", 10, 100), Sell("2026-02-08", 11, 100)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 当天卖光旧仓又买回是做T_不切(bool sellFirst)
    {
        var sell = Sell("2026-01-08", 11, 1000);
        var buy = Buy("2026-01-08", 10.5, 1000);
        Assert.Equal(new[] { 3 }, sellFirst ? Sizes(Buy("2026-01-05", 10, 1000), sell, buy) : Sizes(Buy("2026-01-05", 10, 1000), buy, sell));
    }

    [Fact]
    public void 录入顺序乱了也按日期切() =>
        Assert.Equal(new[] { 2, 1 }, Sizes(Buy("2026-02-05", 10, 200), Sell("2026-01-08", 11, 1000), Buy("2026-01-05", 10, 1000)));

    [Fact]
    public void 有笔没填股数就不切() =>
        Assert.Equal(new[] { 3 }, Sizes(Buy("2026-01-05", 10, 0), Sell("2026-01-08", 11, 0), Buy("2026-02-05", 10, 200)));

    [Fact]
    public void 卖出超过买入的错数据不切() =>
        Assert.Equal(new[] { 3 }, Sizes(Buy("2026-01-05", 10, 100), Sell("2026-01-08", 11, 200), Buy("2026-02-05", 10, 300)));

    private static WatchlistEntry Tongfei() => new()
    {
        Lots = [Buy("2026-08-11", 72.65, 1500), Sell("2026-08-19", 70, 1500), Buy("2026-12-23", 68, 200)],
    };

    [Fact]
    public void 同飞实例_成本和起点只看本轮()
    {
        var e = Tongfei();
        Assert.True(e.IsHoldingPosition);
        Assert.Equal(68, e.CurrentAvgBuyPrice!.Value, 6);
        Assert.Equal(new DateTime(2026, 12, 23), e.CurrentFirstBuyDate);
        Assert.Equal(200, e.RemainingShares);
        Assert.Null(e.CurrentRealizedPnl);
        Assert.Empty(e.CurrentSellLots);
        Assert.Equal(-3975, e.PriorRoundsPnl!.Value, 6);
    }

    [Fact]
    public void 兼容字段_持仓写本轮_已平仓写累计()
    {
        var e = Tongfei();
        e.SyncLegacyFromLots();
        Assert.Equal((new DateTime(2026, 12, 23), 68d, 200), (e.BuyDate, e.BuyPrice, e.Shares));
        Assert.Null(e.SellPrice);

        e.Lots.Add(Sell("2026-12-28", 75, 200));
        e.SyncLegacyFromLots();
        Assert.Equal(new DateTime(2026, 8, 11), e.BuyDate);
        Assert.Equal(1700, e.Shares);
        Assert.Equal(new DateTime(2026, 12, 28), e.SellDate);
    }

    /// <summary>切轮次只改变盈亏怎么分，不改变总数：各轮已实现 + 本轮按现价全卖 = 累计口径的总盈亏（含费）。</summary>
    [Fact]
    public void 各轮相加等于累计总盈亏()
    {
        var fees = new TradeFeeSettings();
        var lots = Tongfei().Lots;
        lots.Add(Sell("2026-12-28", 70, 100));   // 本轮也卖过一部分
        var rounds = TradeRounds.Split(lots);
        double split = TradeCostSummary.For(rounds[0], fees).RealizedNet!.Value
                       + TradeCostSummary.For(rounds[1], fees).TotalPnlIfLiquidated(67.52)!.Value;
        Assert.Equal(TradeCostSummary.For(lots, fees).TotalPnlIfLiquidated(67.52)!.Value, split, 6);
    }

    [Fact]
    public void 止亏价按本轮_只比买入价高出手续费()
    {
        var be = TradeCostSummary.For(Tongfei().CurrentRoundLots, new TradeFeeSettings()).BreakEvenPrice()!.Value;
        Assert.InRange(be, 68.0001, 68.5);
    }

    [Fact]
    public void 只有一轮时本轮口径和累计完全一致()
    {
        var e = new WatchlistEntry { Lots = [Buy("2026-01-05", 10, 1000), Buy("2026-01-07", 9, 500), Sell("2026-01-12", 11, 600)] };
        Assert.Equal(e.AvgBuyPrice, e.CurrentAvgBuyPrice);
        Assert.Equal(e.FirstBuyDate, e.CurrentFirstBuyDate);
        Assert.Equal(e.RealizedPnl!.Value, e.CurrentRealizedPnl!.Value, 9);
        Assert.Null(e.PriorRoundsPnl);
    }

    [Fact]
    public void 没填股数的老持仓也算得出成本价()
    {
        var e = new WatchlistEntry { Lots = [Buy("2026-01-05", 10, 0)] };
        Assert.True(e.IsHoldingPosition);
        Assert.Equal(10, e.CurrentAvgBuyPrice);
    }
}
