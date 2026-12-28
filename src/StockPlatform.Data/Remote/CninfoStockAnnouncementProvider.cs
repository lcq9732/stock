using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using StockPlatform.Logic.Abstractions;

namespace StockPlatform.Data.Remote;

/// <summary>
/// 按票查巨潮公告（2026-12-28，见 doc/premarket-plan-design.md §3.1）。跟按关键词搜全市场的
/// <see cref="CninfoAnnouncementSearchProvider"/> 是两个接口：这个要的是"这些票的**全部**公告"。
///
/// ════ ⚠ 一次带太多票，过滤会静默失效 ════
/// 2026-12-28 实测 <c>stock=</c> 带 25/30/40/50 只都正常，**带 60 只就返回全市场**（8688 条、289 页），
/// 不报错、格式也一样。所以 <see cref="MaxStocksPerQuery"/> 取 30 留足余量，并且每页都核对返回的
/// 代码是不是要的那些——这条核对不能删，哪天门槛变低了全靠它发现。
/// 20 只票一批跟逐只查的结果逐条比过，完全一致。
///
/// 机构号来自全市场名单那个静态 JSON（一个请求），不用逐只去搜。
/// </summary>
public sealed class CninfoStockAnnouncementProvider : IStockAnnouncementProvider
{
    private const string QueryUrl = "http://www.cninfo.com.cn/new/hisAnnouncement/query";
    private const string RosterUrl = "http://www.cninfo.com.cn/new/data/szse_stock.json";
    private const string PdfBase = "http://static.cninfo.com.cn/";
    private const int PageSize = 30;

    /// <summary>翻页上限。30 只票 90 天约 25 页，到不了这里；真到了就是过滤又失效了。</summary>
    private const int MaxPages = 200;

    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly RateLimiter _rateLimiter;

    public int MaxStocksPerQuery => 30;

    public event Action<string>? OnStatus
    {
        add => _rateLimiter.OnStatus += value;
        remove => _rateLimiter.OnStatus -= value;
    }

    public CninfoStockAnnouncementProvider(RateLimiter rateLimiter, HttpClient? httpClient = null)
    {
        _rateLimiter = rateLimiter;
        _http = httpClient ?? new HttpClient(CreateHandler());
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    private static HttpClientHandler CreateHandler()
    {
        var proxy = WebRequest.GetSystemWebProxy();
        proxy.Credentials = CredentialCache.DefaultCredentials;
        return new HttpClientHandler { Proxy = proxy, UseProxy = true, UseDefaultCredentials = true };
    }

    public async Task<IReadOnlyDictionary<string, string>> GetOrgIdsAsync(CancellationToken ct = default)
    {
        var body = await _rateLimiter.RunAsync(
            () => SendAsync(() => new HttpRequestMessage(HttpMethod.Get, RosterUrl), ct), ct);
        return ParseOrgIds(body);
    }

    public async Task<IReadOnlyList<StockAnnouncement>> QueryAsync(
        IReadOnlyList<(string Code, string OrgId)> stocks, DateOnly from, DateOnly to,
        string? titleKeyword = null, CancellationToken ct = default)
    {
        if (stocks.Count == 0) return [];
        if (stocks.Count > MaxStocksPerQuery)
            throw new ArgumentException($"一次最多 {MaxStocksPerQuery} 只，给了 {stocks.Count} 只——多了巨潮会返回全市场", nameof(stocks));

        var wanted = stocks.Select(s => s.Code).ToHashSet(StringComparer.Ordinal);
        var byKey = new Dictionary<(string, string), StockAnnouncement>();
        int? total = null;
        for (int page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new InvalidDataException($"巨潮公告翻了 {MaxPages} 页还没完，不像是 {stocks.Count} 只票该有的量");

            var p = page;
            var body = await _rateLimiter.RunAsync(() => SendAsync(() => new HttpRequestMessage(HttpMethod.Post, QueryUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["searchkey"] = titleKeyword ?? "",
                    ["stock"] = string.Join(";", stocks.Select(s => $"{s.Code},{s.OrgId}")),
                    ["pageNum"] = p.ToString(CultureInfo.InvariantCulture),
                    ["pageSize"] = PageSize.ToString(CultureInfo.InvariantCulture),
                    ["column"] = "szse",       // 名字叫 szse，沪市、北交所的票一样查得到（实测）
                    ["tabName"] = "fulltext",
                    ["seDate"] = $"{from:yyyy-MM-dd}~{to:yyyy-MM-dd}",
                    ["isHLtitle"] = "false",
                }),
            }, ct), ct);

            var parsed = ParsePage(body);
            total ??= parsed.Total;
            var foreign = parsed.Rows.Where(r => !wanted.Contains(r.Code)).Select(r => r.Code).Distinct().ToList();
            if (foreign.Count > 0)
                throw new InvalidDataException(
                    $"巨潮返回了没要的票（{string.Join("、", foreign.Take(5))}…，自报共 {parsed.Total} 条）——按票过滤失效了，这批不存");

            foreach (var r in parsed.Rows) byKey[(r.Id, r.Code)] = r;
            if (!parsed.HasMore || parsed.Rows.Count == 0) break;
        }

