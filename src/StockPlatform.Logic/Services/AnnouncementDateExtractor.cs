using System.Globalization;
using System.Text.RegularExpressions;
using StockPlatform.Logic.Models;

namespace StockPlatform.Logic.Services;

/// <summary>
/// 从公告标题认出"减持计划""股东会通知"，从正文抠出日期（2026-12-28，见 doc/premarket-plan-design.md §11）。
/// 纯计算。规则拿 225 份真实公告核过；**读不出来就返回空，绝不猜**。
///
/// 改了规则要把 <see cref="Version"/> 加一，库里的旧原文下一轮会自动重抠。
/// </summary>
public static partial class AnnouncementDateExtractor
{
    public const int Version = 1;

    /// <summary>减持窗口最长多少天。规定不超过 3 个月，放宽一倍；再长的多半认错了。</summary>
    private const int MaxWindowDays = 200;

    // ─────────────────── 标题 ───────────────────

    public static AnnouncementDateKind? KindOf(string title)
    {
        if (IsMeetingTitle(title) && title.Contains("召开", StringComparison.Ordinal) && title.Contains("通知", StringComparison.Ordinal)
            && !Has(title, "取消", "延期", "决议", "法律意见", "资料", "提示性"))
            return AnnouncementDateKind.ShareholderMeeting;

        if (title.Contains("减持", StringComparison.Ordinal) && Has(title, "预披露", "计划公告", "计划的公告")
            && !IsReductionEnd(title) && !Has(title, "不减持", "承诺", "进展", "触及", "过半", "法律意见", "核查意见"))
            return AnnouncementDateKind.ReductionPlan;
        return null;
    }

    /// <summary>减持结束类公告（完成、届满、终止、结果）。</summary>
    public static bool IsReductionEnd(string title) =>
        title.Contains("减持", StringComparison.Ordinal)
        && Has(title, "完毕", "完成", "届满", "终止", "结果", "实施情况");

    /// <summary>股东会改期或取消。只取消某个议案的不算——会照开。</summary>
    public static bool IsMeetingChange(string title) =>
        IsMeetingTitle(title) && Has(title, "延期", "取消") && !Has(title, "提案", "议案");

    private static bool IsMeetingTitle(string title) => Has(title, "股东会", "股东大会");

    // ─────────────────── 正文 ───────────────────

    /// <param name="text">PDF 转出来的文字，换行和空格不用先处理。</param>
    /// <param name="publishDate">公告日期。起始日早于它的区间一律不要——沪市的减持公告里还附着过去 12 个月的减持记录。</param>
    /// <param name="tradingDays">交易日，升序；只在正文没写明起止日时用来推算。</param>
    public static IReadOnlyList<AnnouncementDates> Extract(
        AnnouncementDateKind kind, string text, DateOnly publishDate, IReadOnlyList<DateOnly> tradingDays)
    {
        var x = Blank().Replace(text, "");   // PDF 的断行会把日期劈成两半，先全部接起来
        return kind == AnnouncementDateKind.ShareholderMeeting
            ? Meeting(x, publishDate) is { } m ? [m] : []
            : Reduction(x, publishDate, tradingDays);
    }

    private static AnnouncementDates? Meeting(string x, DateOnly publish)
    {
        DateOnly? day = null;
        foreach (Match m in MeetingDay().Matches(x))
            if ((day = Date(m, 1)) is not null) break;
        if (day is not { } d || d <= publish || d > publish.AddDays(90)) return null;

        // 正文"股权登记日：…"；沪市常写成表格，日期跟在"A股 600519 贵州茅台"后面
        DateOnly? record = null;
        foreach (var regex in new[] { RecordDay(), RecordRow() })
        {
            foreach (Match m in regex.Matches(x))
                if (Date(m, 1) is { } r && r < d && r >= publish) { record = r; break; }
            if (record is not null) break;
        }
        return new AnnouncementDates(d, d, record);
    }

