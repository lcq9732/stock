using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Services;

namespace StockPlatform.Data.Remote;

/// <summary>
/// 外盘行情（2026-12-28，见 doc/premarket-plan-design.md §3.2）——腾讯 <c>qt.gtimg.cn/q=</c>，一个请求取完。
///
/// 回包是 GBK、每行 <c>v_代码="字段~字段~…"</c>。用到的下标（美股、港股一致，2026-12-28 实测）：
/// 3 现价、4 昨收、5 开盘、30 行情时刻、32 涨跌幅%、33 最高、34 最低。
/// 时刻的写法两边不同：美股 <c>2026-12-24 13:00:01</c>，港股 <c>2026/12/28 15:35:56</c>，都是当地时间。
/// </summary>
public sealed class TencentOverseasQuoteProvider : IOverseasQuoteProvider
{
    private readonly HttpClient _http;
    private readonly RateLimiter _rateLimiter;

    public event Action<string>? OnStatus
    {
        add => _rateLimiter.OnStatus += value;
        remove => _rateLimiter.OnStatus -= value;
    }

    static TencentOverseasQuoteProvider() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public TencentOverseasQuoteProvider(RateLimiter rateLimiter, HttpClient? httpClient = null)
    {
        _rateLimiter = rateLimiter;
        _http = httpClient ?? new HttpClient(CreateHandler());
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        _http.Timeout = TimeSpan.FromSeconds(12);
    }

    private static HttpClientHandler CreateHandler()
    {
        var proxy = WebRequest.GetSystemWebProxy();
        proxy.Credentials = CredentialCache.DefaultCredentials;
        return new HttpClientHandler { Proxy = proxy, UseProxy = true, UseDefaultCredentials = true };
    }

    public async Task<IReadOnlyList<OverseasQuote>> FetchAsync(CancellationToken ct = default)
    {
        var url = "http://qt.gtimg.cn/q=" + string.Join(",", OverseasMarketCatalog.All.Select(e => e.Symbol));
        var bytes = await _rateLimiter.RunAsync(async () =>
        {
            byte[] b;
            try { b = await _http.GetByteArrayAsync(url, ct); }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
            {
                throw new RateLimitedException($"无法获取外盘行情：{ex.InnerException?.Message ?? ex.Message}", ex);
            }
            if (b.Length == 0) throw new RateLimitedException("获取外盘行情时腾讯返回空响应，疑似触发反爬限流");
            return b;
        }, ct);
        return Parse(Encoding.GetEncoding("GBK").GetString(bytes), DateTimeOffset.Now);
    }

    /// <summary>目录里有、回包里没有或解析不了的标的不在返回里。</summary>
    internal static IReadOnlyList<OverseasQuote> Parse(string text, DateTimeOffset now)
    {
        var bySymbol = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var line in text.Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = line.IndexOf("=\"", StringComparison.Ordinal);
            if (eq < 0 || !line.StartsWith("v_", StringComparison.Ordinal)) continue;
            bySymbol[line[2..eq]] = line[(eq + 2)..].TrimEnd('"').Split('~');
        }

        var rows = new List<OverseasQuote>();
        foreach (var e in OverseasMarketCatalog.All)
        {
            if (!bySymbol.TryGetValue(e.Symbol, out var f) || f.Length < 35) continue;
            if (Num(f[3]) is not > 0 || Num(f[4]) is not > 0 || Num(f[32]) is not { } pct) continue;
            if (!DateTime.TryParseExact(f[30], ["yyyy-MM-dd HH:mm:ss", "yyyy/MM/dd HH:mm:ss"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;

            var day = DateOnly.FromDateTime(time);
            rows.Add(new OverseasQuote(e.Symbol, e.Name, day, Num(f[3])!.Value, Num(f[4])!.Value, pct,
                Num(f[5]), Num(f[33]), Num(f[34]), time,
                OverseasMarketCatalog.IsFinal(e.IsHongKong, day, now), now.LocalDateTime));
        }
        return rows;
    }

    private static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}
