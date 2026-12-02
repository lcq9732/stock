using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;

namespace StockPlatform.Data.Orchestration;

public class AnnouncementFetchResult
{
    public int Discovered { get; set; }
    /// <summary>窗口里之前已取到正文、这一轮没再查详情的条数。</summary>
    public int Skipped { get; set; }
    public int DetailMatched { get; set; }
    public int AmountExtracted { get; set; }
    public int Stored { get; set; }
    public List<string> Errors { get; } = new();
}

/// <summary>
/// Ties together the order-win announcement pipeline (see doc: 中标/订单公告 抓取方案):
/// 1. Discovery — market-wide keyword search (<see cref="IAnnouncementSearchProvider"/>, cninfo)
///    across all listed companies for a date window, per keyword (e.g. "中标"、"签订合同").
/// 2. Detail — best-effort per-hit lookup of the full plain-text body (<see cref="IAnnouncementDetailFetcher"/>,
///    EastMoney), so amounts don't require PDF parsing. A hit with no detail match is still stored
///    (title/date/PDF link only) — a soft miss, not a run failure.
/// 3. Extraction — <see cref="OrderWinExtractor"/> pulls a headline total amount out of the body
///    when present.
/// 4. Storage — <see cref="IAnnouncementRepository"/> (SQLite), keyed on (code, title, publish_date);
///    an existing row only gets its empty columns filled (see <see cref="IAnnouncementRepository.InsertOrFillEmpty"/>).
/// </summary>
public class AnnouncementFetchOrchestrator
{
    private readonly IAnnouncementSearchProvider _searchProvider;
    private readonly IAnnouncementDetailFetcher _detailFetcher;
    private readonly IAnnouncementRepository _repository;

    public AnnouncementFetchOrchestrator(
        IAnnouncementSearchProvider searchProvider,
        IAnnouncementDetailFetcher detailFetcher,
        IAnnouncementRepository repository)
    {
        _searchProvider = searchProvider;
        _detailFetcher = detailFetcher;
        _repository = repository;
    }

    /// <summary>每查完多少条详情往日志里报一句进度（喂看门狗不靠它，靠 itemDone，见下）。</summary>
    internal const int ProgressEvery = 10;

    /// <summary>
    /// 每攒多少条就落一次库（2026-12-02）。原来一个关键词查完才写一次，12-02 那轮查到 40/42 被
    /// 看门狗掐断，40 条一条没进库。
    /// </summary>
    internal const int StoreEvery = 10;

    /// <summary>
    /// 跳过判据用的主键，**发布时间截到秒**：巨潮给的是毫秒时间戳，库里按 yyyy-MM-dd HH:mm:ss 存，
    /// 带毫秒的话跟库里读回来的永远不相等，跳过就静默失效、照旧每条重查。
    /// </summary>
    internal static (string Code, string Title, DateTime PublishDate) Key(AnnouncementSearchHit hit)
        => (hit.Code, hit.Title, hit.PublishDate.AddTicks(-(hit.PublishDate.Ticks % TimeSpan.TicksPerSecond)));

    /// <param name="itemDone">
    /// 每处理完一条命中就回调一次 (已处理, 本关键词要查详情的总数)——给调用方**每条喂看门狗**用
    /// （2026-12-02）。日志仍按 <see cref="ProgressEvery"/> 条一句：东财一卡，一条详情最慢能拖一分半
    /// （两个请求 × 12 秒超时 × 重试两次），10 条一句的话中间能哑过 5 分钟。
    /// </param>
    public async Task<AnnouncementFetchResult> RunAsync(
        IReadOnlyList<string> keywords, DateOnly start, DateOnly end,
        IProgress<string>? progress = null, CancellationToken ct = default,
        Action<int, int>? itemDone = null)
    {
        _repository.EnsureSchema();
        var result = new AnnouncementFetchResult();
        var now = DateTime.Now;

        // 窗口里**已取到正文**的不再查详情（2026-12-02）：回看 14 天每轮都会重新搜到它们，
        // 原来照样每条查一遍（每天约 40 条、80 个东财请求），查回来又被 INSERT OR IGNORE 扔掉。
        // 空壳不在这个集合里，照常重查，写库时补上（见 IAnnouncementRepository.InsertOrFillEmpty）。
        // 本轮查到正文的也加进来：两个关键词命中同一篇时，第二次不再查。
        var fetched = _repository.GetFetchedKeys(start.ToDateTime(TimeOnly.MinValue));

        foreach (var keyword in keywords)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"开始搜索关键词\"{keyword}\"（{start:yyyy-MM-dd} 至 {end:yyyy-MM-dd}）...");

