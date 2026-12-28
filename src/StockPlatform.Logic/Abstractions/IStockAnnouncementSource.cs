using StockPlatform.Logic.Models;

namespace StockPlatform.Logic.Abstractions;

/// <summary>
/// 一条个股公告（2026-12-28，巨潮 hisAnnouncement）。接口给的字段都留着，正文不抓、只留 PDF 链接。
/// </summary>
/// <param name="Id">巨潮公告编号。跟 <paramref name="Code"/> 一起当主键。</param>
/// <param name="PublishTime">
/// 公告日期。⚠ 巨潮只给到天，而且**晚上发的常记成第二天零点**，所以判断"新不新"不能看它，
/// 要看 <see cref="StoredAnnouncement.FirstSeen"/>。
/// </param>
/// <param name="Url">PDF 完整地址。</param>
/// <param name="TypeCodes">巨潮的公告分类代码，"||" 分隔（011501 股份变动这类），原样存。</param>
public sealed record StockAnnouncement(
    string Id, string Code, string Name, DateTime PublishTime, string Title, string? Url,
    string? OrgId = null, string? AdjunctType = null, double? AdjunctSizeKb = null,
    string? TypeCodes = null, string? ColumnCodes = null, string? PageColumn = null);

/// <summary>库里的一条公告：多了"第一次看到是什么时候"。</summary>
/// <param name="FirstSeen">第一次入库的时刻，重抓不更新。</param>
/// <param name="IsBackfill">
/// 这一条是不是**回补**进来的（票第一次进名单时一次补 90 天）。那批的 FirstSeen 全是同一刻，
/// 拿它判"新"会把三个月的旧公告全标成新的，所以回补的改看公告日期。
/// </param>
public sealed record StoredAnnouncement(
    string Id, string Code, DateTime PublishTime, string Title, string? Url,
    DateTime FirstSeen, bool IsBackfill);

/// <summary>一只票的公告抓到哪了。</summary>
/// <param name="CoveredFrom">从哪天起是抓全的。</param>
/// <param name="LastOkAt">最近一次抓成功的时刻——页面靠它区分"没消息"和"没抓到"。</param>
/// <param name="ReductionFrom">减持类公告从哪天起是抓全的（比 <paramref name="CoveredFrom"/> 早）；null＝还没补过。</param>
public sealed record AnnouncementFetchState(
    string Code, DateOnly CoveredFrom, DateTime LastOkAt, DateOnly? ReductionFrom = null);

/// <summary>一批票、同一段日期的抓取结果。整批成功才会产生，落库时连同水位一起写。</summary>
/// <param name="ReductionOnly">这批只查了减持类公告：只记减持那条水位，**不能**算成"公告抓到了"。</param>
public sealed record StockAnnouncementBatch(
    IReadOnlyList<string> Codes, DateOnly From, bool IsBackfill, IReadOnlyList<StockAnnouncement> Rows,
    bool ReductionOnly = false);

/// <summary>按票查公告的数据源（巨潮）。</summary>
public interface IStockAnnouncementProvider
{
    event Action<string>? OnStatus;

    /// <summary>一次最多带多少只票，超了数据源会**静默失效**，见实现类的注释。</summary>
    int MaxStocksPerQuery { get; }

    /// <summary>代码 → 巨潮机构号。查公告必须两个一起给。</summary>
    Task<IReadOnlyDictionary<string, string>> GetOrgIdsAsync(CancellationToken ct = default);

    /// <summary>取这些票在 [from, to] 之间的全部公告（自己翻完所有页并核对条数）。</summary>
    /// <param name="titleKeyword">只要标题含这个词的；null＝全部。</param>
    Task<IReadOnlyList<StockAnnouncement>> QueryAsync(
        IReadOnlyList<(string Code, string OrgId)> stocks, DateOnly from, DateOnly to,
        string? titleKeyword = null, CancellationToken ct = default);
}

/// <summary>公告的本地存取（Announcement / AnnouncementFetchState 两张表）。</summary>
public interface IStockAnnouncementRepository
{
    void EnsureSchema();

    /// <summary>
    /// 存一批并更新这批票的水位，一个事务。已有的公告只更新标题、链接这类字段，
    /// **first_seen 和 is_backfill 不动**。返回新插入的条数。
    /// </summary>
    int Save(StockAnnouncementBatch batch, DateTime seenAt);

    Dictionary<string, AnnouncementFetchState> GetStates();

    /// <summary>一只票从 <paramref name="since"/>（按公告日期）起的公告，新的在前。</summary>
    IReadOnlyList<StoredAnnouncement> Read(string code, DateOnly since);
}

/// <summary>下载一份公告原文并转成文字。</summary>
public interface IAnnouncementTextProvider
{
    /// <returns>原文文字；空串＝原文没有文字可取，或链接已经失效（再试也一样）。网络问题抛异常。</returns>
    Task<string> FetchTextAsync(string url, CancellationToken ct = default);
}

/// <summary>一份要处理的原文。</summary>
/// <param name="Text">库里已有的原文；null＝还没下载。</param>
public sealed record AnnouncementTextTodo(
    string Id, string Code, AnnouncementDateKind Kind, DateOnly PublishDate, string Title, string? Url, string? Text);

/// <summary>公告原文和抠出来的日期（AnnouncementText / AnnouncementEvent 两张表）。</summary>
public interface IAnnouncementTextRepository
{
    /// <summary>这些票里，还没下载原文、或是旧版规则抠的减持计划和股东会通知，新的在前。</summary>
    IReadOnlyList<AnnouncementTextTodo> GetTodos(IReadOnlyCollection<string> codes, DateOnly today);

    /// <summary>存一份，原来抠出来的日期整份替换。</summary>
    void Save(AnnouncementText item, DateTime at);

    /// <summary>一只票从 <paramref name="since"/> 起的公告标题，带上抠出来的日期。</summary>
    IReadOnlyList<DatedAnnouncement> ReadDated(string code, DateOnly since);
}
