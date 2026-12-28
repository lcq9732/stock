using System.Net;
using System.Net.Http;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Pdf;
using StockPlatform.Pdf.Sources;

namespace StockPlatform.Data.Remote;

/// <summary>
/// 下载巨潮的公告 PDF 并转成文字（2026-12-28，见 doc/premarket-plan-design.md §11）。
///
/// 不走东财那条现成的正文接口：那边要按标题去猜是哪一篇（两家编号不通），配不上就没有；
/// 这里链接是公告自带的，一份一个请求。实测 225 份里 224 份转得出文字，平均 20 毫秒一份。
/// PDF 只在临时目录待一下，不留。
/// </summary>
public sealed class CninfoAnnouncementTextProvider : IAnnouncementTextProvider
{
    private const string Host = "static.cninfo.com.cn";

    private readonly HttpClient _http;
    private readonly RateLimiter _rateLimiter;
    private readonly PdfLineExtractor _pdf = new(new PdfPigLineSource());

    public CninfoAnnouncementTextProvider(RateLimiter rateLimiter, HttpClient? httpClient = null)
    {
        _rateLimiter = rateLimiter;
        _http = httpClient ?? new HttpClient(CreateHandler());
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    private static HttpClientHandler CreateHandler()
    {
        var proxy = WebRequest.GetSystemWebProxy();
        proxy.Credentials = CredentialCache.DefaultCredentials;
        return new HttpClientHandler { Proxy = proxy, UseProxy = true, UseDefaultCredentials = true };
    }

    public async Task<string> FetchTextAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != Host)
            throw new InvalidDataException($"不是巨潮的公告链接：{url}");
        var bytes = await _rateLimiter.RunAsync(() => DownloadAsync(uri, ct), ct);
        if (bytes.Length == 0) return "";
        // 返回的不是 PDF（多半是报错页）时当成这次没下成，别把空原文存成定论。放在限流器外面：不值得当场反复重试，下一轮再来
        if (!bytes.AsSpan().StartsWith("%PDF"u8)) throw new InvalidDataException("下载到的不是 PDF");
        return await Task.Run(() => ToText(bytes, ct), ct);
    }

    private async Task<byte[]> DownloadAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(uri, ct);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return [];   // 原文撤了，再试也没有
            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new RateLimitedException($"巨潮返回 {(int)resp.StatusCode}，疑似触发反爬限流");
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            throw new RateLimitedException($"无法连接巨潮：{ex.InnerException?.Message ?? ex.Message}", ex);
        }
    }

    private string ToText(byte[] bytes, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cninfo_{Guid.NewGuid():N}.pdf");
        try
        {
            File.WriteAllBytes(path, bytes);
            return string.Join("\n", _pdf.Extract(path, PdfExtractOptions.Default, ct).Select(l => l.Text));
        }
        finally { try { File.Delete(path); } catch (IOException) { /* 临时文件，删不掉就算了 */ } }
    }
}
