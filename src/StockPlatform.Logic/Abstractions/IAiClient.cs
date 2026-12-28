namespace StockPlatform.Logic.Abstractions;

/// <summary>问 AI 的一次请求：要求、材料、回话必须符合的格式。</summary>
/// <param name="System">要它做什么、守什么规矩。</param>
/// <param name="Prompt">材料。来自外部的文字放这里，不放 <paramref name="System"/>。</param>
/// <param name="JsonSchema">回话的 JSON Schema。</param>
public sealed record AiRequest(string System, string Prompt, string JsonSchema);

/// <param name="Json">回话正文，JSON 文本。**格式对不等于内容对，内容由调用方核对。**</param>
/// <param name="CostUsd">对方报的折算费用（美元）；报不出来为 null。</param>
public sealed record AiReply(string Json, string Model, int InputTokens, int OutputTokens, double? CostUsd);

/// <summary>AI 没给出能用的回话。消息直接给用户看，要写清原因和怎么办。</summary>
/// <param name="consumed">这次有没有可能已经用掉额度（超时、回话不合格都算）。用来算当天调了几次。</param>
public sealed class AiException(string message, bool consumed, Exception? inner = null) : Exception(message, inner)
{
    public bool Consumed { get; } = consumed;
}

/// <summary>
/// 调 AI 的统一入口（2026-12-28，用户要求做成可替换的）。
///
/// 用 AI 的任务只认这个接口，不知道背后是 Claude Code 命令还是别家的接口。
/// **换一种调法＝加一个实现类 + 在 AiClientFactory 里登记一行 + 改设置文件的 AiProvider**，
/// 任务、核对、页面都不用动。所以这里不放任何一家特有的东西。
/// </summary>
public interface IAiClient
{
    /// <summary>显示用的名字，例如"Claude Code"。</summary>
    string Name { get; }

    /// <summary>问一次，不带上下文。拿不到能用的回话就抛 <see cref="AiException"/>；取消照常抛取消。</summary>
    Task<AiReply> AskAsync(AiRequest request, CancellationToken ct = default);
}
