using StockPlatform.Logic.Models;

namespace StockPlatform.Logic.Services;

/// <summary>
/// 把一只票的成交明细切成"轮"（2026-12-24 新增）：**持仓归零，这一轮就结束，之后再买是新的一轮。**
///
/// 为什么要切：原来的均价/首次买入日是拿**全部**买入笔算的，清仓后又买回来的票会把上一轮也算进成本。
/// 实例 300990：8月买1500股@72.65全卖光，12-23又买200股@68——成本算成72.10、首次买入日算成8月，
/// 晨检拿空仓期间的最高价当"买入后高点"，误报止损和时间止损。
///
/// 口径：
/// ① 同一天有买有卖，看**当天收盘后**剩多少股，归零才算清仓——成交记录只有日期没有时刻，
///    按笔的先后判断会把"先卖旧仓再买回"的做T误切成两轮。
/// ② 切不准就不切，整份当成一轮（即原来的算法）：有笔没填股数的老数据，或卖出累计超过买入的错数据。
/// </summary>
public static class TradeRounds
{
    /// <summary>按时间先后返回各轮的成交；价格 &lt;= 0 的笔忽略（跟各处汇总同口径）。没有有效成交时为空。</summary>
    public static IReadOnlyList<IReadOnlyList<TradeLot>> Split(IEnumerable<TradeLot> lots)
    {
        var valid = lots.Where(l => l.Price > 0).OrderBy(l => l.Date).ToList();
        if (valid.Count == 0) return [];
        if (valid.Any(l => l.Shares <= 0)) return [valid];

        var rounds = new List<IReadOnlyList<TradeLot>>();
        var current = new List<TradeLot>();
        int position = 0;
        foreach (var day in valid.GroupBy(l => l.Date.Date))
        {
            current.AddRange(day);
            position += day.Sum(l => l.Side == TradeSide.Buy ? l.Shares : -l.Shares);
            if (position < 0) return [valid];
            if (position > 0) continue;
            rounds.Add(current);
            current = new List<TradeLot>();
        }
        if (current.Count > 0) rounds.Add(current);
        return rounds;
    }
}
