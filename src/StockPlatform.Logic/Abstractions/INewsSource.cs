using StockPlatform.Logic.Models;

namespace StockPlatform.Logic.Abstractions;

/// <summary>一个新闻来源。</summary>
public interface INewsFlashProvider
{
    event Action<string>? OnStatus;

    /// <summary>来源编号，也是 <see cref="NewsFlash.Source"/>：em / gov。</summary>
    string Source { get; }
    string DisplayName { get; }

    /// <summary>
    /// 取 <paramref name="since"/> 以来的全部。**中途断了就抛**，不返回半截——
    /// 快讯是从新往旧翻的，存下半截会让下一次以为已经接上了。
    /// </summary>
    /// <returns>Gap：翻到头也没接上时的说明；null＝接上了。</returns>
    Task<(IReadOnlyList<NewsFlash> Rows, string? Gap)> FetchSinceAsync(DateTime since, CancellationToken ct = default);
}

public interface INewsFlashRepository
{
    void EnsureSchema();
    /// <summary>已有的不动（<c>first_seen</c> 要保留第一次见到的时刻）。返回新增条数。</summary>
    int Save(IReadOnlyList<NewsFlash> rows, DateTime firstSeen);
    DateTime? LatestPublishTime(string source);
}

public interface INewsDigestRepository
{
    void EnsureSchema();
    /// <summary>
    /// 发布在 <paramref name="from"/> 之后、入库在 <paramref name="seenAfter"/> 之后的，从旧到新。
    /// 只有日期没有时刻的（国务院文件）按当天算。
    /// </summary>
    (IReadOnlyList<NewsFlash> Rows, DateTime? SeenTo) ReadFlashes(DateTime from, DateTime? seenAfter);
    IReadOnlyList<NewsFlash> ReadFlashes(IReadOnlyCollection<string> ids);
    void Save(NewsDigest digest);
    /// <summary>最近一次成功的；null＝从没成功过。</summary>
    NewsDigest? ReadLatestOk();
    /// <summary>最近一次，不管成败。</summary>
    NewsDigest? ReadLatest();
    int CountConsumed(DateOnly day);
    /// <summary>这些票各自属于哪些行业、概念板块（名称）。地域板块和成员太多的不算。</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>> ReadBoards(IReadOnlyCollection<string> codes);
}
