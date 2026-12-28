using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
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

/// <summary>【财经快讯】【国际政策摘要】（2026-12-28，见 doc/premarket-plan-design.md §12）。</summary>
public sealed class NewsDigestTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("news_").FullName;
    private readonly string _db;
    private readonly SqliteNewsRepository _repo;
    private static readonly DateTime Now = new(2026, 12, 28, 7, 30, 0), Close = new(2026, 12, 25, 15, 0, 0);

    public NewsDigestTests()
    {
        _db = Path.Combine(_dir, "t.sqlite");
        _repo = new SqliteNewsRepository(_db);
        _repo.EnsureSchema();
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private static NewsFlash F(string id, string title, string at = "2026-12-27 10:00", string summary = "", string stocks = "", string source = "em") =>
        new($"{source}:{id}", source, DateTime.Parse(at), title, summary, "u" + id, stocks);

    // ─────────────────── 筛选、拼请求、核对 ───────────────────

    [Theory]
    [InlineData("豪威集团：拟推2027年员工持股计划", "1.603501", false)]
    [InlineData("工信部：综合整治无序非理性竞争", "0.300750", true)]
    [InlineData("高盛：今年存储芯片价格暴涨300%", "105.MU", true)]
    [InlineData("外交部：中方已敦促美方不得推动芯片法案落地生效", "", true)]
    [InlineData("上期所原油期货夜盘收涨1.06%", "", false)]
    [InlineData("12月28日港股收盘：恒指跌1.38%", "", false)]
    [InlineData("特朗普：拒绝签署涉华AI芯片出口管制法案", "0.300990", true)]
    public void 交给AI前去掉公司公告和行情播报(string title, string stocks, bool keep) =>
        Assert.Equal(keep, NewsPrefilter.Keep(F("1", title, stocks: stocks)) );

    [Fact]
    public void 同标题只留最新的()
    {
        var rows = NewsPrefilter.Apply([F("1", "甲", "2026-12-26 05:00"), F("2", "甲", "2026-12-27 05:00"), F("3", "乙", "2026-12-26 08:00")]);
        Assert.Equal(["em:3", "em:2"], rows.Select(r => r.Id));
    }

    [Fact]
    public void 请求里只有快讯和板块_选过的带星号_竖线换行不会串格()
    {
        var r = NewsDigestBuilder.BuildRequest(
            [F("1", "标|题\n一", summary: "【标|题\n一】内容" + new string('长', 300)), F("2", "国务院文件", "2026-12-27", source: "gov")],
            new HashSet<string> { "gov:2" }, ["半导体", "PCB"]);
        var lines = r.Prompt.Split('\n');
        Assert.StartsWith("1|12-27 10:00|标/题 一|内容长", lines[1]);
        Assert.InRange(lines[1].Length, 100, 200);
        Assert.Equal("*2|12-27|国务院文件|", lines[2]);
        Assert.EndsWith("板块名单：半导体、PCB", r.Prompt);
        JsonDocument.Parse(r.JsonSchema).Dispose();
    }

    private static readonly NewsFlash[] Two =
    [
        F("1", "特朗普表示将签署芯片法案", "2026-12-25 15:18"),
        F("2", "特朗普：拒绝签署芯片法案 但允许其自动生效", "2026-12-28 07:20", "HBM涨价50%至90%，涉及1,234亿元"),
    ];

    private static (IReadOnlyList<NewsDigestItem> Items, int Dropped, int Retitled) Check(string items) =>
        NewsDigestBuilder.Check($$"""{"items":[{{items}}]}""", Two, ["半导体"]);

    [Fact]
    public void 核对_最新的原文排前面_名单外的板块不要()
    {
        var i = Assert.Single(Check("""{"nature":"official","fact":"原说将签署，12月28日改称不签但允许自动生效","ids":[1,2],"boards":["半导体","瞎编板块"]}""").Items);
        Assert.Equal((NewsNature.Official, false), (i.Nature, i.IsTitle));
        Assert.Equal(["em:2", "em:1"], i.FlashIds);
        Assert.Equal(["半导体"], i.Boards);
    }

    [Fact]
    public void 核对_编号编造的整条丢掉()
    {
        var r = Check("""{"nature":"happened","fact":"编的","ids":[9],"boards":[]},{"nature":"happened","fact":"没编号","ids":[],"boards":[]},{"nature":"happened","fact":"真的","ids":[1,99],"boards":[]}""");
        Assert.Equal((1, 2), (r.Items.Count, r.Dropped));
        Assert.Equal(["em:1"], r.Items[0].FlashIds);
    }

    [Theory]
    [InlineData("HBM涨价50%至90%，涉及1234亿元", false)]
    [InlineData("2027年 HBM 涨价 50%", false)]
    [InlineData("HBM涨价60%", true)]
    [InlineData("涉及123亿元", true)]        // 不能当成 1234 的一部分混过去
    public void 核对_数字对不上就用原标题(string fact, bool retitled)
    {
        var r = Check($$"""{"nature":"opinion","fact":"{{fact}}","ids":[2],"boards":[]}""");
        Assert.Equal(retitled, r.Items[0].IsTitle);
        Assert.Equal(retitled ? Two[1].Title : fact, r.Items[0].Fact);
    }

    [Theory]
    [InlineData("""{"x":1}""")]
    [InlineData("[]")]
    [InlineData("不是JSON")]
    public void 核对_格式不对要抛(string json) =>
        Assert.ThrowsAny<JsonException>(() => NewsDigestBuilder.Check(json, Two, []));

    // ─────────────────── 仓储 ───────────────────

    [Fact]
    public void 快讯_重复的不改第一次见到的时刻_按收盘和入库时刻读()
    {
        Assert.Equal(3, _repo.Save([F("old", "收盘前", "2026-12-25 14:59"), F("a", "甲", "2026-12-25 15:00"), F("g", "文件", "2026-12-25", source: "gov")], Now.AddHours(-10)));
        Assert.Equal(1, _repo.Save([F("a", "甲", "2026-12-25 15:00"), F("b", "乙", "2026-12-28 07:00")], Now));

        var all = _repo.ReadFlashes(Close, (DateTime?)null);
        Assert.Equal(["gov:g", "em:a", "em:b"], all.Rows.Select(r => r.Id));   // 国务院只有日期，当天的要算进来
        Assert.Equal(Now, all.SeenTo);
        Assert.Equal(["em:b"], _repo.ReadFlashes(Close, Now.AddHours(-10)).Rows.Select(r => r.Id));
        Assert.Equal(new DateTime(2026, 12, 28, 7, 0, 0), _repo.LatestPublishTime("em"));
        Assert.Null(_repo.LatestPublishTime("x"));
        Assert.Equal(2, _repo.ReadFlashes(["em:a", "gov:g", "没有"]).Count);
    }

    [Fact]
    public void 摘要存取_失败的不盖住成功的_只数用掉额度的()
    {
        var item = new NewsDigestItem(NewsNature.Opinion, "事实", ["半导体", "PCB"], ["em:2", "em:1"], true);
        var ok = new NewsDigest(Now, Close, Now, null, true, "AI", "m", 5, 10, 20, 0.5, [item, item with { Boards = [], IsTitle = false }]);
        _repo.Save(ok);
        _repo.Save(ok with { RunAt = Now.AddHours(1), Error = "断了", Consumed = false, CostUsd = null, Items = [] });

        var back = _repo.ReadLatestOk()!;
        Assert.Equal(JsonSerializer.Serialize(ok), JsonSerializer.Serialize(back));
        Assert.Equal("断了", _repo.ReadLatest()!.Error);
        Assert.Equal((1, 0), (_repo.CountConsumed(new(2026, 12, 28)), _repo.CountConsumed(new(2026, 12, 27))));
    }

    [Fact]
    public void 板块_不要地域_太大的_按规模交易状态分的()
    {
        using (var c = new SqliteConnection($"Data Source={_db}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Board (board_code, board_type, name, member_count) VALUES
                  ('B1',0,'液冷服务器',198),('B2',2,'河北板块',86),('B3',0,'融资融券',3898),('B4',0,'近期解禁',181),('B5',1,'制冷空调设备',20);
                INSERT INTO BoardMember (board_code, stock_code) SELECT board_code, '300990' FROM Board;
                """;
            cmd.ExecuteNonQuery();
        }
        var b = _repo.ReadBoards(["300990", "000001"]);
        Assert.Equal(["液冷服务器", "制冷空调设备"], Assert.Single(b).Value);
    }

    [Fact]
    public void 表还没建时读出来是空的()
    {
        var old = Path.Combine(_dir, "old.sqlite");
        using (var c = new SqliteConnection($"Data Source={old}")) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "CREATE TABLE T(a);"; cmd.ExecuteNonQuery(); }
        var r = new SqliteNewsRepository(old);
        Assert.Null(r.ReadLatestOk());
        Assert.Null(r.ReadLatest());
        Assert.Empty(r.ReadFlashes(["x"]));
        Assert.Empty(r.ReadFlashes(Close, (DateTime?)null).Rows);
        Assert.Empty(r.ReadBoards(["x"]));
        Assert.Equal(0, r.CountConsumed(new(2026, 12, 28)));
    }

    // ─────────────────── 来源 ───────────────────

    private sealed class Pages(params string[] pages) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Urls.Add(r.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(pages[Math.Min(Urls.Count, pages.Length) - 1]) });
        }
    }

    private static string Page(string end, params (string Code, string Time)[] rows) => JsonSerializer.Serialize(new
    {
        data = new { sortEnd = end, fastNewsList = rows.Select(r => new { code = r.Code, showTime = r.Time, title = "t", summary = "s", titleColor = 3, realSort = "9", share = 1, pinglun_Num = 2, stockList = new[] { "0.300990", "90.BK1" }, image = Array.Empty<string>() }) },
    });

    private static EastmoneyFlashNewsProvider Em(Pages p) => new(new RateLimiter(1, TimeSpan.Zero), new HttpClient(p));

    [Fact]
    public async Task 东财_翻到接上为止_只留要的()
    {
        var p = new Pages(Page("E1", ("3", "2026-12-28 07:00:00"), ("2", "2026-12-27 07:00:00")), Page("E2", ("2", "2026-12-27 07:00:00"), ("1", "2026-12-25 07:00:00")));
        var (rows, gap) = await Em(p).FetchSinceAsync(new(2026, 12, 26));
        Assert.Null(gap);
        Assert.Equal(["em:3", "em:2"], rows.Select(r => r.Id));
        Assert.Contains("sortEnd=E1", p.Urls[1]);
        Assert.Equal(("0.300990,90.BK1", 3, "https://finance.eastmoney.com/a/3.html"), (rows[0].StockList, rows[0].TitleColor!.Value, rows[0].Url!));
    }

    [Fact]
    public async Task 东财_翻不到头要说缺了哪段()
    {
        var (rows, gap) = await Em(new Pages(Page("E1", ("3", "2026-12-28 07:00:00")), Page("E2"))).FetchSinceAsync(new(2026, 12, 1));
        Assert.Single(rows);
        Assert.Contains("12-28 07:00", gap);
        await Assert.ThrowsAsync<InvalidDataException>(() => Em(new Pages(Page(""))).FetchSinceAsync(new(2026, 12, 1)));
    }

    [Fact]
    public void 国务院_解析()
    {
        var r = Assert.Single(GovPolicyProvider.Parse("""[{"TITLE":" 文件 ","SUB_TITLE":"","URL":"https://www.gov.cn/a.htm","DOCRELPUBTIME":"2026-12-24"},{"TITLE":"没网址","URL":"","DOCRELPUBTIME":"2026-12-24"}]"""));
        Assert.Equal(("gov:https://www.gov.cn/a.htm", "文件", new DateTime(2026, 12, 24)), (r.Id, r.Title, r.PublishTime));
        Assert.Throws<InvalidDataException>(() => GovPolicyProvider.Parse("[]"));
    }

    // ─────────────────── 财经快讯任务 ───────────────────

    private sealed class FakeSource(string source, Func<DateTime, (IReadOnlyList<NewsFlash>, string?)> f) : INewsFlashProvider
    {
        public string Source => source;
        public string DisplayName => source;
        public List<DateTime> Since { get; } = [];
        public event Action<string>? OnStatus { add { } remove { } }
        public Task<(IReadOnlyList<NewsFlash> Rows, string? Gap)> FetchSinceAsync(DateTime since, CancellationToken ct = default)
        { Since.Add(since); return Task.FromResult(f(since)); }
    }

    [Fact]
    public async Task 快讯任务_一个来源失败另一个照存_下次从上次接着()
    {
        var em = new FakeSource("em", _ => ([F("1", "甲", "2026-12-28 07:00")], null));
        var gov = new FakeSource("gov", _ => throw new InvalidDataException("坏了"));
        var task = () => new NewsFlashTask([gov, em], _repo, () => Now).RunAsync(new TaskRunArgs(), default);
        var r = await task();
        Assert.Equal(TaskState.Failed, r.State);
        Assert.Contains("坏了", Assert.Single(r.Errors));
        Assert.Contains("新增 1 条", r.Progress);
        await task();
        Assert.Equal([Now.AddDays(-4), new DateTime(2026, 12, 28, 6, 30, 0)], em.Since);
    }

    // ─────────────────── 摘要任务 ───────────────────

    private sealed class FakeAi(Func<AiRequest, AiReply> f) : IAiClient
    {
        public string Name => "假AI";
        public List<AiRequest> Asked { get; } = [];
        public Task<AiReply> AskAsync(AiRequest r, CancellationToken ct = default) { Asked.Add(r); return Task.FromResult(f(r)); }
    }

    private static AiReply Pick(int id) => new($$"""{"items":[{"nature":"official","fact":"某事","ids":[{{id}}],"boards":[]}]}""", "m", 100, 10, 0.1);

    private Task<TaskRunResult> Digest(IAiClient ai, DateTime? now = null) => new NewsDigestTask(ai, _repo, () => ["300990"],
        (_, _) => [new(2026, 12, 25), new(2026, 12, 28)], () => now ?? Now).RunAsync(new TaskRunArgs(), default);

    [Fact]
    public async Task 摘要_第二次只给新的和上次选中的()
    {
        _repo.Save([F("1", "甲", "2026-12-26 08:00"), F("2", "乙", "2026-12-26 09:00")], Now.AddHours(-10));
        var ai = new FakeAi(_ => Pick(1));
        Assert.Equal(TaskState.Completed, (await Digest(ai, Now.AddHours(-9))).State);
        Assert.True((await Digest(ai, Now.AddHours(-8))).NothingToDo);   // 没新的就不调
        Assert.Single(ai.Asked);

        _repo.Save([F("3", "丙", "2026-12-28 07:00")], Now);
        await Digest(ai);
        Assert.Contains("*1|12-26 08:00|甲", ai.Asked[1].Prompt);
        Assert.Contains("\n2|12-28 07:00|丙", ai.Asked[1].Prompt);
        Assert.DoesNotContain("乙", ai.Asked[1].Prompt);
        Assert.DoesNotContain("300990", ai.Asked[1].Prompt);
    }

    [Fact]
    public async Task 摘要_失败要记下原因_不挡下一次()
    {
        _repo.Save([F("1", "甲")], Now.AddHours(-1));
        var r = await Digest(new FakeAi(_ => throw new AiException("登录过期", false)));
        Assert.Equal(TaskState.Failed, r.State);
        Assert.Equal("登录过期", _repo.ReadLatest()!.Error);
        Assert.Equal(TaskState.Failed, (await Digest(new FakeAi(_ => Pick(9)))).State);        // 编号全是编的
        Assert.Equal(TaskState.Failed, (await Digest(new FakeAi(_ => new("{}", "m", 1, 1, null)))).State);
        Assert.Equal(TaskState.Completed, (await Digest(new FakeAi(_ => Pick(1)))).State);
    }

    [Fact]
    public async Task 摘要_一天最多四次_没有快讯要报失败()
    {
        Assert.Equal(TaskState.Failed, (await Digest(new FakeAi(_ => Pick(1)))).State);
        _repo.Save([F("1", "甲")], Now.AddHours(-1));
        var bad = new FakeAi(_ => throw new AiException("超时", true));
        for (int i = 0; i < 6; i++) await Digest(bad);
        Assert.Equal(NewsDigestTask.MaxCallsPerDay, bad.Asked.Count);
    }

    // ─────────────────── 调 AI 的方式 ───────────────────

    [Fact]
    public void ClaudeCode_不给工具_去掉别的Claude程序留下的变量()
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_TEST_X", "1");
        try
        {
            var i = ClaudeCodeAiClient.StartInfo("c.exe", _dir, "mm", "s.txt", "{\n}");
            var a = i.ArgumentList.ToList();
            Assert.Equal("", a[a.IndexOf("--tools") + 1]);
            Assert.Contains("--safe-mode", a);
            Assert.Equal("mm", a[a.IndexOf("--model") + 1]);
            Assert.DoesNotContain(a, x => x.Contains('\n'));   // 本机的 claude 经 .cmd 转发，参数带换行会直接报错
            Assert.DoesNotContain(i.Environment.Keys, k => k.StartsWith("ANTHROPIC") || k == "CLAUDECODE");
        }
        finally { Environment.SetEnvironmentVariable("ANTHROPIC_TEST_X", null); }
    }

    [Fact]
    public void ClaudeCode_读回话()
    {
        var ok = ClaudeCodeAiClient.Parse("""{"is_error":false,"structured_output":{"items":[]},"total_cost_usd":0.01,"usage":{"input_tokens":2,"cache_creation_input_tokens":30,"cache_read_input_tokens":4,"output_tokens":5}}""", "", 0, "m");
        Assert.Equal(("""{"items":[]}""", 36, 5, 0.01), (ok.Json, ok.InputTokens, ok.OutputTokens, ok.CostUsd!.Value));

        AiException Bad(string o, string e = "", int code = 1) => Assert.Throws<AiException>(() => ClaudeCodeAiClient.Parse(o, e, code, "m"));
        Assert.Contains("重新登录", Bad("""{"is_error":true,"result":"OAuth token has expired. Please run /login"}""").Message);
        Assert.Contains("额度", Bad("""{"is_error":true,"result":"You've hit your limit"}""").Message);
        Assert.Contains("退出码 3", Bad("", "", 3).Message);
        Assert.True(Bad("""{"is_error":false,"result":"闲聊","usage":{"output_tokens":9}}""", "", 0).Consumed);
    }

    [Fact]
    public async Task 选哪种AI看设置_不认识的名字用到才报()
    {
        var s = Path.Combine(_dir, "settings.json");
        Assert.IsType<ClaudeCodeAiClient>(AiClientFactory.Create(s));
        File.WriteAllText(s, """{"AiProvider":"别家"}""");
        var ex = await Assert.ThrowsAsync<AiException>(() => AiClientFactory.Create(s).AskAsync(new("", "", "")));
        Assert.Contains("别家", ex.Message);
        ex = await Assert.ThrowsAsync<AiException>(() => new ClaudeCodeAiClient(Path.Combine(_dir, "没有.exe"), "m").AskAsync(new("", "", "")));
        Assert.False(ex.Consumed);
    }

    /// <summary>超时只结束自己启动的那个进程，并且算用过额度。</summary>
    [Fact]
    public async Task ClaudeCode_超时会结束()
    {
        var exe = Path.Combine(_dir, "hang.cmd");
        File.WriteAllText(exe, "@ping -n 40 127.0.0.1 >nul\r\n");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<AiException>(() => new ClaudeCodeAiClient(exe, "m", TimeSpan.FromSeconds(2)).AskAsync(new("s", "p", "{}")));
        Assert.Contains("没有返回", ex.Message);
        Assert.True(ex.Consumed);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20));
        using var stop = new CancellationTokenSource(500);   // 用户点停止：照常抛取消，不算 AI 出错
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ClaudeCodeAiClient(exe, "m").AskAsync(new("s", "p", "{}"), stop.Token));
    }

    [Fact]
    public async Task 模拟源能跑通_目录登记归日更()
    {
        // 收盘时刻要在模拟快讯之前
        var now = DateTime.Now;
        Assert.Equal(TaskState.Completed, (await new NewsFlashTask([new MockNewsFlashProvider()], _repo).RunAsync(new(), default)).State);
        var r = await new NewsDigestTask(new MockAiClient(), _repo, () => [], (_, _) => [DateOnly.FromDateTime(now).AddDays(-1)]).RunAsync(new(), default);
        Assert.Equal(TaskState.Completed, r.State);
        foreach (var id in new[] { FetchActionId.FetchNewsFlash, FetchActionId.StepNewsDigest })
        {
            Assert.Equal(PlanGroupKind.Daily, FetchTaskCatalog.DefaultGroupOf(id));
            Assert.Contains(id, FetchTaskCatalog.DailyOrder);
        }
    }
}
