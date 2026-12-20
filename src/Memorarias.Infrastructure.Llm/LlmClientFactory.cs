using Memorarias.Application.Abstractions;

namespace Memorarias.Infrastructure.Llm;

/// <summary>Sem LLM configurado: toda chamada explica como configurar. Evita um servidor que falha só na hora de consolidar.</summary>
public sealed class NoLlmClient(string reason) : ILlmClient
{
    public string Name => "nenhum";

    public Task<string> CompleteAsync(LlmRequest request, CancellationToken ct) =>
        throw new LlmUnavailableException(reason);
}

/// <summary>
/// Escolhe o LLM da consolidação. <c>MEMORARIAS_LLM</c> = <c>claude-cli</c>, <c>anthropic</c> ou <c>none</c>.
/// Sem a variável: usa o <c>claude</c> do PATH (seu login do Claude Code) e, se não houver, a ANTHROPIC_API_KEY.
/// </summary>
public static class LlmClientFactory
{
    public const string NoneHelp =
        "nenhum LLM disponível. Instale o Claude Code (comando claude no PATH) ou defina ANTHROPIC_API_KEY; " +
        "para forçar um deles use MEMORARIAS_LLM=claude-cli ou MEMORARIAS_LLM=anthropic.";

    public static ILlmClient Create(Func<string, string?> env, Func<string, string?> findOnPath, HttpClient? http = null)
    {
        var choice = env("MEMORARIAS_LLM")?.Trim().ToLowerInvariant();
        var model = env("MEMORARIAS_LLM_MODEL")?.Trim();
        var key = env("ANTHROPIC_API_KEY")?.Trim();
        var claude = findOnPath("claude");

        switch (choice)
        {
            case "none":
                return new NoLlmClient("a consolidação está desligada (MEMORARIAS_LLM=none).");
            case "claude-cli":
                return claude is null
                    ? new NoLlmClient("MEMORARIAS_LLM=claude-cli, mas o comando claude não está no PATH.")
                    : new ClaudeCliClient(claude, model);
            case "anthropic":
                return string.IsNullOrEmpty(key)
                    ? new NoLlmClient("MEMORARIAS_LLM=anthropic, mas ANTHROPIC_API_KEY não está definida.")
                    : Api(key);
            case null or "":
                if (claude is not null) return new ClaudeCliClient(claude, model);
                return string.IsNullOrEmpty(key) ? new NoLlmClient(NoneHelp) : Api(key);
            default:
                return new NoLlmClient($"MEMORARIAS_LLM='{choice}' não é válido (use claude-cli, anthropic ou none).");
        }

        AnthropicApiClient Api(string apiKey) => new(http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) }, apiKey,
            string.IsNullOrEmpty(model) ? AnthropicApiClient.DefaultModel : model);
    }

    /// <summary>Procura um executável no PATH (no Windows tenta .exe e .cmd).</summary>
    public static string? FindOnPath(string name)
    {
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd" } : new[] { string.Empty };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(dir.Trim('"'), name + extension);
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }
}
