using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;

namespace StockPlatform.Data.Remote;

/// <summary>【财经快讯】的离线模拟源（跟 OfflineMock 总开关走）。</summary>
public sealed class MockNewsFlashProvider : INewsFlashProvider
{
    public string Source => "em";
    public string DisplayName => "模拟快讯";
    public event Action<string>? OnStatus { add { } remove { } }

    public Task<(IReadOnlyList<NewsFlash> Rows, string? Gap)> FetchSinceAsync(DateTime since, CancellationToken ct = default)
    {
        var now = DateTime.Now;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        return Task.FromResult<(IReadOnlyList<NewsFlash>, string?)>((
            [new NewsFlash($"em:mock{now:yyyyMMddHHmmss}", "em", now, "[模拟源] 某部委发布一项政策", "[模拟源] 内容", null)], null));
    }
}

/// <summary>离线模拟的 AI：固定选第 1 条，一次调用都不发。</summary>
public sealed class MockAiClient : IAiClient
{
    public string Name => "模拟 AI";
    public Task<AiReply> AskAsync(AiRequest request, CancellationToken ct = default) => Task.FromResult(new AiReply(
        """{"items":[{"nature":"official","fact":"[模拟源] 某部委发布一项政策","ids":[1],"boards":[]}]}""", "mock", 0, 0, 0));
}
