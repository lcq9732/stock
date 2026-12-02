using StockPlatform.Data.Orchestration;
using StockPlatform.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Scheduling.Tasks;
using StockPlatform.Tasks;
using Xunit;

namespace StockPlatform.Tests;

/// <summary>
/// 【中标/订单公告】（2026-12-02）。
///
/// ════ 这组测试是为一个真实事故写的 ════
/// 12-02 00:58 这一项被看门狗判定卡死掐断，最后一句停在「详情查询进度 (40/42)」。三件事叠在一起：
/// · 进度每 10 条才报一句，限速器的退避/暂停播报也没转发——东财一卡就哑过 5 分钟；
/// · 回看 14 天，每轮把窗口里四十来条**已取到正文**的公告全部重查一遍，结果又被 INSERT OR IGNORE 扔掉；
/// · 一个关键词查完才落一次库，被掐时 40 条一条没进库。
///
/// 仓储那两条打在真 SQLite 上（假仓储验不到 SQL），编排器也用真仓储跑。
/// </summary>
public class OrderWinAnnouncementTests : IDisposable
{
    private static readonly DateOnly Start = new(2026, 11, 18);
    private static readonly DateOnly End = new(2026, 12, 2);
    private static readonly DateTime Day = new(2026, 11, 25);

    private readonly string _dbPath;
    private readonly SqliteAnnouncementRepository _repo;

