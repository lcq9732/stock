using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;

namespace StockPlatform.Data.Remote;

/// <summary>
/// 东财 7×24 快讯（2026-12-28，见 doc/premarket-plan-design.md §12.2）。
/// 从新往旧翻，一页 200 条；下一页的起点是上一页回包里的 <c>sortEnd</c>。实测四天约 2000 条，
/// 接口自报总数固定 5000——停机太久就翻不到头，由返回值里的 Gap 说明。
/// </summary>
public sealed class EastmoneyFlashNewsProvider(RateLimiter rateLimiter, HttpClient? httpClient = null) : INewsFlashProvider
{
    private const int PageSize = 200;
    internal const int MaxPages = 30;
    private readonly NewsHttp _http = new("东财快讯", rateLimiter, httpClient, "https://kuaixun.eastmoney.com/");

    public string Source => "em";
    public string DisplayName => "东财快讯";
    public event Action<string>? OnStatus { add => _http.OnStatus += value; remove => _http.OnStatus -= value; }

    public async Task<(IReadOnlyList<NewsFlash> Rows, string? Gap)> FetchSinceAsync(DateTime since, CancellationToken ct = default)
    {
        var byId = new Dictionary<string, NewsFlash>(StringComparer.Ordinal);
        string end = "";
        DateTime? oldest = null;
        for (int page = 0; page < MaxPages; page++)
        {
            var (rows, next) = Parse(await _http.GetAsync(
                "https://np-listapi.eastmoney.com/comm/web/getFastNewsList?client=web&biz=web_724&fastColumn=102"
                + $"&sortEnd={end}&pageSize={PageSize}&req_trace=1", ct));
            if (rows.Count == 0)
            {
                if (page == 0) throw new InvalidDataException("东财快讯第一页是空的");
                break;
            }
            foreach (var r in rows) byId[r.Id] = r;
            oldest = rows.Min(r => r.PublishTime);
            // 严格早于才算接上：同一秒可能有好几条，正好断在页尾
            if (oldest < since) return (Newer(), null);
            if (string.IsNullOrEmpty(next) || next == end) break;
            end = next;
        }
        return (Newer(), $"东财快讯只能翻到 {oldest:MM-dd HH:mm}，{since:MM-dd HH:mm} 到那之间的缺了");

        List<NewsFlash> Newer() => byId.Values.Where(r => r.PublishTime >= since).ToList();
    }

    internal static (IReadOnlyList<NewsFlash> Rows, string? SortEnd) Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("fastNewsList", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("东财快讯的回包里没有 fastNewsList");

        var rows = new List<NewsFlash>();
        foreach (var e in list.EnumerateArray())
        {
            var code = Str(e, "code");
            if (code.Length == 0 || !DateTime.TryParseExact(Str(e, "showTime"), "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                throw new InvalidDataException("东财快讯有一条缺编号或时间，字段可能改了");
            rows.Add(new NewsFlash("em:" + code, "em", time, Str(e, "title"), Str(e, "summary"),
                $"https://finance.eastmoney.com/a/{code}.html", Join(e, "stockList"), Int(e, "titleColor"),
                Str(e, "realSort"), Int(e, "share"), Int(e, "pinglun_Num"), Join(e, "image")));
        }
        return (rows, Str(data, "sortEnd"));
    }

    private static string Str(JsonElement e, string name) => !e.TryGetProperty(name, out var v) ? "" : v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!, JsonValueKind.Number => v.GetRawText(), _ => "",
    };
    private static int? Int(JsonElement e, string name) => int.TryParse(Str(e, name), CultureInfo.InvariantCulture, out var n) ? n : null;
    private static string Join(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? string.Join(",", v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.GetRawText())) : "";
}
