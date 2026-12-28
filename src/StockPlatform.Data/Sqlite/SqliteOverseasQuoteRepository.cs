using System.Globalization;
using Microsoft.Data.Sqlite;
using StockPlatform.Logic.Abstractions;

namespace StockPlatform.Data.Sqlite;

/// <summary>外盘行情的本地存取（OverseasQuote 表，2026-12-28）。</summary>
public sealed class SqliteOverseasQuoteRepository(string dbFilePath) : IOverseasQuoteRepository
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

    private SqliteConnection Open(bool readOnly = false)
    {
        var conn = new SqliteConnection($"Data Source={dbFilePath}" + (readOnly ? ";Mode=ReadOnly" : ""));
        conn.Open();
        return conn;
    }

    public void EnsureSchema()
    {
        using var conn = Open();
        SqliteSchema.EnsureSchema(conn);
    }

    public void Upsert(IReadOnlyList<OverseasQuote> rows)
    {
        if (rows.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO OverseasQuote (symbol, trade_date, name, close, prev_close, change_pct, open, high, low,
                quote_time, is_final, fetched_at)
            VALUES ($s, $d, $n, $c, $p, $pct, $o, $h, $l, $q, $f, $at)
            ON CONFLICT(symbol, trade_date) DO UPDATE SET
                name = excluded.name, close = excluded.close, prev_close = excluded.prev_close,
                change_pct = excluded.change_pct, open = excluded.open, high = excluded.high, low = excluded.low,
                quote_time = excluded.quote_time, is_final = excluded.is_final, fetched_at = excluded.fetched_at;
            """;
        foreach (var r in rows)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$s", r.Symbol);
            cmd.Parameters.AddWithValue("$d", r.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$n", r.Name);
            cmd.Parameters.AddWithValue("$c", r.Close);
            cmd.Parameters.AddWithValue("$p", r.PrevClose);
            cmd.Parameters.AddWithValue("$pct", r.ChangePct);
            cmd.Parameters.AddWithValue("$o", (object?)r.Open ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$h", (object?)r.High ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$l", (object?)r.Low ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$q", r.QuoteTime.ToString(TimeFormat, CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$f", r.IsFinal ? 1 : 0);
            cmd.Parameters.AddWithValue("$at", r.FetchedAt.ToString(TimeFormat, CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<OverseasQuote> ReadLatest()
    {
        var rows = new List<OverseasQuote>();
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "OverseasQuote")) return rows;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT symbol, name, trade_date, close, prev_close, change_pct, open, high, low, quote_time, is_final, fetched_at
            FROM OverseasQuote q
            WHERE trade_date = (SELECT MAX(trade_date) FROM OverseasQuote WHERE symbol = q.symbol);
            """;
        using var r = cmd.ExecuteReader();
        double? D(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
        while (r.Read())
            rows.Add(new OverseasQuote(r.GetString(0), r.GetString(1),
                DateOnly.ParseExact(r.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                r.GetDouble(3), r.GetDouble(4), r.GetDouble(5), D(6), D(7), D(8), Time(r.GetString(9)),
                r.GetInt64(10) != 0, Time(r.GetString(11))));
        return rows;
    }

    private static DateTime Time(string s) => DateTime.ParseExact(s, TimeFormat, CultureInfo.InvariantCulture);
}
