using System.Runtime.CompilerServices;
using StockPlatform.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Scheduling;
using StockPlatform.Scheduling.Tasks;

namespace StockPlatform.Tasks;

/// <summary>
/// 【财经快讯】（2026-12-28，见 doc/premarket-plan-design.md §12.3）——东财 7×24 快讯和国务院最新政策，全部入库，不用 AI。
/// 从上次抓到的地方接着抓；第一次往回抓 4 天。一个来源失败不影响另一个，失败的点名。
/// </summary>
public sealed class NewsFlashTask(
    IReadOnlyList<INewsFlashProvider> providers, INewsFlashRepository repository, Func<DateTime>? clock = null)
    : FetchTaskBase<NewsFlash>
{
    internal static readonly TimeSpan FirstLookback = TimeSpan.FromDays(4);
    /// <summary>往回多抓一点：快讯偶尔会晚几分钟才上，时间却写的是原来的。</summary>
    internal static readonly TimeSpan Overlap = TimeSpan.FromMinutes(30);

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.Now);
    private readonly List<string> _errors = [], _parts = [];
    private int _added;

    public override FetchActionId Id => FetchActionId.FetchNewsFlash;

    protected override async IAsyncEnumerable<IReadOnlyList<NewsFlash>> FetchAsync(
        TaskRunArgs args, [EnumeratorCancellation] CancellationToken ct)
    {
        _errors.Clear();
        _parts.Clear();
        await Task.Run(repository.EnsureSchema, ct);
        foreach (var p in providers)
        {
            using var _ = ForwardStatus(h => p.OnStatus += h, h => p.OnStatus -= h);
            var last = await Task.Run(() => repository.LatestPublishTime(p.Source), ct);
            var since = last is { } t ? t - Overlap : _clock() - FirstLookback;
            IReadOnlyList<NewsFlash>? rows = null;
            try
            {
                Report($"{p.DisplayName}：取 {since:MM-dd HH:mm} 以来的");
                (rows, var gap) = await p.FetchSinceAsync(since, ct);
                if (gap is not null) _errors.Add(gap);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _errors.Add($"{p.DisplayName}没抓到：{ex.Message}");
            }
            if (rows is not { Count: > 0 }) continue;
            _added = 0;
            yield return rows;
            _parts.Add($"{p.DisplayName}新增 {_added} 条");
        }
    }

    protected override Task SaveBatchAsync(IReadOnlyList<NewsFlash> batch, CancellationToken ct)
        => Task.Run(() => { lock (SqliteWriteGate.Local) _added = repository.Save(batch, _clock()); }, ct);

    protected override Task<TaskRunResult?> OnCompletedAsync(TaskRunStats stats, TaskRunArgs args, CancellationToken ct)
    {
        var summary = _parts.Count > 0 ? string.Join("，", _parts) : "一条都没抓到";
        Report($"财经快讯完成：{summary}");
        foreach (var e in _errors) Report("　⚠ " + e);
        return Task.FromResult<TaskRunResult?>(_errors.Count == 0
            ? TaskRunResult.Ok(progress: summary)
            : new TaskRunResult(TaskState.Failed, _errors.ToList(), Progress: summary));
    }
}
