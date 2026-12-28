namespace StockPlatform.Logic.Abstractions;

/// <summary>一个外盘标的某个当地交易日的行情（2026-12-28，腾讯）。</summary>
/// <param name="TradeDate">**当地**交易日。美股圣诞、复活节休市时，它会比 A 股日期旧好几天，这是正常的。</param>
/// <param name="ChangePct">涨跌幅，百分数。</param>
/// <param name="QuoteTime">数据源给的行情时刻（当地时间）。</param>
/// <param name="IsFinal">
/// 抓的时候那边收盘了没有。没收盘的价还会变，页面上要标"盘中"，不能当收盘看。
/// </param>
public sealed record OverseasQuote(
    string Symbol, string Name, DateOnly TradeDate, double Close, double PrevClose, double ChangePct,
    double? Open, double? High, double? Low, DateTime QuoteTime, bool IsFinal, DateTime FetchedAt);

/// <summary>外盘行情的数据源。</summary>
public interface IOverseasQuoteProvider
{
    event Action<string>? OnStatus;

    /// <summary>一次取完目录里的全部标的。取不到的不在返回里，由调用方点名。</summary>
    Task<IReadOnlyList<OverseasQuote>> FetchAsync(CancellationToken ct = default);
}

/// <summary>外盘行情的本地存取（OverseasQuote 表）。</summary>
public interface IOverseasQuoteRepository
{
    void EnsureSchema();

    /// <summary>按（标的，当地交易日）覆盖写入。同一天先抓到盘中价、后抓到收盘价时，以后一次为准。</summary>
    void Upsert(IReadOnlyList<OverseasQuote> rows);

    /// <summary>每个标的最新一天的那一行。</summary>
    IReadOnlyList<OverseasQuote> ReadLatest();
}
