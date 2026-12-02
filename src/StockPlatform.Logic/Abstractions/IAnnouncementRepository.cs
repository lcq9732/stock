using StockPlatform.Logic.Models;

namespace StockPlatform.Logic.Abstractions;

public interface IAnnouncementRepository
{
    void EnsureSchema();

    /// <summary>
    /// 写入；主键 (code, title, publish_date) 已存在时**只补空的列**（2026-12-02）：
    /// 原来的正文为空（空壳）才写入新取到的正文/art_code/金额，已有正文的一律不动。
    /// 原来是 INSERT OR IGNORE——空壳重查到正文也被忽略，永远补不上。
    /// </summary>
    void InsertOrFillEmpty(IEnumerable<OrderWinAnnouncement> items);

    /// <summary>
    /// 发布日 ≥ <paramref name="since"/> 且**已取到正文**的主键 (代码, 标题, 发布日)。
    /// 回看窗口里这些不必再查详情（2026-12-02，原来每轮全部重查、结果被 IGNORE 掉）。
    /// </summary>
    HashSet<(string Code, string Title, DateTime PublishDate)> GetFetchedKeys(DateTime since);

    List<OrderWinAnnouncement> Query(string? code = null, DateTime? start = null, DateTime? end = null);
}
