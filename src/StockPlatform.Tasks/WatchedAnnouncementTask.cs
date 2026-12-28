using System.Runtime.CompilerServices;
using StockPlatform.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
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
/// </summary>
public sealed class WatchedAnnouncementTask(
    IStockAnnouncementProvider provider, IStockAnnouncementRepository repository,
    Func<IReadOnlyCollection<string>> watchedCodes, Func<DateTime>? clock = null)
    : FetchTaskBase<StockAnnouncementBatch>
{
    public const int LookbackDays = 7;
    public const int BackfillDays = 90;
    public const int AheadDays = 3;

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.Now);
    private readonly List<string> _errors = [];
    private int _codes, _codesOk, _rows, _added;

    public override FetchActionId Id => FetchActionId.FetchWatchedAnnouncements;

    protected override async IAsyncEnumerable<IReadOnlyList<StockAnnouncementBatch>> FetchAsync(
        TaskRunArgs args, [EnumeratorCancellation] CancellationToken ct)
    {
        _errors.Clear();
        _codes = _codesOk = _rows = _added = 0;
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
                rows = await provider.QueryAsync(chunk.Select(c => (c, orgs[c])).ToList(), from, today.AddDays(AheadDays), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _errors.Add($"自选公告：第 {i + 1}/{batches.Count} 批 {chunk.Length} 只没抓到（{string.Join("、", chunk.Take(5))}"
                          + $"{(chunk.Length > 5 ? "…" : "")}）：{ex.Message}");
            }
            if (rows is null) continue;
            Report($"自选公告：{chunk.Length} 只、{from:MM-dd} 起{(backfill ? "（首次回补）" : "")}，{rows.Count} 条",
                   i + 1, batches.Count);
            yield return [new StockAnnouncementBatch(chunk, from, backfill, rows)];
        }
    }

    /// <summary>这只票这一轮从哪天抓起、算不算回补。</summary>
    internal static (DateOnly From, bool Backfill) WindowOf(AnnouncementFetchState? state, DateOnly today, bool all)
    {
        if (all || state is null) return (today.AddDays(-BackfillDays), true);
        var regular = today.AddDays(-LookbackDays);
        var resume = DateOnly.FromDateTime(state.LastOkAt).AddDays(-1);
        return (resume < regular ? resume : regular, false);
    }

    protected override Task SaveBatchAsync(IReadOnlyList<StockAnnouncementBatch> batch, CancellationToken ct)
        => Task.Run(() =>
        {
            lock (SqliteWriteGate.Local)
                foreach (var b in batch)
                {
                    _added += repository.Save(b, _clock());
                    _rows += b.Rows.Count;
                    _codesOk += b.Codes.Count;
                }
        }, ct);

    protected override Task<TaskRunResult?> OnCompletedAsync(TaskRunStats stats, TaskRunArgs args, CancellationToken ct)
    {
        var summary = $"{_codesOk}/{_codes} 只票抓到，共 {_rows} 条、新增 {_added} 条";
        if (_codes > 0) Report($"自选公告完成：{summary}，用时 {ElapsedText.Format(stats.Elapsed)}。");
        foreach (var e in _errors) Report("　⚠ " + e);
        return Task.FromResult<TaskRunResult?>(_errors.Count > 0
            ? new TaskRunResult(TaskState.Failed, _errors.ToList(), Progress: summary)
            : TaskRunResult.Ok(nothingToDo: _codesOk == 0, progress: summary));
    }
}
