using Memorarias.Domain.Scopes;

namespace Memorarias.Domain.Sessions;

public enum AgentKind
{
    Other,
    ClaudeCode,
    Codex,
    Cursor,
}

public static class AgentKinds
{
    public static AgentKind Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "claude-code" or "claude" or "claudecode" => AgentKind.ClaudeCode,
        "codex" => AgentKind.Codex,
        "cursor" => AgentKind.Cursor,
        _ => AgentKind.Other,
    };
}

public enum ObservationKind
{
    SessionStart,
    UserPrompt,
    ToolUse,
    AssistantStop,
    SessionEnd,
}

/// <summary>Algo que aconteceu numa sessão (um prompt, uma edição, um comando).</summary>
public sealed record Observation(SessionId SessionId, ObservationKind Kind, string Title, string Body, DateTimeOffset At);

public sealed record Session(
    SessionId Id,
    AgentKind Agent,
    Scope Scope,
    DateTimeOffset StartedAt,
    DateTimeOffset LastActivityAt,
    DateTimeOffset? EndedAt)
{
    public bool IsEnded => EndedAt is not null;
}

/// <summary>
/// Recado para o próximo agente: o que a sessão anterior deixou. É uma oferta, não uma ordem:
/// o texto sempre diz que o conteúdo é histórico e precisa ser confirmado.
/// </summary>
public sealed record Handoff(long Id, SessionId SessionId, Scope Scope, string Summary, DateTimeOffset CreatedAt, DateTimeOffset? ConsumedAt);
