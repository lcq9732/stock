using System.Globalization;
using Microsoft.Data.Sqlite;
using StockPlatform.Logic.Abstractions;

namespace StockPlatform.Data.Sqlite;

/// <summary>个股公告的本地存取（Announcement / AnnouncementFetchState，2026-12-28）。</summary>
public sealed class SqliteStockAnnouncementRepository(string dbFilePath) : IStockAnnouncementRepository
{
    private const string DayFormat = "yyyy-MM-dd";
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

    public int Save(StockAnnouncementBatch batch, DateTime seenAt)
    {
        var at = seenAt.ToString(TimeFormat, CultureInfo.InvariantCulture);
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        long before = Count(conn, tx);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // first_seen / is_backfill 故意不在 DO UPDATE 里：它们说的是"第一次看到"，重抓改了就没意义了
            cmd.CommandText = """
                INSERT INTO Announcement (announcement_id, code, name, publish_time, title, url, org_id,
                    adjunct_type, adjunct_size_kb, type_codes, column_codes, page_column,
                    first_seen, is_backfill, fetched_at)
                VALUES ($id, $code, $name, $time, $title, $url, $org, $atype, $asize, $types, $cols, $page, $at, $bf, $at)
                ON CONFLICT(announcement_id, code) DO UPDATE SET
                    name = excluded.name, publish_time = excluded.publish_time, title = excluded.title,
                    url = excluded.url, org_id = excluded.org_id, adjunct_type = excluded.adjunct_type,
                    adjunct_size_kb = excluded.adjunct_size_kb, type_codes = excluded.type_codes,
                    column_codes = excluded.column_codes, page_column = excluded.page_column,
                    fetched_at = excluded.fetched_at;
                """;
            var names = new[] { "$id", "$code", "$name", "$time", "$title", "$url", "$org", "$atype", "$asize", "$types", "$cols", "$page" };
            var ps = names.Select(n => cmd.Parameters.Add(n, n == "$asize" ? SqliteType.Real : SqliteType.Text)).ToArray();
            cmd.Parameters.AddWithValue("$at", at);
            cmd.Parameters.AddWithValue("$bf", batch.IsBackfill ? 1 : 0);
            foreach (var r in batch.Rows)
            {
                object?[] values = [r.Id, r.Code, r.Name, r.PublishTime.ToString(TimeFormat, CultureInfo.InvariantCulture),
                    r.Title, r.Url, r.OrgId, r.AdjunctType, r.AdjunctSizeKb, r.TypeCodes, r.ColumnCodes, r.PageColumn];
                for (int i = 0; i < ps.Length; i++) ps[i].Value = values[i] ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }
        int added = (int)(Count(conn, tx) - before);

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // covered_from 只往前推不往后退：这轮只看了 7 天，不等于以前补的 90 天没了
            // 只查了减持的那批只记减持水位，不碰 last_ok_at——否则全部公告没抓到时页面会以为抓到了
            cmd.CommandText = batch.ReductionOnly ? """
                UPDATE AnnouncementFetchState SET reduction_from = MIN(COALESCE(reduction_from, $f), $f) WHERE code = $c;
                """ : """
                INSERT INTO AnnouncementFetchState (code, covered_from, last_ok_at) VALUES ($c, $f, $at)
                ON CONFLICT(code) DO UPDATE SET
                    covered_from = MIN(covered_from, excluded.covered_from), last_ok_at = excluded.last_ok_at;
                """;
            var pc = cmd.Parameters.Add("$c", SqliteType.Text);
            cmd.Parameters.AddWithValue("$f", batch.From.ToString(DayFormat, CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$at", at);
            foreach (var code in batch.Codes) { pc.Value = code; cmd.ExecuteNonQuery(); }
        }
        tx.Commit();
        return added;
    }

    private static long Count(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM Announcement;";
        return (long)cmd.ExecuteScalar()!;
    }

    public Dictionary<string, AnnouncementFetchState> GetStates()
    {
        var result = new Dictionary<string, AnnouncementFetchState>(StringComparer.Ordinal);
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "AnnouncementFetchState")) return result;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SqliteSchema.ColumnExists(conn, "AnnouncementFetchState", "reduction_from")
            ? "SELECT code, covered_from, last_ok_at, reduction_from FROM AnnouncementFetchState;"
            : "SELECT code, covered_from, last_ok_at, NULL FROM AnnouncementFetchState;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result[r.GetString(0)] = new AnnouncementFetchState(r.GetString(0),
                DateOnly.ParseExact(r.GetString(1), DayFormat, CultureInfo.InvariantCulture), Time(r.GetString(2)),
                r.IsDBNull(3) ? null : DateOnly.ParseExact(r.GetString(3), DayFormat, CultureInfo.InvariantCulture));
        return result;
    }

    public IReadOnlyList<StoredAnnouncement> Read(string code, DateOnly since)
    {
        var rows = new List<StoredAnnouncement>();
        using var conn = Open(readOnly: true);
        if (!SqliteSchema.TableExists(conn, "Announcement")) return rows;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT announcement_id, code, publish_time, title, url, first_seen, is_backfill
            FROM Announcement WHERE code = $c AND publish_time >= $s
            ORDER BY publish_time DESC, announcement_id DESC;
            """;
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$s", since.ToString(DayFormat, CultureInfo.InvariantCulture));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new StoredAnnouncement(r.GetString(0), r.GetString(1), Time(r.GetString(2)), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), Time(r.GetString(5)), r.GetInt64(6) != 0));
        return rows;
    }

    private static DateTime Time(string s) => DateTime.ParseExact(s, TimeFormat, CultureInfo.InvariantCulture);
}
