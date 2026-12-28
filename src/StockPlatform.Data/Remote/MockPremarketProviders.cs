using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Services;

namespace StockPlatform.Data.Remote;

/// <summary>【自选公告】的离线模拟源（跟 OfflineMock 总开关走）：每只票造一条，一个请求都不发。</summary>
public sealed class MockStockAnnouncementProvider(Func<IReadOnlyCollection<string>> codes) : IStockAnnouncementProvider
{
    public event Action<string>? OnStatus { add { } remove { } }
    public int MaxStocksPerQuery => 30;

    public Task<IReadOnlyDictionary<string, string>> GetOrgIdsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<string, string>>(codes().Distinct().ToDictionary(c => c, c => "mock" + c));

    public Task<IReadOnlyList<StockAnnouncement>> QueryAsync(
        IReadOnlyList<(string Code, string OrgId)> stocks, DateOnly from, DateOnly to,
        string? titleKeyword = null, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StockAnnouncement>>(stocks.Select(s => new StockAnnouncement(
            $"mock-{titleKeyword}{s.Code}-{to:yyyyMMdd}", s.Code, "", to.ToDateTime(TimeOnly.MinValue),
            titleKeyword is null ? "[模拟源] 关于对外投资的公告" : $"[模拟源] 关于股东{titleKeyword}股份的预披露公告",
            titleKeyword is null ? null : "mock", s.OrgId)).ToList());
}

/// <summary>公告原文的离线模拟源：一律给一句"15 个交易日后的 3 个月内"。</summary>
public sealed class MockAnnouncementTextProvider : IAnnouncementTextProvider
{
    public Task<string> FetchTextAsync(string url, CancellationToken ct = default)
        => Task.FromResult("[模拟源] 自本公告披露之日起15个交易日后的3个月内，减持不超过1,000股（占公司总股本的0.1%）。");
}

/// <summary>【外盘行情】的离线模拟源。</summary>
public sealed class MockOverseasQuoteProvider : IOverseasQuoteProvider
{
    public event Action<string>? OnStatus { add { } remove { } }

    public Task<IReadOnlyList<OverseasQuote>> FetchAsync(CancellationToken ct = default)
    {
        var now = DateTime.Now;
        var day = DateOnly.FromDateTime(now).AddDays(-1);
        return Task.FromResult<IReadOnlyList<OverseasQuote>>(OverseasMarketCatalog.All.Select((e, i) => new OverseasQuote(
            e.Symbol, e.Name, day, 100 + i, 100, i, 100, 101 + i, 99, day.ToDateTime(new TimeOnly(16, 0)), true, now)).ToList());
    }
}
