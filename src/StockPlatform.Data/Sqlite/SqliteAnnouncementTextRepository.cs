using System.Globalization;
using Microsoft.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;

namespace StockPlatform.Data.Sqlite;

/// <summary>公告原文和抠出来的日期（AnnouncementText / AnnouncementEvent，2026-12-28）。表由公告仓储的 EnsureSchema 建。</summary>
public sealed class SqliteAnnouncementTextRepository(string dbFilePath) : IAnnouncementTextRepository
{
    private const string DayFormat = "yyyy-MM-dd";

    private SqliteConnection Open(bool readOnly)
    {
        var conn = new SqliteConnection($"Data Source={dbFilePath}" + (readOnly ? ";Mode=ReadOnly" : ""));
        conn.Open();
        return conn;
    }

    public IReadOnlyList<AnnouncementTextTodo> GetTodos(IReadOnlyCollection<string> codes, DateOnly today)
    {
        var wanted = codes.ToHashSet(StringComparer.Ordinal);
        var list = new List<AnnouncementTextTodo>();
        using var conn = Open(readOnly: true);
        using var cmd = conn.CreateCommand();
        // 标题在这里只粗筛，算不算由 KindOf 说了算，免得两处规则对不上
        cmd.CommandText = """
            SELECT a.announcement_id, a.code, a.publish_time, a.title, a.url, t.content
            FROM Announcement a
            LEFT JOIN AnnouncementText t ON t.announcement_id = a.announcement_id AND t.code = a.code
            WHERE a.publish_time >= $s AND (a.title LIKE '%减持%' OR a.title LIKE '%股东%会%')
              AND (t.announcement_id IS NULL OR (t.extract_ver < $v AND t.content <> ''))
            ORDER BY a.publish_time DESC, a.announcement_id;
            """;
        cmd.Parameters.AddWithValue("$s", Text(today.AddDays(-AnnouncementSchedule.ReductionLookbackDays)));
        cmd.Parameters.AddWithValue("$v", AnnouncementDateExtractor.Version);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var (code, title, publish) = (r.GetString(1), r.GetString(3), Day(r.GetString(2)));
            if (wanted.Contains(code) && AnnouncementDateExtractor.KindOf(title) is { } kind
                && AnnouncementSchedule.StillMatters(kind, publish, today))
                list.Add(new(r.GetString(0), code, kind, publish, title,
                             r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return list;
    }

    public void Save(AnnouncementText item, DateTime at)
    {
        using var conn = Open(readOnly: false);
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // 本地重抠时原文没变，fetched_at 也不该变
            cmd.CommandText = """
                INSERT INTO AnnouncementText (announcement_id, code, kind, content, extract_ver, fetched_at)
                VALUES ($id, $c, $k, $t, $v, $at)
                ON CONFLICT(announcement_id, code) DO UPDATE SET
                    fetched_at = CASE WHEN content = excluded.content THEN fetched_at ELSE excluded.fetched_at END,
                    kind = excluded.kind, content = excluded.content, extract_ver = excluded.extract_ver;
                DELETE FROM AnnouncementEvent WHERE announcement_id = $id AND code = $c;
                """;
            cmd.Parameters.AddWithValue("$id", item.AnnouncementId);
            cmd.Parameters.AddWithValue("$c", item.Code);
            cmd.Parameters.AddWithValue("$k", item.Kind.ToString());
            cmd.Parameters.AddWithValue("$t", item.Text);
            cmd.Parameters.AddWithValue("$v", item.ExtractVersion);
            cmd.Parameters.AddWithValue("$at", at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
        for (int i = 0; i < item.Dates.Count; i++)
        {
            var d = item.Dates[i];
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO AnnouncementEvent
                    (announcement_id, code, seq, start_date, end_date, record_date, max_pct, is_estimated)
                VALUES ($id, $c, $i, $s, $e, $r, $p, $x);
                """;
            cmd.Parameters.AddWithValue("$id", item.AnnouncementId);
            cmd.Parameters.AddWithValue("$c", item.Code);
            cmd.Parameters.AddWithValue("$i", i);
            cmd.Parameters.AddWithValue("$s", Text(d.Start));
            cmd.Parameters.AddWithValue("$e", Text(d.End));
            cmd.Parameters.AddWithValue("$r", d.RecordDate is { } rec ? Text(rec) : DBNull.Value);
            cmd.Parameters.AddWithValue("$p", d.MaxPct is { } p ? p : DBNull.Value);
            cmd.Parameters.AddWithValue("$x", d.IsEstimated ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<DatedAnnouncement> ReadDated(string code, DateOnly since)
    {
        var rows = new List<(string Id, DateOnly Day, string Title, string? Url, List<AnnouncementDates>? Dates)>();
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "Announcement")) return [];
        bool hasText = SqliteSchema.TableExists(conn, "AnnouncementText");   // 抓取程序还没升级时没有
        using var cmd = conn.CreateCommand();
        cmd.CommandText = hasText ? """
            SELECT a.announcement_id, a.publish_time, a.title, a.url, t.announcement_id,
                   e.start_date, e.end_date, e.record_date, e.max_pct, e.is_estimated
            FROM Announcement a
            LEFT JOIN AnnouncementText t ON t.announcement_id = a.announcement_id AND t.code = a.code
            LEFT JOIN AnnouncementEvent e ON e.announcement_id = a.announcement_id AND e.code = a.code
            WHERE a.code = $c AND a.publish_time >= $s
            ORDER BY a.publish_time DESC, a.announcement_id DESC, e.seq;
            """ : """
            SELECT announcement_id, publish_time, title, url, NULL, NULL, NULL, NULL, NULL, NULL
            FROM Announcement WHERE code = $c AND publish_time >= $s
            ORDER BY publish_time DESC, announcement_id DESC;
            """;
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$s", Text(since));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            if (rows.Count == 0 || rows[^1].Id != id)
                rows.Add((id, Day(r.GetString(1)), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : []));
            if (!r.IsDBNull(5))
                rows[^1].Dates!.Add(new(Day(r.GetString(5)), Day(r.GetString(6)), r.IsDBNull(7) ? null : Day(r.GetString(7)),
                                        r.IsDBNull(8) ? null : r.GetDouble(8), r.GetInt64(9) != 0));
        }
        return rows.Select(x => new DatedAnnouncement(x.Id, x.Day, x.Title, x.Url, x.Dates)).ToList();
    }

    private static string Text(DateOnly d) => d.ToString(DayFormat, CultureInfo.InvariantCulture);
    private static DateOnly Day(string s) => DateOnly.ParseExact(s[..10], DayFormat, CultureInfo.InvariantCulture);
}