            List<AnnouncementSearchHit> hits;
            try
            {
                hits = await _searchProvider.SearchAsync(keyword, start, end, progress, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Errors.Add($"关键词\"{keyword}\"搜索失败：{ex.Message}");
                continue;
            }

            result.Discovered += hits.Count;
            var todo = hits.Where(h => !fetched.Contains(Key(h))).ToList();
            var skipped = hits.Count - todo.Count;
            result.Skipped += skipped;
            progress?.Report($"关键词\"{keyword}\"共命中 {hits.Count} 条公告"
                + (skipped > 0 ? $"，其中 {skipped} 条之前已取到正文、跳过" : "")
                + (todo.Count > 0 ? $"，开始逐条查详情（{todo.Count} 条）..." : "，没有要查详情的。"));

            var toStore = new List<OrderWinAnnouncement>();
            var doneCount = 0;
            foreach (var hit in todo)
            {
                ct.ThrowIfCancellationRequested();
                var record = new OrderWinAnnouncement
                {
                    Code = hit.Code,
                    Name = hit.Name,
                    Title = hit.Title,
                    PublishDate = hit.PublishDate,
                    Keyword = keyword,
                    PdfUrl = hit.PdfUrl,
                    Source = "cninfo+eastmoney",
                    FetchedAt = now,
                };

                try
                {
                    var detail = await _detailFetcher.FetchDetailAsync(hit.Code, hit.Title, DateOnly.FromDateTime(hit.PublishDate), ct);
                    if (detail != null)
                    {
                        result.DetailMatched++;
                        record.ArtCode = detail.Value.ArtCode;
                        record.Content = detail.Value.Content;
                        record.TotalAmountYuan = OrderWinExtractor.ExtractTotalAmountYuan(detail.Value.Content);
                        if (record.TotalAmountYuan != null) result.AmountExtracted++;
                        fetched.Add(Key(hit));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // A single stock's detail lookup failing (rate limit, no match, etc.) shouldn't
                    // drop the whole hit — it just falls back to a discovery-only record.
                    result.Errors.Add($"{hit.Code} 详情查询失败：{ex.Message}");
                }

                toStore.Add(record);
                doneCount++;
                if (toStore.Count >= StoreEvery) Flush();
                itemDone?.Invoke(doneCount, todo.Count);
                if (doneCount % ProgressEvery == 0 || doneCount == todo.Count)
                    progress?.Report($"关键词\"{keyword}\"详情查询进度 ({doneCount}/{todo.Count})");
            }

            Flush();

            void Flush()
            {
                if (toStore.Count == 0) return;
                _repository.InsertOrFillEmpty(toStore);
                result.Stored += toStore.Count;
                toStore.Clear();
            }
        }

        progress?.Report(
            $"完成：发现 {result.Discovered} 条（之前已取到正文、跳过 {result.Skipped} 条），匹配到详情 {result.DetailMatched} 条，" +
            $"提取到金额 {result.AmountExtracted} 条，已存入本地库 {result.Stored} 条" +
            (result.Errors.Count > 0 ? $"，其中 {result.Errors.Count} 条出错（不影响其余结果）" : ""));

        return result;
    }
}
