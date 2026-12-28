using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;

namespace StockPlatform.Data.Remote;

/// <summary>
/// 国务院最新政策（2026-12-28，见 doc/premarket-plan-design.md §12.2）：一个 JSON 文件，一次拿全部。
/// 只有标题、副标题、网址和**日期**，没有时刻也没有正文。
/// </summary>
public sealed class GovPolicyProvider(RateLimiter rateLimiter, HttpClient? httpClient = null) : INewsFlashProvider
{
    private readonly NewsHttp _http = new("国务院政策", rateLimiter, httpClient);

    public string Source => "gov";
    public string DisplayName => "国务院政策";
    public event Action<string>? OnStatus { add => _http.OnStatus += value; remove => _http.OnStatus -= value; }

    public async Task<(IReadOnlyList<NewsFlash> Rows, string? Gap)> FetchSinceAsync(DateTime since, CancellationToken ct = default)
        => (Parse(await _http.GetAsync("https://www.gov.cn/zhengce/zuixin/ZUIXINZHENGCE.json", ct)), null);   // 反正拿到了全部，全存

    internal static IReadOnlyList<NewsFlash> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            throw new InvalidDataException("国务院政策的回包不是列表或是空的");
        var rows = new Dictionary<string, NewsFlash>(StringComparer.Ordinal);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            var url = S("URL");
            if (url.Length == 0 || !DateTime.TryParseExact(S("DOCRELPUBTIME"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day)) continue;
            rows["gov:" + url] = new NewsFlash("gov:" + url, "gov", day, S("TITLE"), S("SUB_TITLE"), url);
        }
        return rows.Count > 0 ? rows.Values.ToList() : throw new InvalidDataException("国务院政策一条都没解析出来，字段可能改了");
    }
}
