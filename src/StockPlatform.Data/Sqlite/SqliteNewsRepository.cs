using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;

namespace StockPlatform.Data.Sqlite;

/// <summary>快讯和国际政策摘要的本地存取（NewsFlash、NewsDigest*，2026-12-28）。读的方法在表还没建时返回空。</summary>
public sealed partial class SqliteNewsRepository(string dbFilePath) : INewsFlashRepository, INewsDigestRepository
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
    private const string FlashColumns =
        "id, source, publish_time, title, summary, url, stock_list, title_color, real_sort, share_count, comment_count, images";
    /// <summary>成员比这还多的板块（融资融券、专精特新）对上了也没意义。</summary>
    internal const int MaxBoardMembers = 600;

    // 按交易状态、规模分的板块，跟新闻没关系
    [GeneratedRegex("解禁|定增|增发|破发|破净|百元股|[大中小微]盘|减持|增持|基金|重仓|QFII|社保|证金|昨日|融资|股通|预盈|预亏|预增|预减|指数|次新|综$|标准普尔|MSCI|富时|ST股")]
    private static partial Regex StyleBoard();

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

    // ─────────────────── 快讯 ───────────────────

    public int Save(IReadOnlyList<NewsFlash> rows, DateTime firstSeen)
    {
        if (rows.Count == 0) return 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            INSERT INTO NewsFlash ({FlashColumns}, first_seen)
            VALUES ($id, $src, $t, $title, $sum, $url, $stocks, $color, $sort, $share, $comment, $img, $seen)
            ON CONFLICT(id) DO NOTHING;
            """;
        int added = 0;
        foreach (var f in rows)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", f.Id);
            cmd.Parameters.AddWithValue("$src", f.Source);
            cmd.Parameters.AddWithValue("$t", S(f.PublishTime));
            cmd.Parameters.AddWithValue("$title", f.Title);
            cmd.Parameters.AddWithValue("$sum", f.Summary);
            cmd.Parameters.AddWithValue("$url", (object?)f.Url ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$stocks", f.StockList);
            cmd.Parameters.AddWithValue("$color", (object?)f.TitleColor ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sort", (object?)f.RealSort ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$share", (object?)f.ShareCount ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$comment", (object?)f.CommentCount ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$img", f.Images);
            cmd.Parameters.AddWithValue("$seen", S(firstSeen));
            added += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return added;
    }

    public DateTime? LatestPublishTime(string source)
    {
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "NewsFlash")) return null;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MAX(publish_time) FROM NewsFlash WHERE source = $s;";
        cmd.Parameters.AddWithValue("$s", source);
        return cmd.ExecuteScalar() is string s ? T(s) : null;
    }

    public (IReadOnlyList<NewsFlash> Rows, DateTime? SeenTo) ReadFlashes(DateTime from, DateTime? seenAfter)
    {
        var rows = new List<NewsFlash>();
        DateTime? seenTo = null;
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "NewsFlash")) return (rows, null);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {FlashColumns}, first_seen FROM NewsFlash
            WHERE publish_time >= CASE source WHEN 'gov' THEN $day ELSE $from END
              AND ($seen IS NULL OR first_seen > $seen)
            ORDER BY publish_time, id;
            """;
        cmd.Parameters.AddWithValue("$from", S(from));
        cmd.Parameters.AddWithValue("$day", S(from.Date));
        cmd.Parameters.AddWithValue("$seen", seenAfter is { } a ? S(a) : DBNull.Value);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(Flash(r));
            var seen = T(r.GetString(12));
            if (seenTo is null || seen > seenTo) seenTo = seen;
        }
        return (rows, seenTo);
    }

    public IReadOnlyList<NewsFlash> ReadFlashes(IReadOnlyCollection<string> ids)
    {
        var rows = new List<NewsFlash>();
        if (ids.Count == 0) return rows;
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "NewsFlash")) return rows;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {FlashColumns} FROM NewsFlash WHERE id IN ({In(cmd, ids)});";
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add(Flash(r));
        return rows;
    }

    private static NewsFlash Flash(SqliteDataReader r)
    {
        string Str(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
        int? Int(int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
        return new NewsFlash(r.GetString(0), r.GetString(1), T(r.GetString(2)), r.GetString(3), r.GetString(4),
            r.IsDBNull(5) ? null : r.GetString(5), Str(6), Int(7), r.IsDBNull(8) ? null : r.GetString(8), Int(9), Int(10), Str(11));
    }

    // ─────────────────── 摘要 ───────────────────

    public void Save(NewsDigest d)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO NewsDigest (run_at, window_from, seen_to, error, consumed, ai, model, input_count, input_tokens, output_tokens, cost_usd)
            VALUES ($run, $from, $seen, $err, $used, $ai, $model, $n, $in, $out, $cost) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$run", S(d.RunAt));
        cmd.Parameters.AddWithValue("$from", S(d.WindowFrom));
        cmd.Parameters.AddWithValue("$seen", S(d.SeenTo));
        cmd.Parameters.AddWithValue("$err", (object?)d.Error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$used", d.Consumed ? 1 : 0);
        cmd.Parameters.AddWithValue("$ai", d.Ai);
        cmd.Parameters.AddWithValue("$model", d.Model);
        cmd.Parameters.AddWithValue("$n", d.InputCount);
        cmd.Parameters.AddWithValue("$in", d.InputTokens);
        cmd.Parameters.AddWithValue("$out", d.OutputTokens);
        cmd.Parameters.AddWithValue("$cost", (object?)d.CostUsd ?? DBNull.Value);
        long id = (long)cmd.ExecuteScalar()!;

        for (int seq = 0; seq < d.Items.Count; seq++)
        {
            var item = d.Items[seq];
            using var ci = conn.CreateCommand();
            ci.Transaction = tx;
            ci.CommandText = """
                INSERT INTO NewsDigestItem (digest_id, seq, nature, fact, boards, is_title) VALUES ($d, $s, $n, $f, $b, $t);
                """;
            ci.Parameters.AddWithValue("$d", id);
            ci.Parameters.AddWithValue("$s", seq);
            ci.Parameters.AddWithValue("$n", item.Nature.ToString());
            ci.Parameters.AddWithValue("$f", item.Fact);
            ci.Parameters.AddWithValue("$b", string.Join(",", item.Boards));
            ci.Parameters.AddWithValue("$t", item.IsTitle ? 1 : 0);
            ci.ExecuteNonQuery();
            for (int ord = 0; ord < item.FlashIds.Count; ord++)
            {
                using var cs = conn.CreateCommand();
                cs.Transaction = tx;
                cs.CommandText = "INSERT INTO NewsDigestSource (digest_id, seq, ord, flash_id) VALUES ($d, $s, $o, $f);";
                cs.Parameters.AddWithValue("$d", id);
                cs.Parameters.AddWithValue("$s", seq);
                cs.Parameters.AddWithValue("$o", ord);
                cs.Parameters.AddWithValue("$f", item.FlashIds[ord]);
                cs.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    public NewsDigest? ReadLatestOk() => ReadOne("WHERE error IS NULL");
    public NewsDigest? ReadLatest() => ReadOne("");

    private NewsDigest? ReadOne(string where)
    {
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "NewsDigest")) return null;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, run_at, window_from, seen_to, error, consumed, ai, model, input_count, input_tokens, output_tokens, cost_usd
            FROM NewsDigest {where} ORDER BY id DESC LIMIT 1;
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;

        long id = r.GetInt64(0);
        var sources = new Dictionary<int, List<string>>();
        using (var cs = conn.CreateCommand())
        {
            cs.CommandText = "SELECT seq, flash_id FROM NewsDigestSource WHERE digest_id = $d ORDER BY seq, ord;";
            cs.Parameters.AddWithValue("$d", id);
            using var rs = cs.ExecuteReader();
            while (rs.Read())
            {
                if (!sources.TryGetValue(rs.GetInt32(0), out var list)) sources[rs.GetInt32(0)] = list = [];
                list.Add(rs.GetString(1));
            }
        }
        var items = new List<NewsDigestItem>();
        using (var ci = conn.CreateCommand())
        {
            ci.CommandText = "SELECT seq, nature, fact, boards, is_title FROM NewsDigestItem WHERE digest_id = $d ORDER BY seq;";
            ci.Parameters.AddWithValue("$d", id);
            using var ri = ci.ExecuteReader();
            while (ri.Read())
                items.Add(new NewsDigestItem(Enum.Parse<NewsNature>(ri.GetString(1)), ri.GetString(2),
                    ri.IsDBNull(3) ? [] : ri.GetString(3).Split(',', StringSplitOptions.RemoveEmptyEntries),
                    sources.GetValueOrDefault(ri.GetInt32(0)) ?? [], ri.GetInt32(4) != 0));
        }
        return new NewsDigest(T(r.GetString(1)), T(r.GetString(2)), T(r.GetString(3)), r.IsDBNull(4) ? null : r.GetString(4),
            r.GetInt32(5) != 0, r.GetString(6), r.GetString(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10),
            r.IsDBNull(11) ? null : r.GetDouble(11), items);
    }

    public int CountConsumed(DateOnly day)
    {
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "NewsDigest")) return 0;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM NewsDigest WHERE consumed = 1 AND run_at >= $a AND run_at < $b;";
        cmd.Parameters.AddWithValue("$a", S(day.ToDateTime(TimeOnly.MinValue)));
        cmd.Parameters.AddWithValue("$b", S(day.AddDays(1).ToDateTime(TimeOnly.MinValue)));
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReadBoards(IReadOnlyCollection<string> codes)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var conn = Open(readOnly: true);
        if (codes.Count > 0 && SqliteSchema.TableExists(conn, "BoardMember") && SqliteSchema.TableExists(conn, "Board"))
        {
            using var cmd = conn.CreateCommand();
            // board_type 2＝地域
            cmd.CommandText = $"""
                SELECT m.stock_code, b.name FROM BoardMember m JOIN Board b ON b.board_code = m.board_code
                WHERE m.stock_code IN ({In(cmd, codes)}) AND b.board_type <> 2 AND IFNULL(b.member_count, 0) <= {MaxBoardMembers}
                ORDER BY m.stock_code, b.board_code;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(1) || StyleBoard().IsMatch(r.GetString(1))) continue;
                if (!result.TryGetValue(r.GetString(0), out var list)) result[r.GetString(0)] = list = [];
                list.Add(r.GetString(1));
            }
        }
        return result.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value);
    }

    private static string In(SqliteCommand cmd, IReadOnlyCollection<string> values)
    {
        var names = values.Select((_, i) => "$v" + i).ToList();
        int n = 0;
        foreach (var v in values) cmd.Parameters.AddWithValue(names[n++], v);
        return string.Join(",", names);
    }

    private static string S(DateTime t) => t.ToString(TimeFormat, CultureInfo.InvariantCulture);
    private static DateTime T(string s) => DateTime.ParseExact(s, TimeFormat, CultureInfo.InvariantCulture);
}