    private static List<AnnouncementDates> Reduction(string x, DateOnly publish, IReadOnlyList<DateOnly> tradingDays)
    {
        var pct = MaxPct(x);
        var found = new SortedSet<(DateOnly, DateOnly)>();
        foreach (Match m in DayRange().Matches(x))
        {
            if (Date(m, 1) is not { } a) continue;
            var year = m.Groups[4].Success ? m.Groups[4].Value : m.Groups[1].Value;
            if (Date(year, m.Groups[5].Value, m.Groups[6].Value) is not { } b) continue;
            if (a >= publish && b > a && b.DayNumber - a.DayNumber <= MaxWindowDays) found.Add((a, b));
        }
        if (found.Count > 0) return found.Select(w => new AnnouncementDates(w.Item1, w.Item2, null, pct)).ToList();

        var rel = Relative().Match(x);
        if (!rel.Success || Number(rel.Groups[1].Value) is not { } wait || Number(rel.Groups[2].Value) is not { } months) return [];
        // 日历得盖得住公告日，否则数出来的"第 15 个交易日"是错的
        if (tradingDays.Count == 0 || tradingDays[0] > publish) return [];
        var after = tradingDays.Where(t => t > publish).Skip(wait).Take(1).ToList();
        if (after.Count == 0) return [];
        return [new AnnouncementDates(after[0], after[0].AddMonths(months).AddDays(-1), null, pct, IsEstimated: true)];
    }

    private static double? MaxPct(string x)
    {
        double? max = null;
        foreach (var regex in new[] { SharesThenPct(), PctOnly() })
            foreach (Match m in regex.Matches(x))
                if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                    && v is > 0 and <= 30 && (max is null || v > max)) max = v;
        return max;
    }

    private static DateOnly? Date(Match m, int g) => Date(m.Groups[g].Value, m.Groups[g + 1].Value, m.Groups[g + 2].Value);

    private static DateOnly? Date(string y, string m, string d) =>
        DateOnly.TryParseExact($"{y}-{m}-{d}", "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var v) ? v : null;

    private static int? Number(string s) => int.TryParse(s, out var n) ? n : s switch
    {
        "一" => 1, "二" => 2, "两" => 2, "三" => 3, "四" => 4, "五" => 5, "六" => 6, "十五" => 15, "三十" => 30, _ => null,
    };

    private static bool Has(string s, params string[] words) => words.Any(w => s.Contains(w, StringComparison.Ordinal));

    private const string Ymd = @"(20\d\d)[年/\-.](\d{1,2})[月/\-.](\d{1,2})日?";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blank();

    [GeneratedRegex(@"(?:现场会议(?:召开)?(?:的)?(?:日期[、和]?)?(?:时间)?|召开(?:的)?日期(?:时间)?|召开时间|会议时间)[^。；]{0,30}?" + Ymd)]
    private static partial Regex MeetingDay();

    [GeneratedRegex(@"股权登记日[^。；]{0,40}?" + Ymd)]
    private static partial Regex RecordDay();

    [GeneratedRegex(@"[AＡ]股\d{6}\S{2,12}?" + Ymd)]
    private static partial Regex RecordRow();

    /// <summary>"2026年10月13日至2027年1月12日"，后一个年份可能省掉。</summary>
    [GeneratedRegex(Ymd + @"(?:起|开始)?(?:至|到|-|—|–|~|～|－|―)+(?:(20\d\d)[年/\-.])?(\d{1,2})[月/\-.](\d{1,2})日?")]
    private static partial Regex DayRange();

    /// <summary>"自本公告披露之日起15个交易日后的3个月内"。</summary>
    [GeneratedRegex(@"(?:公告|披露)[^。；]{0,14}?(\d+|三十|十五|三)个?交易日[^。；]{0,4}?(?:后|之后)[^。；]{0,8}?(\d+|[一二两三四五六])个月")]
    private static partial Regex Relative();

    /// <summary>"不超过903,035股（占公司总股本比例1.6126%）"。中间出现"所持/持有"的是占他自己持股的比例，不要。</summary>
    [GeneratedRegex(@"不超过[:：]?[\d,，.]+万?股(?:(?!所持|持有)[^。；]){0,40}?(\d+(?:\.\d+)?)[%％]")]
    private static partial Regex SharesThenPct();

    /// <summary>沪市表格："计划减持比例 不超过：3%"。</summary>
    [GeneratedRegex(@"计划减持比例不超过[:：]?(\d+(?:\.\d+)?)[%％]")]
    private static partial Regex PctOnly();
}
