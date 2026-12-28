using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Data.Sqlite;
using StockPlatform.Data.Remote;
using StockPlatform.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;
using StockPlatform.Scheduling;
using StockPlatform.Scheduling.Tasks;
using StockPlatform.Tasks;
using Xunit;

namespace StockPlatform.Tests;

/// <summary>
/// 【自选公告】【外盘行情】（2026-12-28，见 doc/premarket-plan-design.md）。
/// 样本是 2026-12-28 抓的真实响应；存取全部打在临时 SQLite 上。
/// </summary>
public sealed class PremarketFetchTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"premarket_{Guid.NewGuid():N}.sqlite");
    private readonly SqliteStockAnnouncementRepository _repo;

    public PremarketFetchTests()
    {
        _repo = new SqliteStockAnnouncementRepository(_db);
        _repo.EnsureSchema();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _db, _db + "-wal", _db + "-shm" }) if (File.Exists(f)) File.Delete(f);
    }

    // ─────────────────── 巨潮 ───────────────────

    private static string Item(string id, string code, long time = 1798473600000) =>
        $$"""{"id": null, "secCode": "{{code}}", "secName": "中国巨石", "orgId": "gssh0600176", "announcementId": "{{id}}", "announcementTitle": "关于<em>2026</em>年度债券发行结果的公告", "announcementTime": {{time}}, "adjunctUrl": "finalpage/2026-12-29/{{id}}.PDF", "adjunctSize": 79, "adjunctType": "PDF", "columnId": "250401||251302", "pageColumn": "SHZB", "announcementType": "01010501||01010503"}""";

    private static string PageOf(int total, bool more, params string[] items) =>
        $$"""{"totalAnnouncement": {{total}}, "hasMore": {{(more ? "true" : "false")}}, "announcements": {{(items.Length == 0 ? "null" : "[" + string.Join(",", items) + "]")}}}""";

    private sealed class Replies(params string[] bodies) : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Sent.Add(r.Content is null ? "" : WebUtility.UrlDecode(await r.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(bodies[Math.Min(Sent.Count, bodies.Length) - 1], Encoding.UTF8, "application/json") };
        }
    }

    private static CninfoStockAnnouncementProvider Cninfo(HttpMessageHandler h) =>
        new(new RateLimiter(1, TimeSpan.Zero), new HttpClient(h));

    private static readonly DateOnly D1 = new(2026, 12, 21), D2 = new(2026, 12, 31);

    [Fact]
    public async Task 巨潮_逐页取完_字段齐全_日期按北京时间()
    {
        var h = new Replies(PageOf(2, true, Item("1", "600176")), PageOf(2, false, Item("2", "300990")));
        var rows = await Cninfo(h).QueryAsync([("600176", "gssh0600176"), ("300990", "9900041512")], D1, D2);

        Assert.Equal(2, rows.Count);
        var a = rows[0];
        Assert.Equal(new DateTime(2026, 12, 29), a.PublishTime);
        Assert.Equal("关于2026年度债券发行结果的公告", a.Title);
        Assert.Equal("http://static.cninfo.com.cn/finalpage/2026-12-29/1.PDF", a.Url);
        Assert.Equal((79d, "PDF", "01010501||01010503"), (a.AdjunctSizeKb!.Value, a.AdjunctType, a.TypeCodes));
        Assert.Contains("stock=600176,gssh0600176;300990,9900041512", h.Sent[0]);
        Assert.Contains("seDate=2026-12-21~2026-12-31", h.Sent[0]);
        Assert.Contains("pageNum=2", h.Sent[1]);
    }

    /// <summary>实测带 60 只时巨潮静默返回全市场。冒出一只没要的票就必须整批作废。</summary>
    [Fact]
    public async Task 巨潮_返回了没要的票就报错()
    {
        var h = new Replies(PageOf(8688, true, Item("1", "600176"), Item("2", "000001")));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => Cninfo(h).QueryAsync([("600176", "x")], D1, D2));
        Assert.Contains("000001", ex.Message);
        Assert.Single(h.Sent);   // 第一页就停，不会把 289 页翻完
    }

    [Fact]
    public async Task 巨潮_少拿了就报错_没有公告是正常的()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Cninfo(new Replies(PageOf(3, false, Item("1", "600176")))).QueryAsync([("600176", "x")], D1, D2));
        Assert.Empty(await Cninfo(new Replies(PageOf(0, false))).QueryAsync([("600176", "x")], D1, D2));
    }

    [Fact]
    public async Task 巨潮_一次超过上限直接拒绝()
    {
        var h = new Replies(PageOf(0, false));
        var many = Enumerable.Range(0, 31).Select(i => ($"{600000 + i}", "x")).ToList();
        await Assert.ThrowsAsync<ArgumentException>(() => Cninfo(h).QueryAsync(many, D1, D2));
        Assert.Empty(h.Sent);
    }

    [Fact]
    public async Task 巨潮_机构号来自全市场名单()
    {
        var map = await Cninfo(new Replies("""{"stockList":[{"code":"300990","orgId":"9900041512"},{"code":"600519","orgId":"gssh0600519"}]}""")).GetOrgIdsAsync();
        Assert.Equal("9900041512", map["300990"]);
        Assert.Equal(2, map.Count);
    }

    // ─────────────────── 公告入库 ───────────────────

    private static StockAnnouncement Ann(string id, string code, string title = "公告", DateTime? at = null) =>
        new(id, code, "某票", at ?? new DateTime(2026, 12, 28), title, "http://static.cninfo.com.cn/a.PDF");

    [Fact]
    public void 重抓不改第一次看到的时刻_但标题会更新()
    {
        var t1 = new DateTime(2026, 12, 27, 20, 30, 0);
        Assert.Equal(1, _repo.Save(new(["300990"], new(2026, 12, 20), false, [Ann("1", "300990", "旧")]), t1));
        Assert.Equal(1, _repo.Save(new(["300990"], new(2026, 12, 21), true, [Ann("1", "300990", "新"), Ann("2", "300990")]), t1.AddHours(11)));

        var rows = _repo.Read("300990", new(2026, 12, 1)).ToDictionary(r => r.Id);
        Assert.Equal(t1, rows["1"].FirstSeen);
        Assert.False(rows["1"].IsBackfill);
        Assert.Equal("新", rows["1"].Title);
        Assert.Equal(t1.AddHours(11), rows["2"].FirstSeen);
        Assert.True(rows["2"].IsBackfill);

        var state = _repo.GetStates()["300990"];
        Assert.Equal(new DateOnly(2026, 12, 20), state.CoveredFrom);   // 不往后退
        Assert.Equal(t1.AddHours(11), state.LastOkAt);
    }

    [Fact]
    public void 没有公告的票也记下抓到过_读取按日期截()
    {
        _repo.Save(new(["600000", "300990"], new(2026, 12, 20), false,
            [Ann("1", "300990", at: new DateTime(2026, 11, 1)), Ann("2", "300990")]), DateTime.Now);
        Assert.True(_repo.GetStates().ContainsKey("600000"));
        Assert.Empty(_repo.Read("600000", new(2026, 1, 1)));
        Assert.Equal("2", Assert.Single(_repo.Read("300990", new(2026, 12, 1))).Id);
    }

    // ─────────────────── 【自选公告】任务 ───────────────────

    private sealed class FakeAnnouncements(Func<IReadOnlyList<string>, IReadOnlyList<StockAnnouncement>> rows, params string[] known)
        : IStockAnnouncementProvider
    {
        public event Action<string>? OnStatus { add { } remove { } }
        public int MaxStocksPerQuery => 2;
        public List<(string Codes, DateOnly From, DateOnly To)> Calls { get; } = [];
        public List<(string Codes, DateOnly From, string Keyword)> KeywordCalls { get; } = [];
        public Func<IReadOnlyList<string>, IReadOnlyList<StockAnnouncement>> ByKeyword { get; init; } = _ => [];
        public Task<IReadOnlyDictionary<string, string>> GetOrgIdsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, string>>(known.ToDictionary(c => c, c => "o" + c));
        public Task<IReadOnlyList<StockAnnouncement>> QueryAsync(IReadOnlyList<(string Code, string OrgId)> s, DateOnly f, DateOnly t, string? titleKeyword = null, CancellationToken ct = default)
        {
            var codes = s.Select(x => x.Code).ToList();
            if (titleKeyword is not null)
            {
                KeywordCalls.Add((string.Join(",", codes), f, titleKeyword));
                return Task.FromResult(ByKeyword(codes));
            }
            Calls.Add((string.Join(",", codes), f, t));
            return Task.FromResult(rows(codes));
        }
    }

    private static readonly DateTime Now = new(2026, 12, 28, 20, 30, 0);

    private WatchedAnnouncementTask TaskOf(FakeAnnouncements p, params string[] watched) => new(p, _repo, Texts(new FakeTexts(_ => "")), () => watched, () => Now);

    private sealed class FakeTexts(Func<string, string> text) : IAnnouncementTextProvider
    {
        public List<string> Urls { get; } = [];
        public Task<string> FetchTextAsync(string url, CancellationToken ct = default) { Urls.Add(url); return Task.FromResult(text(url)); }
    }

    /// <summary>周一到周五都算交易日，够推算用。</summary>
    private static IReadOnlyList<DateOnly> Weekdays(DateOnly from, DateOnly to) =>
        Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays)
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToList();

    private AnnouncementTextStep Texts(IAnnouncementTextProvider p) => new(p, new SqliteAnnouncementTextRepository(_db), Weekdays);

    [Fact]
    public async Task 新进名单的回补90天_平时回看7天_停机久了接上次()
    {
        _repo.Save(new(["000002"], new(2026, 9, 1), false, []), Now.AddDays(-1));
        _repo.Save(new(["000003"], new(2026, 9, 1), false, []), Now.AddDays(-20));
        var p = new FakeAnnouncements(c => [Ann("x", c[0])], "000001", "000002", "000003");

        var r = await TaskOf(p, "000001", "000002", "000003").RunAsync(new TaskRunArgs(), CancellationToken.None);

        Assert.Equal(TaskState.Completed, r.State);
        var by = p.Calls.ToDictionary(c => c.Codes);
        Assert.Equal(new DateOnly(2026, 9, 29), by["000001"].From);
        Assert.Equal(new DateOnly(2026, 12, 21), by["000002"].From);
        Assert.Equal(new DateOnly(2026, 12, 7), by["000003"].From);
        Assert.All(p.Calls, c => Assert.Equal(new DateOnly(2026, 12, 31), c.To));
        Assert.True(_repo.Read("000001", new(2026, 1, 1))[0].IsBackfill);
        Assert.False(_repo.Read("000002", new(2026, 1, 1))[0].IsBackfill);
    }

    [Fact]
    public async Task 一批失败_别的照存_失败的水位不动_整项记失败()
    {
        var p = new FakeAnnouncements(c => c.Contains("000001") ? throw new InvalidDataException("过滤失效") : [Ann("x", c[0])],
                                      "000001", "000002", "000003");
        var r = await TaskOf(p, "000001", "000002", "000003").RunAsync(new TaskRunArgs(), CancellationToken.None);

        Assert.Equal(TaskState.Failed, r.State);
        Assert.Contains("过滤失效", Assert.Single(r.Errors));
        Assert.Equal(["000003"], _repo.GetStates().Keys);
    }

    [Fact]
    public async Task 巨潮名单里没有的票跳过_不算失败_也不记成抓到过()
    {
        var p = new FakeAnnouncements(_ => [], "000001");
        var r = await TaskOf(p, "000001", "510300").RunAsync(new TaskRunArgs(), CancellationToken.None);
        Assert.Equal(TaskState.Completed, r.State);
        Assert.Equal(["000001"], _repo.GetStates().Keys);
    }

    [Fact]
    public async Task 名单空时不发请求()
    {
        var p = new FakeAnnouncements(_ => []);
        var r = await TaskOf(p).RunAsync(new TaskRunArgs(), CancellationToken.None);
        Assert.True(r.NothingToDo);
        Assert.Empty(p.Calls);
    }

    // ─────────────────── 减持窗口、股东会日期（第二期）───────────────────

    private const string PlanTitle = "关于持股5%以上股东拟减持公司股份的预披露公告";
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now);
    private static StockAnnouncement Doc(string id, string code, string title, DateTime at) =>
        new(id, code, "某票", at, title, $"http://static.cninfo.com.cn/{id}.PDF");

    [Fact]
    public async Task 减持另外回补150天_只补一次_抠出的日期入库()
    {
        var p = new FakeAnnouncements(_ => [], "301630")
        { ByKeyword = _ => [Doc("p", "301630", PlanTitle, new DateTime(2026, 9, 11))] };
        var texts = new FakeTexts(_ => "减持期间：2026年10月13\n日至2027年 1 月12日，不超过903,035股（占公司总股本比例1.6126%）");
        var task = () => new WatchedAnnouncementTask(p, _repo, Texts(texts), () => ["301630"], () => Now);

        var r1 = await task().RunAsync(new TaskRunArgs(), CancellationToken.None);
        var r2 = await task().RunAsync(new TaskRunArgs(), CancellationToken.None);

        Assert.Equal((TaskState.Completed, TaskState.Completed), (r1.State, r2.State));
        Assert.Equal(("301630", new DateOnly(2026, 7, 31), "减持"), Assert.Single(p.KeywordCalls));
        Assert.Single(texts.Urls);   // 第二轮不重新下载
        var row = Assert.Single(new SqliteAnnouncementTextRepository(_db).ReadDated("301630", new(2026, 1, 1)));
        Assert.Equal(new AnnouncementDates(new(2026, 10, 13), new(2027, 1, 12), null, 1.6126), Assert.Single(row.Dates!));

        await task().RunAsync(new TaskRunArgs(Mode: FetchMode.FirstBackfill), CancellationToken.None);
        Assert.Equal(2, p.KeywordCalls.Count);   // 【首次整段回补】重来一遍
    }

    [Fact]
    public void 只补了减持_不能算成公告抓到了()
    {
        var at = new DateTime(2026, 12, 20, 8, 0, 0);
        _repo.Save(new(["300990"], new(2026, 9, 29), true, []), at);
        _repo.Save(new(["300990", "600000"], new(2026, 7, 31), true, [], ReductionOnly: true), at.AddDays(5));
        var s = Assert.Single(_repo.GetStates().Values);   // 600000 没抓成过，不会凭空多出一行
        Assert.Equal((at, new DateOnly(2026, 9, 29), (DateOnly?)new DateOnly(2026, 7, 31)), (s.LastOkAt, s.CoveredFrom, s.ReductionFrom));
    }

    [Fact]
    public async Task 减持回补失败_公告照存_记失败_下轮再补()
    {
        bool broken = true;
        var p = new FakeAnnouncements(_ => [Ann("1", "300990")], "300990")
        { ByKeyword = _ => broken ? throw new InvalidDataException("断了") : [] };
        var r = await TaskOf(p, "300990").RunAsync(new TaskRunArgs(), CancellationToken.None);
        Assert.Equal(TaskState.Failed, r.State);
        Assert.Single(_repo.Read("300990", new(2026, 1, 1)));
        Assert.Null(_repo.GetStates()["300990"].ReductionFrom);
        broken = false;
        Assert.Equal(TaskState.Completed, (await TaskOf(p, "300990").RunAsync(new TaskRunArgs(), CancellationToken.None)).State);
        Assert.NotNull(_repo.GetStates()["300990"].ReductionFrom);
    }

    [Fact]
    public async Task 原文下载失败_公告照存_点名_连着三份就停_下轮再试()
    {
        var p = new FakeAnnouncements(_ => Enumerable.Range(1, 6).Select(i => Doc($"m{i}", "300990", "关于召开临时股东会的通知", new DateTime(2026, 12, 20))).ToList(), "300990");
        var bad = new FakeTexts(_ => throw new RateLimitedException("无法连接巨潮"));
        var r = await new WatchedAnnouncementTask(p, _repo, Texts(bad), () => ["300990"], () => Now).RunAsync(new TaskRunArgs(), CancellationToken.None);

        Assert.Equal(TaskState.Failed, r.State);
        Assert.Contains("6 份", Assert.Single(r.Errors));
        Assert.Equal(3, bad.Urls.Count);
        Assert.Equal(6, _repo.Read("300990", new(2026, 1, 1)).Count);
        var repo = new SqliteAnnouncementTextRepository(_db);
        Assert.All(repo.ReadDated("300990", new(2026, 1, 1)), x => Assert.Null(x.Dates));   // 没下载到 ≠ 没读出来
        Assert.Equal(6, repo.GetTodos(["300990"], Today).Count);
    }

    [Fact]
    public void 待办只列要读原文的_旧规则的带着原文_空原文不再试()
    {
        _repo.Save(new(["300990", "600000"], new(2026, 1, 1), true,
        [
            Doc("plan", "300990", PlanTitle, new DateTime(2026, 9, 11)),
            Doc("old", "300990", PlanTitle, new DateTime(2026, 7, 1)),               // 太旧
            Doc("end", "300990", "关于股东减持计划实施完毕的公告", new DateTime(2026, 12, 1)),
            Doc("scan", "300990", PlanTitle, new DateTime(2026, 11, 1)),
            Doc("other", "600000", PlanTitle, new DateTime(2026, 11, 1)),            // 不在名单里
        ]), Now);
        var repo = new SqliteAnnouncementTextRepository(_db);
        repo.Save(new("plan", "300990", AnnouncementDateKind.ReductionPlan, "旧原文", 0, []), Now);
        repo.Save(new("scan", "300990", AnnouncementDateKind.ReductionPlan, "", 0, []), Now);

        Assert.Equal(("plan", "旧原文"), repo.GetTodos(["300990"], Today).Select(t => (t.Id, t.Text!)).Single());

        // 重抠后换掉旧日期，不重复累加
        var d = new AnnouncementDates(new(2026, 10, 13), new(2027, 1, 12), null, null, true);
        repo.Save(new("plan", "300990", AnnouncementDateKind.ReductionPlan, "旧原文", AnnouncementDateExtractor.Version, [d, d with { MaxPct = 1 }]), Now);
        repo.Save(new("plan", "300990", AnnouncementDateKind.ReductionPlan, "旧原文", AnnouncementDateExtractor.Version, [d]), Now);
        Assert.Empty(repo.GetTodos(["300990"], Today));
        var rows = repo.ReadDated("300990", new(2026, 8, 1)).ToDictionary(x => x.Id);
        Assert.Equal(3, rows.Count);
        Assert.Equal(d, Assert.Single(rows["plan"].Dates!));
        Assert.Empty(rows["scan"].Dates!);
        Assert.Null(rows["end"].Dates);
    }

    /// <summary>第一期建的水位表没有 reduction_from 这一列：升级要补上，页面在升级前也得能读。</summary>
    [Fact]
    public void 第一期的旧表能升级()
    {
        Exec("""
            DROP TABLE AnnouncementFetchState; DROP TABLE AnnouncementText;
            CREATE TABLE AnnouncementFetchState (code TEXT PRIMARY KEY, covered_from TEXT NOT NULL, last_ok_at TEXT NOT NULL);
            INSERT INTO AnnouncementFetchState VALUES ('300990','2026-09-29','2026-12-28 16:15:00');
            """);
        Assert.Null(_repo.GetStates()["300990"].ReductionFrom);
        Assert.Empty(new SqliteAnnouncementTextRepository(_db).ReadDated("300990", new(2026, 1, 1)));
        SqliteConnection.ClearAllPools();
        _repo.EnsureSchema();
        _repo.Save(new(["300990"], new(2026, 7, 31), true, [], ReductionOnly: true), Now);
        Assert.Equal(new DateOnly(2026, 7, 31), _repo.GetStates()["300990"].ReductionFrom);
    }

    private sealed class Bytes(HttpStatusCode code, byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new ByteArrayContent(body) });
    }

    [Fact]
    public async Task 原文撤了算空_报错页和外站链接要抛()
    {
        static CninfoAnnouncementTextProvider P(HttpStatusCode c, string body) =>
            new(new RateLimiter(1, TimeSpan.Zero), new HttpClient(new Bytes(c, Encoding.ASCII.GetBytes(body))));
        const string url = "http://static.cninfo.com.cn/a.PDF";
        Assert.Equal("", await P(HttpStatusCode.NotFound, "").FetchTextAsync(url));
        await Assert.ThrowsAsync<InvalidDataException>(() => P(HttpStatusCode.OK, "<html>busy</html>").FetchTextAsync(url));
        await Assert.ThrowsAsync<InvalidDataException>(() => P(HttpStatusCode.OK, "%PDF-1.4").FetchTextAsync("http://example.test/a.PDF"));
    }

    [Fact]
    public async Task 巨潮_标题关键词带进请求()
    {
        var h = new Replies(PageOf(0, false));
        await Cninfo(h).QueryAsync([("600176", "x")], D1, D2, "减持");
        Assert.Contains("searchkey=减持", h.Sent[0]);
    }

    // ─────────────────── 外盘 ───────────────────

    private const string UsLine = "v_us.IXIC=\"200~纳斯达克~.IXIC~25187.15~25028.96~25111.05~6177668220~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~~2026-12-24 14:15:59~158.19~0.63~25258.41~25108.72~USD~1\";";
    private const string HkLine = "v_hkHSI=\"100~恒生指数~HSI~22357.870~22697.410~22653.630~13892482.3111~0~0~22357.870~0~0~0~0~0~0~0~0~0~22357.870~0~0~0~0~0~0~0~0~0~0.0~2026/12/28 15:35:56~-339.540~-1.50~22684.930~22338.230~22357.870\";";

    [Fact]
    public void 外盘_两种时间写法都认_没收盘的标出来()
    {
        var now = new DateTimeOffset(2026, 12, 28, 15, 51, 0, TimeSpan.FromHours(8));
        var rows = TencentOverseasQuoteProvider.Parse(UsLine + "\n" + HkLine + "\nv_usNVDA=\"1~残缺\";", now).ToDictionary(r => r.Symbol);

        Assert.Equal(2, rows.Count);
        var us = rows["us.IXIC"];
        Assert.Equal((new DateOnly(2026, 12, 24), 25187.15, 25028.96, 0.63, 25258.41, 25108.72, true),
                     (us.TradeDate, us.Close, us.PrevClose, us.ChangePct, us.High!.Value, us.Low!.Value, us.IsFinal));
        Assert.Equal((new DateOnly(2026, 12, 28), -1.50, false), (rows["hkHSI"].TradeDate, rows["hkHSI"].ChangePct, rows["hkHSI"].IsFinal));
    }

    [Theory]
    [InlineData(false, "2026-12-28", "2026-12-29T04:00:00+08:00", false)]   // 纽约 15:00，盘中
    [InlineData(false, "2026-12-28", "2026-12-29T07:30:00+08:00", true)]    // 纽约 18:30
    [InlineData(false, "2026-07-06", "2026-07-07T04:20:00+08:00", true)]    // 夏令时：纽约 16:20
    [InlineData(true, "2026-12-28", "2026-12-28T16:31:00+08:00", true)]
    [InlineData(true, "2026-12-28", "2026-12-28T16:00:00+08:00", false)]
    public void 外盘_收盘了没有(bool hk, string day, string now, bool final) =>
        Assert.Equal(final, OverseasMarketCatalog.IsFinal(hk, DateOnly.Parse(day), DateTimeOffset.Parse(now)));

    private static OverseasQuote Quote(OverseasMarketCatalog.Entry e, DateOnly day, double close, bool final) =>
        new(e.Symbol, e.Name, day, close, 100, close - 100, null, 101, null, day.ToDateTime(new(16, 0)), final, new DateTime(2026, 12, 28, 7, 30, 0));

    [Fact]
    public void 外盘入库_同一天后一次为准_只读最新一天()
    {
        var repo = new SqliteOverseasQuoteRepository(_db);
        var e = OverseasMarketCatalog.All[0];
        repo.Upsert([Quote(e, new(2026, 12, 23), 90, true), Quote(e, new(2026, 12, 24), 101, false)]);
        repo.Upsert([Quote(e, new(2026, 12, 24), 102, true)]);
        var q = Assert.Single(repo.ReadLatest());
        Assert.Equal(Quote(e, new(2026, 12, 24), 102, true), q);
    }

    private sealed class FakeOverseas(IReadOnlyList<OverseasQuote> rows) : IOverseasQuoteProvider
    {
        public event Action<string>? OnStatus { add { } remove { } }
        public Task<IReadOnlyList<OverseasQuote>> FetchAsync(CancellationToken ct = default) => Task.FromResult(rows);
    }

    [Fact]
    public async Task 外盘任务_少一个就点名_拿到的照存()
    {
        var repo = new SqliteOverseasQuoteRepository(_db);
        var all = OverseasMarketCatalog.All.Select(e => Quote(e, new(2026, 12, 24), 101, true)).ToList();
        Assert.Equal(TaskState.Completed, (await new OverseasQuoteTask(new FakeOverseas(all), repo).RunAsync(new(), default)).State);

        var r = await new OverseasQuoteTask(new FakeOverseas(all.Skip(1).ToList()), repo).RunAsync(new(), default);
        Assert.Equal(TaskState.Failed, r.State);
        Assert.Contains("纳指", Assert.Single(r.Errors));
        Assert.Equal(TaskState.Failed, (await new OverseasQuoteTask(new FakeOverseas([]), repo).RunAsync(new(), default)).State);
    }

    [Theory]
    [InlineData(FetchActionId.FetchWatchedAnnouncements, DataSourceId.Cninfo)]
    [InlineData(FetchActionId.FetchOverseasQuote, DataSourceId.Tencent)]
    public void 目录登记_归日更_只占自己的源(FetchActionId id, DataSourceId source)
    {
        Assert.Equal(PlanGroupKind.Daily, FetchTaskCatalog.DefaultGroupOf(id));
        Assert.Contains(id, FetchTaskCatalog.DailyOrder);
        Assert.Equal([source], FetchTaskCatalog.Info(id).EffectiveSources);
    }

    /// <summary>离线总开关打开时，两个模拟源要能把任务从头跑到尾。</summary>
    [Fact]
    public async Task 模拟源能跑通()
    {
        string[] codes = ["300990", "600519"];
        var r1 = await new WatchedAnnouncementTask(new MockStockAnnouncementProvider(() => codes), _repo, Texts(new MockAnnouncementTextProvider()), () => codes).RunAsync(new(), default);
        var r2 = await new OverseasQuoteTask(new MockOverseasQuoteProvider(), new SqliteOverseasQuoteRepository(_db)).RunAsync(new(), default);
        Assert.Equal((TaskState.Completed, TaskState.Completed), (r1.State, r2.State));
    }

    // ─────────────────── 页面的只读取数 ───────────────────

    private void Exec(string sql)
    {
        using var c = new SqliteConnection($"Data Source={_db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void 日程_预约日以最后一次改的为准_已披露的不列_解禁合并_登记日和除权日都列()
    {
        Exec("""
            INSERT INTO EarningsScheduleMerged (code, report_period, appoint_date, change1, change2, change3, actual_date, fetched_at) VALUES
              ('300990','2026-12-31','2027-03-30','2027-01-15','',NULL,NULL,'2026-12-28 07:30:00'),
              ('300990','2026-09-30','2027-01-02',NULL,NULL,NULL,'2026-10-30','2026-12-28 07:30:00');
            INSERT INTO ShareLift (code, free_date, share_type, lift_shares, lift_market_cap, free_ratio, fetched_at) VALUES
              ('300990','2027-01-05','a',1000000,60000000,1.5,'2026-12-25 23:52:51'),
              ('300990','2027-01-05','b',2000000,120000000,3,'2026-12-25 23:52:51'),
              ('300990','2030-01-05','a',1,1,1,'2026-12-25 23:52:51');
            INSERT INTO Dividend (code, announce_date, dividend_yuan, bonus_shares, transfer_shares, record_date, ex_date, fetched_at) VALUES
              ('300990','2026-12-20',5,0,2,'2027-01-07','2027-01-08','2026-12-26 01:00:00');
            """);
        var src = new SqlitePremarketSource(_db);
        var e = src.ReadUpcoming("300990", new(2026, 12, 28), new(2027, 1, 27));

        Assert.Equal([new(2027, 1, 5), new(2027, 1, 7), new(2027, 1, 8), new DateOnly(2027, 1, 15)], e.Select(x => x.Date));
        Assert.Equal("限售解禁 300万股，1.8亿元，占流通 4.5%", e[0].Text);
        Assert.Contains("10股派5元转2股", e[2].Text);
        Assert.Equal("预约披露 2026 年报", e[3].Text);
        Assert.Empty(src.ReadUpcoming("600000", new(2026, 12, 28), new(2027, 1, 27)));

        var x = Assert.Single(src.ReadExDividends("300990", new(2027, 1, 1), new(2027, 1, 31)));
        Assert.Equal((0.2, 0.5), (x.ShareRatio, x.CashPerShare));
        Assert.Equal(new DateTime(2026, 12, 25, 23, 52, 51), src.ReadScheduleFetchedAt());   // 最久没更新的那张
    }

    [Fact]
    public void 主力资金从新到旧_交易日升序_表空时不抛()
    {
        var src = new SqlitePremarketSource(_db);
        Assert.Empty(src.ReadMainNet("300990", new(2026, 12, 28)));
        Assert.Null(src.ReadScheduleFetchedAt());
        Exec("""
            INSERT INTO NetInflowDetail (code, trade_date, main_net) VALUES ('300990','2026-12-24',-2808257),('300990','2026-12-25',-53610415),('300990','2026-12-29',1);
            INSERT INTO TradingDay (day, source) VALUES ('2026-12-28','szse'),('2026-12-25','szse'),('2026-12-01','szse');
            """);
        Assert.Equal([(new DateOnly(2026, 12, 25), -53610415d), (new DateOnly(2026, 12, 24), -2808257d)], src.ReadMainNet("300990", new(2026, 12, 28)));
        Assert.Equal([new(2026, 12, 25), new DateOnly(2026, 12, 28)], src.ReadTradingDays(new(2026, 12, 20), new(2026, 12, 28)));
    }

    /// <summary>抓取程序还没升级、新表没建时，页面要能打开并说"没抓到"，不能报错。</summary>
    [Fact]
    public void 新表还没建时读出来是空的()
    {
        var old = Path.Combine(Path.GetTempPath(), $"premarket_old_{Guid.NewGuid():N}.sqlite");
        try
        {
            using (var c = new SqliteConnection($"Data Source={old}")) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "CREATE TABLE T(a);"; cmd.ExecuteNonQuery(); }
            Assert.Empty(new SqliteStockAnnouncementRepository(old).GetStates());
            Assert.Empty(new SqliteStockAnnouncementRepository(old).Read("1", default));
            Assert.Empty(new SqliteOverseasQuoteRepository(old).ReadLatest());
            Assert.Empty(new SqlitePremarketSource(old).ReadUpcoming("1", new(2026, 1, 1), new(2026, 2, 1)));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(old); }
    }
}