        // 翻页期间又发了新公告时，后面的会往后挪、去重之后仍然不少于开头报的数；少了就是漏了
        if (total is { } t && byKey.Count < t)
            throw new InvalidDataException($"巨潮自报 {t} 条、实际拿到 {byKey.Count} 条，中途少了，这批不存");
        return byKey.Values.ToList();
    }

    private async Task<string> SendAsync(Func<HttpRequestMessage> request, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            using var req = request();
            resp = await _http.SendAsync(req, ct);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            throw new RateLimitedException($"无法连接巨潮：{ex.InnerException?.Message ?? ex.Message}", ex);
        }
        using var _ = resp;
        if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new RateLimitedException($"巨潮返回 {(int)resp.StatusCode}，疑似触发反爬限流");
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body)) throw new RateLimitedException("巨潮返回空响应，疑似触发反爬限流");
        return body;
    }

    // ─────────────────── 解析（单独拿出来好测）───────────────────

    internal static IReadOnlyDictionary<string, string> ParseOrgIds(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("stockList", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("巨潮的证券名单里没有 stockList，格式可能变了");
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
            if (Str(item, "code") is { Length: > 0 } code && Str(item, "orgId") is { Length: > 0 } org)
                map[code] = org;
        return map;
    }

    internal sealed record Page(int Total, bool HasMore, IReadOnlyList<StockAnnouncement> Rows);

    internal static Page ParsePage(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("totalAnnouncement", out var totalEl) || totalEl.ValueKind != JsonValueKind.Number)
            throw new InvalidDataException("巨潮公告的返回里没有 totalAnnouncement，格式可能变了");

        var rows = new List<StockAnnouncement>();
        // 一条都没有时 announcements 是 null，不是空数组
        if (root.TryGetProperty("announcements", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var item in arr.EnumerateArray())
            {
                var id = Str(item, "announcementId");
                var code = Str(item, "secCode");
                if (id is null || code is null
                    || !item.TryGetProperty("announcementTime", out var time) || time.ValueKind != JsonValueKind.Number)
                    throw new InvalidDataException("巨潮公告缺编号、代码或时间，格式可能变了");
                rows.Add(new StockAnnouncement(
                    id, code, Str(item, "secName") ?? "",
                    // 固定按北京时间换，不跟着机器时区走
                    DateTimeOffset.FromUnixTimeMilliseconds(time.GetInt64()).ToOffset(TimeSpan.FromHours(8)).DateTime,
                    HtmlTag.Replace(Str(item, "announcementTitle") ?? "", "").Trim(),
                    Str(item, "adjunctUrl") is { } u ? PdfBase + u : null,
                    Str(item, "orgId"), Str(item, "adjunctType"),
                    item.TryGetProperty("adjunctSize", out var size) && size.ValueKind == JsonValueKind.Number
                        ? size.GetDouble() : null,
                    Str(item, "announcementType"), Str(item, "columnId"), Str(item, "pageColumn")));
            }

        return new Page(totalEl.GetInt32(),
            root.TryGetProperty("hasMore", out var more) && more.ValueKind == JsonValueKind.True, rows);
    }

    private static string? Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()?.Trim() is { Length: > 0 } s
            ? s : null;
}
