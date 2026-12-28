using System.Net;
using System.Net.Http;
using StockPlatform.Logic.Abstractions;

namespace StockPlatform.Data.Remote;

/// <summary>两个新闻来源共用的取文本：系统代理、浏览器 UA、连不上和空回包都算限流类失败（会重试）。</summary>
internal sealed class NewsHttp
{
    private readonly RateLimiter _limiter;
    private readonly HttpClient _http;
    private readonly string _name;

    public event Action<string>? OnStatus { add => _limiter.OnStatus += value; remove => _limiter.OnStatus -= value; }

    public NewsHttp(string name, RateLimiter limiter, HttpClient? http, string? referer = null)
    {
        (_name, _limiter) = (name, limiter);
        if (http is null)
        {
            var proxy = WebRequest.GetSystemWebProxy();
            proxy.Credentials = CredentialCache.DefaultCredentials;
            http = new HttpClient(new HttpClientHandler { Proxy = proxy, UseProxy = true, UseDefaultCredentials = true });
        }
        _http = http;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        if (referer is not null) _http.DefaultRequestHeaders.Referrer = new Uri(referer);
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    public Task<string> GetAsync(string url, CancellationToken ct) => _limiter.RunAsync(async () =>
    {
        string s;
        try { s = await _http.GetStringAsync(url, ct); }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            throw new RateLimitedException($"无法获取{_name}：{ex.InnerException?.Message ?? ex.Message}", ex);
        }
        if (string.IsNullOrWhiteSpace(s)) throw new RateLimitedException($"获取{_name}时返回空内容");
        return s;
    }, ct);
}
