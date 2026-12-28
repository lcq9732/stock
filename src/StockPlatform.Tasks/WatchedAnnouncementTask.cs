using System.Runtime.CompilerServices;
using StockPlatform.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;
using StockPlatform.Scheduling;
using StockPlatform.Scheduling.Tasks;

namespace StockPlatform.Tasks;

/// <summary>
/// 【自选公告】（2026-12-28，见 doc/premarket-plan-design.md §3.1）——自选、主动仓、底仓里那些票的**全部**公告，
/// 给分析程序的【盘前策略】页用。
///
/// ════ 每只票抓多久 ════
/// · 第一次进名单（或「首次整段回补」）：回补 <see cref="BackfillDays"/> 天；
/// · 平时：回看 <see cref="LookbackDays"/> 天；程序停了更久的话，从上次抓成功的前一天接上，不留空档。
/// 结束日往后放 <see cref="AheadDays"/> 天——晚上发的公告日期会记成下一天，周五晚上的可能记到周一。
///
/// ════ 一批失败不拖累别的批 ════
/// 一批＝同一起始日的最多 30 只票。哪批失败就点名报出来、整项记失败，其余照存；
/// 失败的票水位不动，下一轮自己接上，页面上也看得到它们"没抓到"。
///
/// ════ 减持和股东会要多做两步（§11）════
/// ① 减持窗口从公告到结束要四个多月，90 天补不到——每只票另外按标题"减持"回补一次
///    <see cref="AnnouncementSchedule.ReductionLookbackDays"/> 天，记在 reduction_from，补过就不再补；
/// ② 减持计划、股东会通知的原文下载下来抠日期，见 <see cref="AnnouncementTextStep"/>。
/// 这两步失败都不影响公告本身入库。
/// </summary>
public sealed class WatchedAnnouncementTask(
    IStockAnnouncementProvider provider, IStockAnnouncementRepository repository,
    AnnouncementTextStep texts, Func<IReadOnlyCollection<string>> watchedCodes, Func<DateTime>? clock = null)
    : FetchTaskBase<WatchedAnnouncementTask.Work>
{
    /// <summary>交去落库的一份活：一批公告，或一份原文。</summary>
    public sealed record Work(StockAnnouncementBatch? Batch, AnnouncementText? Text);

    public const int LookbackDays = 7;
    public const int BackfillDays = 90;
    public const int AheadDays = 3;

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.Now);
    private readonly List<string> _errors = [];
    private int _codes, _codesOk, _rows, _added, _reductions;

    public override FetchActionId Id => FetchActionId.FetchWatchedAnnouncements;

    protected override async IAsyncEnumerable<IReadOnlyList<Work>> FetchAsync(
        TaskRunArgs args, [EnumeratorCancellation] CancellationToken ct)
    {
        _errors.Clear();
        _codes = _codesOk = _rows = _added = _reductions = 0;
        var today = DateOnly.FromDateTime(_clock());

        var (codes, states) = await Task.Run(() =>
        {
            repository.EnsureSchema();
            return (watchedCodes().Distinct().Order(StringComparer.Ordinal).ToList(), repository.GetStates());
        }, ct);
        _codes = codes.Count;
        if (codes.Count == 0)
        {
            Report("自选公告：自选、主动仓、底仓里都没有票，没有可抓的。");
            yield break;
        }

        using var _ = ForwardStatus(h => provider.OnStatus += h, h => provider.OnStatus -= h);
        Report($"自选公告：{codes.Count} 只票，先取巨潮的机构号…");
        var orgs = await provider.GetOrgIdsAsync(ct);
        var unknown = codes.Where(c => !orgs.ContainsKey(c)).ToList();
        if (unknown.Count > 0)
            Report($"　⚠ 巨潮名单里没有这 {unknown.Count} 只（ETF 或已退市的常见），抓不了：{string.Join("、", unknown)}");

        bool all = args.Mode.HasFlag(FetchMode.FirstBackfill);
        var batches = codes.Where(orgs.ContainsKey)
            .Select(c => (Code: c, Window: WindowOf(states.GetValueOrDefault(c), today, all)))
            .GroupBy(x => x.Window)
            .OrderBy(g => g.Key.From)
            .SelectMany(g => g.Select(x => x.Code).Chunk(provider.MaxStocksPerQuery)
                              .Select(chunk => (Codes: chunk, g.Key.From, g.Key.Backfill)))
            .ToList();

        for (int i = 0; i < batches.Count; i++)
        {
            var (chunk, from, backfill) = batches[i];
            IReadOnlyList<StockAnnouncement>? rows = null;
            try
            {
                rows = await provider.QueryAsync(chunk.Select(c => (c, orgs[c])).ToList(), from, today.AddDays(AheadDays), null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _errors.Add($"自选公告：第 {i + 1}/{batches.Count} 批 {chunk.Length} 只没抓到（{string.Join("、", chunk.Take(5))}"
                          + $"{(chunk.Length > 5 ? "…" : "")}）：{ex.Message}");
            }
            if (rows is null) continue;
            Report($"自选公告：{chunk.Length} 只、{from:MM-dd} 起{(backfill ? "（首次回补）" : "")}，{rows.Count} 条",
                   i + 1, batches.Count);
            yield return [new(new StockAnnouncementBatch(chunk, from, backfill, rows), null)];
        }

        // ── 减持另外多补一段 ──（只补已经抓成过的票：水位那一行得先有）
        var known = codes.Where(orgs.ContainsKey).ToList();
        var reductionFrom = today.AddDays(-AnnouncementSchedule.ReductionLookbackDays);
        var fresh = await Task.Run(repository.GetStates, ct);
        foreach (var chunk in known.Where(c => fresh.TryGetValue(c, out var s) && (all || s.ReductionFrom is null))
                                   .Chunk(provider.MaxStocksPerQuery))
        {
            IReadOnlyList<StockAnnouncement>? rows = null;
            try
            {
                rows = await provider.QueryAsync(chunk.Select(c => (c, orgs[c])).ToList(), reductionFrom, today.AddDays(AheadDays), "减持", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _errors.Add($"自选公告：{chunk.Length} 只票的减持公告没补成（{string.Join("、", chunk.Take(5))}"
                          + $"{(chunk.Length > 5 ? "…" : "")}）：{ex.Message}");
            }
            if (rows is null) continue;
            Report($"自选公告：{chunk.Length} 只票回补 {reductionFrom:MM-dd} 起的减持公告，{rows.Count} 条");
            yield return [new(new StockAnnouncementBatch(chunk, reductionFrom, true, rows, ReductionOnly: true), null)];
        }

        // ── 减持计划、股东会通知：下原文、抠日期 ──
        await foreach (var text in texts.RunAsync(known, today, (i, n) =>
                       {
                           if (i == 1 || i % 20 == 0 || i == n) Report($"自选公告：读减持、股东会原文 {i}/{n}", i, n);
                           else ReportQuiet($"原文 {i}/{n}", i, n);
                       }, ct))
            yield return [new(null, text)];
        _errors.AddRange(texts.Errors);
    }

    /// <summary>这只票这一轮从哪天抓起、算不算回补。</summary>
    internal static (DateOnly From, bool Backfill) WindowOf(AnnouncementFetchState? state, DateOnly today, bool all)
    {
        if (all || state is null) return (today.AddDays(-BackfillDays), true);
        var regular = today.AddDays(-LookbackDays);
        var resume = DateOnly.FromDateTime(state.LastOkAt).AddDays(-1);
        return (resume < regular ? resume : regular, false);
    }

    protected override Task SaveBatchAsync(IReadOnlyList<Work> batch, CancellationToken ct)
        => Task.Run(() =>
        {
            lock (SqliteWriteGate.Local)
                foreach (var w in batch)
                {
                    if (w.Text is { } text) texts.Save(text, _clock());
                    if (w.Batch is not { } b) continue;
                    int added = repository.Save(b, _clock());
                    // 补的那段单独记：混进去会出现"新增比总数还多"
                    if (b.ReductionOnly) { _reductions += added; continue; }
                    _added += added;
                    _rows += b.Rows.Count;
                    _codesOk += b.Codes.Count;
                }
        }, ct);

    protected override Task<TaskRunResult?> OnCompletedAsync(TaskRunStats stats, TaskRunArgs args, CancellationToken ct)
    {
        var summary = $"{_codesOk}/{_codes} 只票抓到，共 {_rows} 条、新增 {_added} 条"
                    + (_reductions > 0 ? $"；另外补了 {_reductions} 条更早的减持公告" : "")
                    + (texts.Done > 0 ? $"；读了 {texts.Done} 份减持、股东会原文" + (texts.Unread > 0 ? $"（{texts.Unread} 份没读出日期）" : "") : "");
        if (_codes > 0) Report($"自选公告完成：{summary}，用时 {ElapsedText.Format(stats.Elapsed)}。");
        foreach (var e in _errors) Report("　⚠ " + e);
        return Task.FromResult<TaskRunResult?>(_errors.Count > 0
            ? new TaskRunResult(TaskState.Failed, _errors.ToList(), Progress: summary)
            : TaskRunResult.Ok(nothingToDo: _codesOk == 0, progress: summary));
    }
}
