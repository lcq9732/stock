using StockPlatform.Logic.Models;

namespace StockPlatform.Logic.Services;

/// <summary>
/// 把减持计划、股东会通知排成日程（2026-12-28，见 doc/premarket-plan-design.md §11.5）。纯计算。
///
/// 两条规矩：读不出来的也要列一行说清楚，不能悄悄没了；减持结束的公告出来以后**窗口不撤**、只加注——
/// 一份计划常有几个股东，一个人减完不代表都减完。
/// </summary>
public static class AnnouncementSchedule
{
    /// <summary>
    /// 减持计划往回看多少天。公告后等 15~30 个交易日、再减 3 个月，前后约 4 个半月，150 天盖得住。
    /// 【自选公告】的减持回补也用这个数。
    /// </summary>
    public const int ReductionLookbackDays = 150;

    /// <summary>股东会通知往回看多少天（年度股东会提前 20 天通知，留足余量）。</summary>
    public const int MeetingLookbackDays = 60;

    /// <summary>减持窗口提前几天算"有事"。</summary>
    public const int ReductionSoonDays = 3;

    /// <summary>这条公告的原文现在还用不用得上——太旧的不去下载。</summary>
    public static bool StillMatters(AnnouncementDateKind kind, DateOnly publish, DateOnly today) =>
        publish >= today.AddDays(-(kind == AnnouncementDateKind.ReductionPlan ? ReductionLookbackDays : MeetingLookbackDays));

    /// <param name="rows">这只票的公告，至少要有最近 <see cref="ReductionLookbackDays"/> 天的。</param>
    public static IReadOnlyList<UpcomingEvent> Build(IReadOnlyList<DatedAnnouncement> rows, DateOnly today)
    {
        var list = new List<UpcomingEvent>();
        var plans = new Dictionary<(DateOnly, DateOnly), (DatedAnnouncement Row, AnnouncementDates Dates)>();

        foreach (var r in rows.OrderBy(r => r.PublishDate).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            if (AnnouncementDateExtractor.KindOf(r.Title) is not { } kind || !StillMatters(kind, r.PublishDate, today)) continue;
            if (kind == AnnouncementDateKind.ShareholderMeeting) { AddMeeting(r); continue; }

            if (r.Dates is not { Count: > 0 })
                list.Add(new(r.PublishDate, $"有减持计划（{r.PublishDate:MM-dd} 公告），{Unread(r)}{Ended(r)}", r.Url, Pinned: true));
            else
                foreach (var d in r.Dates.Where(d => d.End >= today))
                    // 同一窗口公告发了两遍（更正、再次披露）的只留一条，比例取大的那条
                    if (!plans.TryGetValue((d.Start, d.End), out var old) || (d.MaxPct ?? 0) >= (old.Dates.MaxPct ?? 0))
                        plans[(d.Start, d.End)] = (r, d);
        }

        foreach (var (r, d) in plans.Values)
        {
            var about = d.IsEstimated ? "约 " : "";
            var most = d.MaxPct is { } p ? $"，最大一笔不超过 {p:0.####}%" : "";
            if (d.Start > today)
                list.Add(new(d.Start, $"减持窗口开始（{about}{d.Start:MM-dd} 至 {d.End:MM-dd}）{most}{Ended(r)}", r.Url,
                             // 长假夹在中间时开始日会超出 30 天，也要列出来
                             Pinned: d.Start > today.AddDays(PremarketPlanComposer.UpcomingDays))
                         { SoonWithin = ReductionSoonDays });
            else
                list.Add(new(d.Start, $"减持窗口中：{about}{d.Start:MM-dd} 至 {d.End:MM-dd}{most}{Ended(r)}", r.Url, Pinned: true));
        }
        return list.Distinct().OrderBy(e => !e.Pinned).ThenBy(e => e.Date).ToList();

        void AddMeeting(DatedAnnouncement r)
        {
            var name = r.Title.Contains("年度股东", StringComparison.Ordinal) ? "年度股东会" : "临时股东会";
            if (r.Dates is not { Count: > 0 })
            {
                // 会多半在通知后 15~20 天开，过了 30 天还读不出来就不必再提醒
                if (r.PublishDate >= today.AddDays(-30))
                    list.Add(new(r.PublishDate, $"有{name}通知（{r.PublishDate:MM-dd} 公告），{Unread(r)}", r.Url, Pinned: true));
                return;
            }
            var d = r.Dates[0];
            var changed = rows.Any(o => AnnouncementDateExtractor.IsMeetingChange(o.Title)
                                        && o.PublishDate >= r.PublishDate && o.PublishDate <= d.Start)
                ? "（之后有延期或取消的公告，看原文）" : "";
            if (d.RecordDate is { } rec && rec >= today) list.Add(new(rec, $"股权登记日（{name}）{changed}", r.Url));
            if (d.Start >= today) list.Add(new(d.Start, name + changed, r.Url));
        }

        string Ended(DatedAnnouncement plan) =>
            rows.Where(o => o.PublishDate >= plan.PublishDate && AnnouncementDateExtractor.IsReductionEnd(o.Title))
                .OrderBy(o => o.PublishDate).LastOrDefault() is { } end ? $"；{end.PublishDate:MM-dd} 已有减持结果公告" : "";
    }

    private static string Unread(DatedAnnouncement r) => r.Dates is null ? "原文还没下载到" : "日期没读出来，看原文";
}
