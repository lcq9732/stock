using StockPlatform.Data.Orchestration;
using StockPlatform.Logic.Abstractions;

namespace StockPlatform.Data.Remote;

/// <summary>
/// 按设置文件的 <c>AiProvider</c> 选用哪种方式调 AI（2026-12-28）。
/// **加一种新的调法就在 <see cref="Create"/> 里加一行**，用 AI 的任务不用动。
/// </summary>
public static class AiClientFactory
{
    public const string ClaudeCode = "claude-code";

    public static IAiClient Create(string settingsPath)
    {
        var provider = FetcherSettings.ReadAiProvider(settingsPath);
        var model = FetcherSettings.ReadString(settingsPath, "AiModel")?.Trim();
        return provider switch
        {
            ClaudeCode => new ClaudeCodeAiClient(FetcherSettings.ReadString(settingsPath, "ClaudeCommand")?.Trim(),
                                                 string.IsNullOrEmpty(model) ? ClaudeCodeAiClient.DefaultModel : model),
            _ => new UnknownAiClient(provider),
        };
    }

    /// <summary>设置里写了不认识的名字：不悄悄换成默认的，用到的时候报出来。</summary>
    private sealed class UnknownAiClient(string provider) : IAiClient
    {
        public string Name => provider;
        public Task<AiReply> AskAsync(AiRequest request, CancellationToken ct = default)
            => throw new AiException($"设置文件的 AiProvider 写的是「{provider}」，程序不认识；目前只有 {ClaudeCode}", consumed: false);
    }
}
