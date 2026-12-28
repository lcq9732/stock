using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using StockPlatform.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;
using StockPlatform.Scheduling;
using StockPlatform.Scheduling.Tasks;

namespace StockPlatform.Tasks;

/// <summary>
/// 【国际政策摘要】（2026-12-28，见 doc/premarket-plan-design.md §12）——把上个交易日收盘以来的快讯交给 AI 挑 5~10 条。
/// 怎么调 AI 由 <see cref="IAiClient"/> 决定，这里不认具体是哪一家。
///
/// 同一个收盘之后再跑：只给它上次之后新入库的，加上上次选中的那几条，出一份合并后的新名单，不重复付费。
/// 失败也记一行：页面要能说出"为什么没有"。
/// </summary>
public sealed class NewsDigestTask(
    IAiClient ai, INewsDigestRepository repository,
    Func<IReadOnlyCollection<string>> watchedCodes,
    Func<DateOnly, DateOnly, IReadOnlyList<DateOnly>> tradingDays, Func<DateTime>? clock = null)
    : FetchTaskBase<NewsDigest>
{
    /// <summary>一天最多真的调几次，防止排错了计划反复调。</summary>
    internal const int MaxCallsPerDay = 4;
    /// <summary>一次最多给多少条，超过只留最新的（长假前后）。</summary>
    internal const int MaxFlashes = 1500;

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.Now);
    private TaskRunResult? _result;

    public override FetchActionId Id => FetchActionId.StepNewsDigest;

    protected override async IAsyncEnumerable<IReadOnlyList<NewsDigest>> FetchAsync(
        TaskRunArgs args, [EnumeratorCancellation] CancellationToken ct)
    {
        _result = null;
        var now = _clock();
        var today = DateOnly.FromDateTime(now);
        await Task.Run(repository.EnsureSchema, ct);

        var from = PremarketPlanComposer.LastClose(await Task.Run(() => tradingDays(today.AddDays(-30), today), ct), now);
        if (from is not { } windowFrom)
        {
            _result = Failed("交易日历是空的或过期了，先跑【交易日历】");
            yield break;
        }

        var previous = await Task.Run(repository.ReadLatestOk, ct);
        if (previous?.WindowFrom != windowFrom) previous = null;   // 上一份是别的交易日的，从头来
        var (fresh, seenTo) = await Task.Run(() => repository.ReadFlashes(windowFrom, previous?.SeenTo), ct);
        var kept = NewsPrefilter.Apply(fresh);
        if (kept.Count == 0 || seenTo is not { } seen)
        {
            _result = previous is null
                ? Failed($"{windowFrom:MM-dd HH:mm} 收盘以来一条快讯都没有，先跑【财经快讯】")
                : TaskRunResult.Ok(nothingToDo: true, progress: "上次摘要之后没有新的快讯");
            yield break;
        }
        if (await Task.Run(() => repository.CountConsumed(today), ct) >= MaxCallsPerDay)
        {
            _result = TaskRunResult.Ok(nothingToDo: true, progress: $"今天已经调了 {MaxCallsPerDay} 次 AI，不再调");
            yield break;
        }

        var picked = previous?.Items.SelectMany(i => i.FlashIds).ToHashSet(StringComparer.Ordinal) ?? [];
        var old = await Task.Run(() => repository.ReadFlashes(picked), ct);
        var flashes = old.Concat(kept.TakeLast(MaxFlashes)).DistinctBy(f => f.Id)
            .OrderBy(f => f.PublishTime).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
        var boards = (await Task.Run(() => repository.ReadBoards(watchedCodes()), ct)).Values
            .SelectMany(b => b).Distinct().OrderBy(b => b, StringComparer.Ordinal).ToList();

        Report($"{windowFrom:MM-dd HH:mm} 以来新快讯 {fresh.Count} 条，去掉公司公告和行情播报剩 {kept.Count} 条，交给 {ai.Name}…");
        NewsDigest digest;
        try
        {
            var reply = await AskAsync(NewsDigestBuilder.BuildRequest(flashes, picked, boards), ct);
            var error = (string?)null;
            IReadOnlyList<NewsDigestItem> items = [];
            int dropped = 0, retitled = 0;
            try { (items, dropped, retitled) = NewsDigestBuilder.Check(reply.Json, flashes, boards); }
            catch (JsonException ex) { error = $"{ai.Name} 的回话格式不对：{ex.Message}"; }
            if (error is null && items.Count == 0) error = $"{ai.Name} 没有给出一条能用的（{dropped} 条的编号对不上）";
            digest = new NewsDigest(now, windowFrom, seen, error, true, ai.Name, reply.Model, flashes.Count,
                reply.InputTokens, reply.OutputTokens, reply.CostUsd, items);

            var summary = $"从 {flashes.Count} 条里选出 {items.Count} 条"
                + (dropped > 0 ? $"，{dropped} 条编号对不上已丢掉" : "") + (retitled > 0 ? $"，{retitled} 条数字对不上改用原标题" : "")
                + $"；{reply.Model}，输入 {reply.InputTokens:N0}、输出 {reply.OutputTokens:N0}"
                + (reply.CostUsd is { } usd ? $"，折算 {usd:0.00} 美元" : "");
            _result = error is null ? TaskRunResult.Ok(progress: summary) : Failed(error);
        }
        catch (AiException ex)
        {
            digest = new NewsDigest(now, windowFrom, seen, ex.Message, ex.Consumed, ai.Name, "", flashes.Count, 0, 0, null, []);
            _result = Failed(ex.Message);
        }
        yield return [digest];
    }

    /// <summary>等 AI 的时候每 30 秒报一声，不然看门狗会以为卡住了。</summary>
    private async Task<AiReply> AskAsync(AiRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var asking = Task.Run(() => ai.AskAsync(request, ct), ct);
        while (await Task.WhenAny(asking, Task.Delay(TimeSpan.FromSeconds(30), ct)) != asking && !ct.IsCancellationRequested)
            ReportQuiet($"等 {ai.Name} 回话，已 {sw.Elapsed.TotalSeconds:0} 秒");
        return await asking;
    }

    private static TaskRunResult Failed(string error) => new(TaskState.Failed, ["国际政策摘要：" + error]);

    protected override Task SaveBatchAsync(IReadOnlyList<NewsDigest> batch, CancellationToken ct)
        => Task.Run(() => { lock (SqliteWriteGate.Local) foreach (var d in batch) repository.Save(d); }, ct);

    protected override Task<TaskRunResult?> OnCompletedAsync(TaskRunStats stats, TaskRunArgs args, CancellationToken ct)
    {
        if (_result?.Progress is { } p) Report("国际政策摘要完成：" + p);
        foreach (var e in _result?.Errors ?? []) Report("　⚠ " + e);
        return Task.FromResult(_result);
    }
}
