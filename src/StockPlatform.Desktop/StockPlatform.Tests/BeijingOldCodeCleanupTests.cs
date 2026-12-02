using Microsoft.Data.Sqlite;
using StockPlatform.Data.Sqlite;
using Xunit;

namespace StockPlatform.Tests;

/// <summary>
/// 清掉名册里的北交所老代码（2026-12-02，见 <see cref="SqliteDataMigrations.BeijingOldCodeCleanup"/>）——真 SQLite。
///
/// 新浪 hs_a 在 11-11、11-25 回过异常名单，夹着 244 个 43/83/87 老代码，被当新股写进 StockMeta，
/// 把【分档资金流快照】的核对尺子撑歪了三周。只删 **43/83/87 开头 + 在市个股 + 一根K线都没有** 的，
/// 连同它们在 FinancialReport / FinancialFetchState / DividendFetchState 里的行。
/// （不能用"能对上 920 + 后三位"当判据：生产库 244 只只映射到 219 个 920 代码，混着新三板的别家公司。）
/// </summary>
public class BeijingOldCodeCleanupTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"bjold_{Guid.NewGuid():N}.sqlite");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(_dbPath)!, Path.GetFileNameWithoutExtension(_dbPath) + "*"))
            try { File.Delete(f); } catch { /* 临时文件 */ }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection($"Data Source={_dbPath}");
        c.Open();
        return c;
    }

    private void EnsureSchema()
    {
        using var c = Open();
        SqliteSchema.EnsureSchema(c);
    }

    private void Exec(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private List<string> Codes(string table)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT DISTINCT code FROM {table} ORDER BY code;";
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private long Rows()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT rows FROM DataMigration WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", SqliteDataMigrations.BeijingOldCodeCleanup);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>把新建的库退回"迁移上线之前"：去掉这条的记账，再灌一批数据。</summary>
    private void SeedLegacy()
    {
        EnsureSchema();
        Exec($"DELETE FROM DataMigration WHERE id = '{SqliteDataMigrations.BeijingOldCodeCleanup}';");
        Exec("""
            INSERT INTO StockMeta (code, name, type) VALUES
                ('830779', '武汉蓝电', 'stock'),    -- 北交所老代码，没有K线 → 删
                ('920779', '武汉蓝电', 'stock'),
                ('873152', '某新三板', 'stock'),    -- 新三板（920152 是别家的前身），没有K线 → 也删
                ('920152', '某北交所', 'stock'),
                ('430090', '有K线的', 'stock'),     -- 有K线 → 不是这次混进来的死代码，不动
                ('835305', '已退市的', 'delisted'), -- 不是在市个股 → 不动
                ('600000', '浦发银行', 'stock');
            INSERT INTO Bar (code, granularity, period_start, open, high, low, close, volume)
            VALUES ('430090', 'day_raw', '2024-01-02 00:00:00', 1, 1, 1, 1, 100),
                   ('920779', 'day_raw', '2026-12-01 00:00:00', 1, 1, 1, 1, 100);
            INSERT INTO FinancialReport (code, report_date, metric_key, value) VALUES
                ('830779', '2025-06-30', 'revenue', 1), ('830779', '2024-12-31', 'revenue', 2),
                ('920779', '2025-06-30', 'revenue', 1),
                ('430090', '2025-06-30', 'revenue', 3);
            INSERT INTO FinancialFetchState (code, keys_version) VALUES ('830779', 1), ('920779', 1);
            INSERT INTO DividendFetchState (code, dividend_rows) VALUES
                ('830779', 0), ('873152', 0), ('430090', 0), ('835305', 0), ('920779', 3);
            """);
    }

    [Fact]
    public void 只删没有K线的在市老号段_连带三张表_再启动不重做()
    {
        SeedLegacy();

        EnsureSchema();

        Assert.Equal(["430090", "600000", "835305", "920152", "920779"], Codes("StockMeta"));
        Assert.Equal(["430090", "920779"], Codes("FinancialReport"));
        Assert.Equal(["920779"], Codes("FinancialFetchState"));
        Assert.Equal(["430090", "835305", "920779"], Codes("DividendFetchState"));
        // StockMeta 2 + FinancialReport 2 + FinancialFetchState 1 + DividendFetchState 2
        Assert.Equal(7, Rows());

        // 记过账就不再跑：之后再混进来的老代码不会被这条迁移动（那归名单源的白名单挡）
        Exec("INSERT INTO StockMeta (code, name, type) VALUES ('830779', '武汉蓝电', 'stock');");
        EnsureSchema();
        Assert.Contains("830779", Codes("StockMeta"));
        Assert.Equal(7, Rows());
    }

    [Fact]
    public void 新库没有老代码_记零行完成()
    {
        EnsureSchema();
        Assert.Equal(0, Rows());
    }
}
