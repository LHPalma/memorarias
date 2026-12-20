namespace Memorarias.Application.Abstractions;

public sealed record LlmRequest(string System, string User, int MaxOutputTokens = 4_000);

/// <summary>Falha ao falar com o LLM. A mensagem é segura para mostrar ao usuário (sem chaves nem corpo da requisição).</summary>
public class LlmException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Nenhum LLM está configurado ou disponível; a mensagem diz o que fazer.</summary>
public sealed class LlmUnavailableException(string message) : LlmException(message);

/// <summary>
/// Porta de um modelo de linguagem, só o que a consolidação precisa: um pedido de texto e uma resposta de texto.
/// As implementações (API da Anthropic, CLI do Claude Code) ficam na Infrastructure.Llm.
/// </summary>
public interface ILlmClient
{
    /// <summary>Nome curto para relatórios (ex.: "claude-cli", "anthropic-api").</summary>
    string Name { get; }

    Task<string> CompleteAsync(LlmRequest request, CancellationToken ct);
}
