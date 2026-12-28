namespace StockPlatform.Logic.Models;

/// <summary>一条快讯或政策文件（2026-12-28，见 doc/premarket-plan-design.md §12）。</summary>
/// <param name="Id">带来源前缀：<c>em:快讯编号</c>、<c>gov:网址</c>。</param>
/// <param name="PublishTime">发布时刻；国务院那边只给到日期，时间是 00:00。</param>
/// <param name="StockList">东财标的关联代码，逗号分隔原样存：<c>0.300990</c> 是个股，<c>90.BK0481</c> 是板块。</param>
public sealed record NewsFlash(
    string Id, string Source, DateTime PublishTime, string Title, string Summary, string? Url,
    string StockList = "", int? TitleColor = null, string? RealSort = null,
    int? ShareCount = null, int? CommentCount = null, string Images = "");

/// <summary>一条摘要说的是哪种事。只分性质，不分利好利空。</summary>
public enum NewsNature
{
    /// <summary>已经发生。</summary>
    Happened,
    /// <summary>官方表态、文件、计划。</summary>
    Official,
    /// <summary>机构、分析师的看法和预测。</summary>
    Opinion,
    /// <summary>媒体报道、单方说法，没得到证实。</summary>
    Report,
}

/// <summary>核对过的一条摘要。</summary>
/// <param name="FlashIds">依据的快讯，至少一条。</param>
/// <param name="IsTitle">AI 写的数字跟原文对不上，改用了原标题。</param>
public sealed record NewsDigestItem(
    NewsNature Nature, string Fact, IReadOnlyList<string> Boards, IReadOnlyList<string> FlashIds, bool IsTitle = false);

/// <summary>一次摘要。失败的也记一行，页面要能说出为什么没有。</summary>
/// <param name="WindowFrom">从哪个交易日收盘算起。</param>
/// <param name="SeenTo">读到哪一批快讯为止（按入库时刻）。下一次从它之后接着读。</param>
/// <param name="Error">null＝成功。</param>
/// <param name="Consumed">有没有（可能）用掉 AI 额度，用来限制每天的次数。</param>
public sealed record NewsDigest(
    DateTime RunAt, DateTime WindowFrom, DateTime SeenTo, string? Error, bool Consumed,
    string Ai, string Model, int InputCount, int InputTokens, int OutputTokens, double? CostUsd,
    IReadOnlyList<NewsDigestItem> Items);