    public OrderWinAnnouncementTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"orderwin_{Guid.NewGuid():N}.sqlite");
        _repo = new SqliteAnnouncementRepository(_dbPath);
        _repo.EnsureSchema();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { /* 临时文件 */ }
    }

    // ─────────────────── 仓储（真 SQLite） ───────────────────

    [Fact]
    public void 空壳再写入取到的正文_会被补上()
    {
        _repo.InsertOrFillEmpty([Row("600001", content: null)]);
        _repo.InsertOrFillEmpty([Row("600001", content: "合同金额合计 1 亿元", art: "AN1", amount: 1e8)]);

        var r = Assert.Single(_repo.Query());
        Assert.Equal("合同金额合计 1 亿元", r.Content);
        Assert.Equal("AN1", r.ArtCode);
        Assert.Equal(1e8, r.TotalAmountYuan);
    }

    [Fact]
    public void 已有正文_不被覆盖也不被清空()
    {
        _repo.InsertOrFillEmpty([Row("600001", content: "原正文", art: "AN1", amount: 5)]);
        _repo.InsertOrFillEmpty([Row("600001", content: "新正文", art: "AN2", amount: 9)]);
        _repo.InsertOrFillEmpty([Row("600001", content: null)]);

        var r = Assert.Single(_repo.Query());
        Assert.Equal("原正文", r.Content);
        Assert.Equal("AN1", r.ArtCode);
        Assert.Equal(5, r.TotalAmountYuan);
    }

    [Fact]
    public void 已取键_只认有正文且在窗口内的()
    {
        _repo.InsertOrFillEmpty([
            Row("600001", content: "有正文"),
            Row("600002", content: null),                                 // 空壳
            Row("600003", content: "有正文", date: Day.AddMonths(-2)),   // 窗口外
        ]);

        var keys = _repo.GetFetchedKeys(Start.ToDateTime(TimeOnly.MinValue));

        Assert.Equal(("600001", "关于签订重大合同的公告", Day), Assert.Single(keys));
    }

    // ─────────────────── 编排器 ───────────────────

    [Fact]
    public async Task 窗口里已取到正文的_不再查详情()
    {
        _repo.InsertOrFillEmpty([Row("600000", content: "有"), Row("600001", content: "有"), Row("600002", content: null)]);
        var detail = new FakeDetail();

        var result = await Orchestrator(5, detail).RunAsync(["中标"], Start, End);

        // 600000、600001 跳过；600002 是空壳照查；600003、600004 是新的
        Assert.Equal(new[] { "600002", "600003", "600004" }, detail.Codes);
        Assert.Equal(2, result.Skipped);
        Assert.Equal(5, _repo.Query().Count(r => !string.IsNullOrEmpty(r.Content)));
    }

    /// <summary>巨潮的发布时间是毫秒时间戳，库里只存到秒——带毫秒也得认出是同一篇。</summary>
    [Fact]
    public async Task 发布时间带毫秒_仍认得已取过()
    {
        var at = Day.AddHours(16).AddMinutes(38).AddSeconds(21);
        _repo.InsertOrFillEmpty([Row("600000", content: "有", date: at)]);
        var detail = new FakeDetail();

        await new AnnouncementFetchOrchestrator(new FakeSearch(1, at.AddMilliseconds(437)), detail, _repo)
            .RunAsync(["中标"], Start, End);

        Assert.Equal(0, detail.Calls);
    }

    [Fact]
    public async Task 两个关键词命中同一篇_只查一次()
    {
        var detail = new FakeDetail();

        await Orchestrator(3, detail).RunAsync(["中标", "签订合同"], Start, End);

        Assert.Equal(3, detail.Calls);
    }

    [Fact]
    public async Task 每处理一条都回调一次()
    {
        var done = new List<(int Done, int Total)>();

        await Orchestrator(23, new FakeDetail()).RunAsync(["中标"], Start, End,
            itemDone: (d, t) => done.Add((d, t)));

        Assert.Equal(Enumerable.Range(1, 23).Select(i => (i, 23)), done);
    }

    /// <summary>★ 事故那一半：被掐时已查到的必须已经在库里——每 10 条落一次。</summary>
    [Fact]
    public async Task 中途被取消_已查到的已落库()
    {
        using var cts = new CancellationTokenSource();
        var detail = new FakeDetail { OnCall = n => { if (n == 26) cts.Cancel(); } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Orchestrator(42, detail).RunAsync(["中标"], Start, End, ct: cts.Token));

        Assert.Equal(20, _repo.Query().Count);
    }

    // ─────────────────── 任务 ───────────────────

    /// <summary>
    /// 限速器播报要转进日志，每查完一条要喂一次狗（Quiet，不进日志）。
    /// 判据是"相邻两次出声之间隔了几条详情"——这就是看门狗看到的静默长度。
    /// </summary>
    [Fact]
    public async Task 任务_每条都出声_限速器播报也转发()
    {
        var detail = new FakeDetail();
        detail.OnCall = n => { if (n == 5) detail.RaiseStatus("仍在主动暂停中，预计还需 600 秒恢复（不是卡死）"); };
        var task = new AnnouncementTask(Orchestrator(23, detail), detail);

        var beats = new List<int>();
        var logged = new List<string>();
        task.OnProgress += p => { beats.Add(detail.Calls); if (!p.Quiet) logged.Add(p.Text); };

        var r = await task.RunAsync(new TaskRunArgs(Keywords: ["中标"]), CancellationToken.None);

        Assert.Equal(TaskState.Completed, r.State);
        Assert.Contains(logged, t => t.Contains("仍在主动暂停中"));
        var gaps = beats.Zip(beats.Skip(1), (a, b) => b - a);
        Assert.All(gaps, g => Assert.True(g <= 1, $"两次出声之间隔了 {g} 条详情"));
    }

    // ─────────────────── 脚手架 ───────────────────

    private AnnouncementFetchOrchestrator Orchestrator(int hits, FakeDetail detail)
        => new(new FakeSearch(hits), detail, _repo);

    private static OrderWinAnnouncement Row(string code, string? content,
        string? art = null, double? amount = null, DateTime? date = null) => new()
    {
        Code = code, Name = "票", Title = "关于签订重大合同的公告", PublishDate = date ?? Day,
        Keyword = "中标", ArtCode = art, Content = content, TotalAmountYuan = amount,
        Source = "test", FetchedAt = new DateTime(2026, 12, 1),
    };

    /// <summary>不管搜哪个关键词都给同一批命中：600000 起连号、标题和日期跟 <see cref="Row"/> 一致。</summary>
    private sealed class FakeSearch(int hits, DateTime? at = null) : IAnnouncementSearchProvider
    {
        public Task<List<AnnouncementSearchHit>> SearchAsync(
            string keyword, DateOnly start, DateOnly end,
            IProgress<string>? progress = null, CancellationToken ct = default)
            => Task.FromResult(Enumerable.Range(0, hits)
                .Select(i => new AnnouncementSearchHit((600000 + i).ToString(), "票",
                    "关于签订重大合同的公告", at ?? Day, null))
                .ToList());
    }

    private sealed class FakeDetail : IAnnouncementDetailFetcher
    {
        public event Action<string>? OnStatus;
        public void RaiseStatus(string m) => OnStatus?.Invoke(m);

        public int Calls;
        public readonly List<string> Codes = [];
        public Action<int>? OnCall;

        public Task<string?> FetchContentAsync(string artCode, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public Task<(string ArtCode, string Content)?> FetchDetailAsync(
            string code, string title, DateOnly approxDate, CancellationToken ct = default)
        {
            Calls++;
            Codes.Add(code);
            OnCall?.Invoke(Calls);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<(string, string)?>(($"AN{code}", "合同金额合计 1 亿元"));
        }
    }
}
