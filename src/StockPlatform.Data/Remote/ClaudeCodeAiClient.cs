using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StockPlatform.Logic.Abstractions;

namespace StockPlatform.Data.Remote;

/// <summary>
/// 用本机的 Claude Code 命令调 AI（2026-12-28，见 doc/premarket-plan-design.md §12.7）。用的是本机 Claude 登录的额度，不用密钥。
///
/// 只当"问一句答一句"用：不给工具、不加载本机设置和插件、不留会话记录，工作目录是个空文件夹——
/// 材料是外面抓来的文字，里面就算藏着指令，它也碰不到本机的任何东西。
/// </summary>
/// <param name="command">命令的完整路径；null＝到 PATH 里找 claude.exe。</param>
public sealed class ClaudeCodeAiClient(string? command, string model, TimeSpan? timeout = null) : IAiClient
{
    public const string DefaultModel = "claude-opus-5-6";
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(5);

    public string Name => "Claude Code";

    public async Task<AiReply> AskAsync(AiRequest request, CancellationToken ct = default)
    {
        var exe = Find(command) ?? throw new AiException(
            string.IsNullOrWhiteSpace(command)
                ? "找不到 claude 命令：先装 Claude Code，或者在设置文件的 ClaudeCommand 里写上 claude.exe 的完整路径"
                : $"设置文件里 ClaudeCommand 指的文件不存在：{command}", consumed: false);

        var dir = Path.Combine(Path.GetTempPath(), "StockPlatform-ai-empty");
        Directory.CreateDirectory(dir);
        // 要求写进临时文件再传：本机的 claude 可能经一层 .cmd 转发（nvm 就是），那时参数里有换行会直接报错
        var systemFile = Path.Combine(Path.GetTempPath(), $"StockPlatform-ai-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(systemFile, request.System, new UTF8Encoding(false), ct);
        try { return await RunAsync(exe, dir, systemFile, request, ct); }
        finally { try { File.Delete(systemFile); } catch (IOException) { } }
    }

    private async Task<AiReply> RunAsync(string exe, string dir, string systemFile, AiRequest request, CancellationToken ct)
    {
        using var p = new Process { StartInfo = StartInfo(exe, dir, model, systemFile, request.JsonSchema) };
        try { p.Start(); }
        catch (Win32Exception ex) { throw new AiException($"claude 命令启动不了：{ex.Message}", consumed: false, ex); }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        try
        {
            var stdout = p.StandardOutput.ReadToEndAsync(limit.Token);
            var stderr = p.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await p.StandardInput.WriteAsync(request.Prompt.AsMemory(), limit.Token);
                p.StandardInput.Close();
            }
            catch (IOException) { /* 它没读完就退出了，原因在输出里 */ }
            await p.WaitForExitAsync(limit.Token);
            return Parse(await stdout, await stderr, p.ExitCode, model);
        }
        catch (OperationCanceledException)
        {
            // 只结束自己启动的这一个（连它的子进程）
            try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            ct.ThrowIfCancellationRequested();
            throw new AiException($"claude 命令 {_timeout.TotalMinutes:0.#} 分钟没有返回，已结束这次调用", consumed: true);
        }
    }

    internal static ProcessStartInfo StartInfo(string exe, string dir, string model, string systemFile, string jsonSchema)
    {
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
        };
        foreach (var a in (string[])
                 [
                     "-p", "--model", model, "--effort", "medium", "--output-format", "json", "--json-schema", jsonSchema.ReplaceLineEndings(""),
                     "--tools", "", "--safe-mode", "--strict-mcp-config", "--setting-sources", "", "--disable-slash-commands",
                     "--no-session-persistence", "--system-prompt-file", systemFile,
                 ])
            info.ArgumentList.Add(a);

        // 本程序可能是从别的 Claude 程序里启动的，那些变量会让它连到别处；ANTHROPIC_API_KEY 会让它改走按量付费。
        // 登录信息放在哪、长期令牌这两个是用户自己配的，要留着。
        foreach (var name in info.Environment.Keys.ToList())
            if ((name.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase))
                && !name.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("CLAUDE_CODE_OAUTH_TOKEN", StringComparison.OrdinalIgnoreCase))
                info.Environment.Remove(name);
        // 每次都是全新的材料，缓存用不上，写缓存反而加倍算额度
        info.Environment["DISABLE_PROMPT_CACHING"] = "1";
        return info;
    }

    internal static string? Find(string? command)
    {
        if (!string.IsNullOrWhiteSpace(command)) return File.Exists(command) ? command : null;
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(d.Trim().Trim('"'), "claude.exe");
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { /* PATH 里有写坏的一段 */ }
        }
        return null;
    }

    internal static AiReply Parse(string stdout, string stderr, int exitCode, string model)
    {
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            int input = 0, output = 0;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                int N(string n) => u.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : 0;
                input = N("input_tokens") + N("cache_creation_input_tokens") + N("cache_read_input_tokens");
                output = N("output_tokens");
            }
            bool isError = root.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True;
            if (!isError && exitCode == 0 && root.TryGetProperty("structured_output", out var so) && so.ValueKind == JsonValueKind.Object)
                return new AiReply(so.GetRawText(), model, input, output,
                    root.TryGetProperty("total_cost_usd", out var c) && c.TryGetDouble(out var usd) ? usd : null);

            var why = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : "";
            throw Fail(isError || why.Length > 0 ? why : "没有按约定的格式回话", output > 0);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw Fail(stderr.Length > 0 ? stderr : stdout.Length > 0 ? stdout : $"没有输出，退出码 {exitCode}", false);
        }
    }

    private static AiException Fail(string why, bool consumed)
    {
        why = why.ReplaceLineEndings(" ").Trim();
        if (why.Length > 200) why = why[..200] + "…";
        bool Has(params string[] words) => words.Any(w => why.Contains(w, StringComparison.OrdinalIgnoreCase));
        var hint = Has("/login", "log in", "logged in", "authenticat", "oauth") ? "Claude Code 没登录或登录过期了，打开终端运行 claude 重新登录。"
            : Has("limit") ? "Claude 的额度可能用完了，等恢复后再跑。" : "";
        return new AiException($"Claude Code 调用失败：{hint}{why}", consumed);
    }
}
