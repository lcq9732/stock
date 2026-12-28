using System.Runtime.CompilerServices;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;

namespace StockPlatform.Tasks;

/// <summary>
/// 【自选公告】的尾巴：下载减持计划、股东会通知的原文，抠出日期（2026-12-28，见 doc/premarket-plan-design.md §11.2）。
///
/// · 库里已有原文、只是规则升级了的，本地重抠，不发请求；
/// · 下载失败的不落任何东西，下一轮自然又在待办里；
/// · 连着失败 <see cref="GiveUpAfter"/> 份就停——多半断网了，没必要把剩下的挨个试一遍。
/// </summary>
/// <param name="tradingDays">[从, 到] 之间的交易日，升序。</param>
public sealed class AnnouncementTextStep(
    IAnnouncementTextProvider provider, IAnnouncementTextRepository repository,
    Func<DateOnly, DateOnly, IReadOnlyList<DateOnly>> tradingDays)
{
    private const int GiveUpAfter = 3;

    public int Done { get; private set; }
    public int Unread { get; private set; }
    public List<string> Errors { get; } = [];

    public void Save(AnnouncementText item, DateTime at) => repository.Save(item, at);

    /// <param name="onItem">每处理完一份报一次（第几份，共几份）——几十秒没动静会被看门狗当成卡死。</param>
    public async IAsyncEnumerable<AnnouncementText> RunAsync(
        IReadOnlyCollection<string> codes, DateOnly today, Action<int, int> onItem,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Done = Unread = 0;
        Errors.Clear();
        var (todos, days) = await Task.Run(() =>
            (repository.GetTodos(codes, today),
             tradingDays(today.AddDays(-AnnouncementSchedule.ReductionLookbackDays - 30), today.AddDays(90))), ct);

        int failed = 0, inARow = 0;
        string? firstError = null;
        for (int i = 0; i < todos.Count; i++)
        {
            var t = todos[i];
            var text = t.Text;
            if (text is null)
            {
                if (inARow >= GiveUpAfter) { failed++; continue; }
                try
                {
                    text = t.Url is null ? "" : await provider.FetchTextAsync(t.Url, ct);
                    inARow = 0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    inARow++;
                    firstError ??= $"{t.Code}《{t.Title}》：{ex.Message}";
                }
                onItem(i + 1, todos.Count);
                if (text is null) continue;
            }
            var dates = AnnouncementDateExtractor.Extract(t.Kind, text, t.PublishDate, days);
            Done++;
            if (dates.Count == 0) Unread++;
            yield return new AnnouncementText(t.Id, t.Code, t.Kind, text, AnnouncementDateExtractor.Version, dates);
        }
        if (failed > 0) Errors.Add($"自选公告：{failed} 份减持或股东会公告的原文没下载到，下一轮再试。第一份是 {firstError}");
    }
}
