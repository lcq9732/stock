namespace StockPlatform.Logic.Models;

/// <summary>要从正文里抠日期的公告，目前两种。</summary>
public enum AnnouncementDateKind
{
    /// <summary>股东减持计划（预披露）。</summary>
    ReductionPlan,
    /// <summary>召开股东会的通知。</summary>
    ShareholderMeeting,
}

/// <summary>从一份公告正文里抠出来的一段日期。</summary>
/// <param name="Start">减持窗口第一天 / 开会日。</param>
/// <param name="End">减持窗口最后一天 / 开会日。</param>
/// <param name="RecordDate">股东会的股权登记日。</param>
/// <param name="MaxPct">减持计划里最大的一笔占总股本多少（%）。没读出来是 null，不是 0。</param>
/// <param name="IsEstimated">
/// 公告只写了"15 个交易日后的 3 个月内"，日期是按交易日历推的。实测跟公司自己写明的差 1~2 天。
/// </param>
public sealed record AnnouncementDates(
    DateOnly Start, DateOnly End, DateOnly? RecordDate = null, double? MaxPct = null, bool IsEstimated = false);

/// <summary>一份公告原文的下载和提取结果，库里一份一行。</summary>
/// <param name="Text">原文文字。空串＝原文拿不到文字（扫描件、链接已失效），不再重试。</param>
/// <param name="ExtractVersion">用第几版规则抠的，规则升级后拿 <paramref name="Text"/> 在本地重抠，不重新下载。</param>
/// <param name="Dates">空＝没读出来，页面要明说，不能当成没有。</param>
public sealed record AnnouncementText(
    string AnnouncementId, string Code, AnnouncementDateKind Kind, string Text,
    int ExtractVersion, IReadOnlyList<AnnouncementDates> Dates);

/// <summary>排日程要的一条公告。</summary>
/// <param name="Dates">null＝原文还没下载到；空＝下载了但没读出来。</param>
public sealed record DatedAnnouncement(
    string Id, DateOnly PublishDate, string Title, string? Url, IReadOnlyList<AnnouncementDates>? Dates);
