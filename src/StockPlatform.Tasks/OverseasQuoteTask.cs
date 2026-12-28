using System.Runtime.CompilerServices;
using StockPlatform.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Services;
using StockPlatform.Scheduling;
using StockPlatform.Scheduling.Tasks;

namespace StockPlatform.Tasks;

/// <summary>
/// 【外盘行情】（2026-12-28，见 doc/premarket-plan-design.md §3.2）——美股、港股几个指数和半导体龙头的
/// 最新一个当地交易日，一个请求。**早上开盘前跑才有意义**：那时美股刚收盘。
/// 少一个标的就整项记失败并点名（拿到的照存），免得页面上悄悄少一格。
/// </summary>
public sealed class OverseasQuoteTask(IOverseasQuoteProvider provider, IOverseasQuoteRepository repository)
    : FetchTaskBase<OverseasQuote>
{
    private IReadOnlyList<OverseasQuote> _got = [];

    public override FetchActionId Id => FetchActionId.FetchOverseasQuote;

    protected override async IAsyncEnumerable<IReadOnlyList<OverseasQuote>> FetchAsync(
        TaskRunArgs args, [EnumeratorCancellation] CancellationToken ct)
    {
        _got = [];
        await Task.Run(repository.EnsureSchema, ct);
        using var _ = ForwardStatus(h => provider.OnStatus += h, h => provider.OnStatus -= h);
        _got = await provider.FetchAsync(ct);
        if (_got.Count > 0) yield return _got;
    }

    protected override Task SaveBatchAsync(IReadOnlyList<OverseasQuote> batch, CancellationToken ct)
        => Task.Run(() => { lock (SqliteWriteGate.Local) repository.Upsert(batch); }, ct);

    protected override Task<TaskRunResult?> OnCompletedAsync(TaskRunStats stats, TaskRunArgs args, CancellationToken ct)
    {
        var summary = $"{_got.Count}/{OverseasMarketCatalog.All.Count} 个标的";
        Report($"外盘行情完成：{summary}——" + string.Join("，", _got.Select(q =>
            $"{q.Name} {q.ChangePct:+0.00;-0.00;0.00}%（{q.TradeDate:MM-dd}{(q.IsFinal ? "" : " 盘中")}）")));

        var missing = OverseasMarketCatalog.All.Where(e => _got.All(q => q.Symbol != e.Symbol)).Select(e => e.Name).ToList();
        if (missing.Count == 0) return Task.FromResult<TaskRunResult?>(TaskRunResult.Ok(progress: summary));
        var error = $"外盘行情：{string.Join("、", missing)} 没拿到";
        Report("　⚠ " + error);
        return Task.FromResult<TaskRunResult?>(new TaskRunResult(TaskState.Failed, [error], Progress: summary));
    }
}
