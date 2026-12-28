using System.Globalization;
using Microsoft.Data.Sqlite;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;

namespace StockPlatform.Data.Sqlite;

/// <summary>
/// 【盘前策略】页要的零散读取（2026-12-28）：日程、主力资金、除权记录、交易日、各表抓到什么时候。
/// **只读** current.sqlite。公告和外盘走各自的仓储。
///
/// 某张表还没建（对应任务没跑过）时返回空，不抛——调用方据此显示"没抓到"。
/// </summary>
public sealed class SqlitePremarketSource(string dbFilePath)
{
    private const string DayFormat = "yyyy-MM-dd";

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={dbFilePath};Mode=ReadOnly");
        conn.Open();
        return conn;
    }

    /// <summary>[from, to] 之间的日程：财报预约、限售解禁、分红登记和除权。</summary>
    public IReadOnlyList<UpcomingEvent> ReadUpcoming(string code, DateOnly from, DateOnly to)
    {
        var list = new List<UpcomingEvent>();
        using var conn = Open();

        // 预约日改过的以最后一次改的为准；已经披露的不再列
        Read(conn, "EarningsScheduleMerged", """
            SELECT report_period, COALESCE(NULLIF(change3,''), NULLIF(change2,''), NULLIF(change1,''), appoint_date) AS d
            FROM EarningsScheduleMerged
            WHERE code = $c AND COALESCE(actual_date,'') = '' AND d BETWEEN $f AND $t;
            """, code, from, to,
            r => list.Add(new(Day(r, 1), $"预约披露 {PeriodName(Day(r, 0))}")));

        Read(conn, "ShareLift", """
            SELECT free_date, SUM(lift_shares), SUM(lift_market_cap), SUM(free_ratio), SUM(total_ratio)
            FROM ShareLift WHERE code = $c AND free_date BETWEEN $f AND $t GROUP BY free_date;
            """, code, from, to, r =>
            {
                var bits = new List<string>();
                if (Num(r, 1) is > 0 and var sh) bits.Add($"{Fmt(sh)}股");
                if (Num(r, 2) is > 0 and var cap) bits.Add($"{Fmt(cap)}元");
                if (Num(r, 3) is > 0 and var ratio) bits.Add($"占流通 {ratio:0.##}%");
                list.Add(new(Day(r, 0), "限售解禁 " + string.Join("，", bits)));
            });

        Read(conn, "Dividend", """
            SELECT record_date, ex_date, dividend_yuan, bonus_shares, transfer_shares FROM Dividend
            WHERE code = $c AND (record_date BETWEEN $f AND $t OR ex_date BETWEEN $f AND $t);
            """, code, from, to, r =>
            {
                var plan = new List<string>();
                if (Num(r, 2) is > 0 and var d) plan.Add($"派{d:0.##}元");
                if (Num(r, 3) is > 0 and var b) plan.Add($"送{b:0.##}股");
                if (Num(r, 4) is > 0 and var z) plan.Add($"转{z:0.##}股");
                var text = plan.Count > 0 ? "10股" + string.Join("", plan) : "分红";
                if (!r.IsDBNull(0) && Day(r, 0) is var rec && rec >= from && rec <= to) list.Add(new(rec, $"股权登记日（{text}）"));
                if (!r.IsDBNull(1) && Day(r, 1) is var ex && ex >= from && ex <= to) list.Add(new(ex, $"除权除息（{text}），价位要跟着下调"));
            });
        return list.OrderBy(e => e.Date).ToList();
    }

    /// <summary>主力净流入（元），最近 <paramref name="days"/> 个有数据的交易日，从新到旧。</summary>
    public IReadOnlyList<(DateOnly Day, double Net)> ReadMainNet(string code, DateOnly until, int days = 10)
    {
        var list = new List<(DateOnly, double)>();
        using var conn = Open();
        if (!SqliteSchema.TableExists(conn, "NetInflowDetail")) return list;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT trade_date, main_net FROM NetInflowDetail
            WHERE code = $c AND trade_date <= $t AND main_net IS NOT NULL ORDER BY trade_date DESC LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$t", until.ToString(DayFormat, CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$n", days);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((Day(r, 0), r.GetDouble(1)));
        return list;
    }

    /// <summary>已经实施的除权除息，给价位对齐用。</summary>
    public IReadOnlyList<AdjustFactorCalculator.ExDividend> ReadExDividends(string code, DateOnly from, DateOnly to)
    {
        var list = new List<AdjustFactorCalculator.ExDividend>();
        using var conn = Open();
        Read(conn, "Dividend", """
            SELECT ex_date, COALESCE(bonus_shares,0) + COALESCE(transfer_shares,0), COALESCE(dividend_yuan,0)
            FROM Dividend WHERE code = $c AND ex_date BETWEEN $f AND $t;
            """, code, from, to,
            // 库里是"每 10 股"
            r => list.Add(new(Day(r, 0).ToDateTime(TimeOnly.MinValue), r.GetDouble(1) / 10, r.GetDouble(2) / 10)));
        return list;
    }

    /// <summary>[from, to] 之间的交易日，升序。</summary>
    public IReadOnlyList<DateOnly> ReadTradingDays(DateOnly from, DateOnly to)
    {
        var list = new List<DateOnly>();
        using var conn = Open();
        Read(conn, "TradingDay", "SELECT day FROM TradingDay WHERE day BETWEEN $f AND $t AND $c = $c ORDER BY day;",
            "", from, to, r => list.Add(Day(r, 0)));
        return list;
    }

    /// <summary>日程那几张表里，最久没更新的那张是什么时候抓的；有一张从没抓过就是 null。</summary>
    public DateTime? ReadScheduleFetchedAt()
    {
        using var conn = Open();
        DateTime? oldest = null;
        foreach (var table in new[] { "EarningsScheduleMerged", "ShareLift", "Dividend" })
        {
            if (!SqliteSchema.TableExists(conn, table)) return null;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT MAX(fetched_at) FROM {table};";
            if (cmd.ExecuteScalar() is not string s
                || !DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
            if (oldest is null || at < oldest) oldest = at;
        }
        return oldest;
    }

    private static void Read(SqliteConnection conn, string table, string sql, string code, DateOnly from, DateOnly to,
                             Action<SqliteDataReader> onRow)
    {
        if (!SqliteSchema.TableExists(conn, table)) return;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$f", from.ToString(DayFormat, CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$t", to.ToString(DayFormat, CultureInfo.InvariantCulture));
        using var r = cmd.ExecuteReader();
        while (r.Read()) onRow(r);
    }

    private static DateOnly Day(SqliteDataReader r, int i) =>
        DateOnly.ParseExact(r.GetString(i)[..10], DayFormat, CultureInfo.InvariantCulture);

    private static double? Num(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

    private static string PeriodName(DateOnly p) => p.Month switch
    {
        3 => $"{p.Year} 一季报", 6 => $"{p.Year} 中报", 9 => $"{p.Year} 三季报", _ => $"{p.Year} 年报",
    };

    private static string Fmt(double v) =>
        Math.Abs(v) >= 1e8 ? $"{v / 1e8:0.##}亿" : Math.Abs(v) >= 1e4 ? $"{v / 1e4:0.##}万" : $"{v:0.##}";
}
