using Memorarias.Application.Abstractions;
using Memorarias.Domain.Security;
using Memorarias.Domain.Sessions;

namespace Memorarias.Application.Sessions;

/// <summary>Evento de ciclo de vida de um agente, já em forma neutra (o adaptador de cada agente faz a tradução).</summary>
public sealed record HookEvent(
    string Name,
    string Agent,
    string SessionId,
    string? WorkingDirectory,
    string IdempotencyKey,
    string? Prompt = null,
    string? ToolName = null,
    string? ToolTarget = null,
    DateTimeOffset? At = null,
    string? Response = null);

/// <param name="Responses">Guardar a resposta final do agente em cada turno (curta e sem segredos).</param>
public sealed record CaptureOptions(bool Responses = true);

public enum IngestOutcome
{
    Stored,
    Duplicate,
    Ignored,
}

public sealed record IngestResult(IngestOutcome Outcome, string? AdditionalContext = null);

/// <summary>
/// Entrada de tudo que os agentes mandam. Sanitiza, aplica a política de captura, grava a observação
/// de forma idempotente e, no fim da sessão, dispara o resumo e o handoff.
/// </summary>
public sealed class IngestHookEvent(
    ISessionStore sessions,
    IScopeResolver scopes,
    EndSession endSession,
    BuildSessionContext context,
    TimeProvider clock,
    CaptureOptions? capture = null)
{
    public async Task<IngestResult> ExecuteAsync(HookEvent hook, CancellationToken ct = default)
    {
        if (!SessionId.TryParse(hook.SessionId, out var sessionId))
            throw new ArgumentException("Identificador de sessão inválido.", nameof(hook));
        if (hook.IdempotencyKey.Length is 0 or > 200)
            throw new ArgumentException("Chave de idempotência inválida.", nameof(hook));

        // Hooks ao vivo não trazem hora; a importação de histórico traz a hora original (nunca no futuro).
        var current = clock.GetUtcNow();
        var now = hook.At is { } at && at <= current ? at : current;
        var agent = AgentKinds.Parse(hook.Agent);
        var scope = scopes.Resolve(hook.WorkingDirectory);

        switch (hook.Name)
        {
            case "SessionStart":
                {
                    // Só abrir uma conversa antiga não é trabalho novo: quem reabre (e devolve à consolidação) é o próximo pedido ou edição.
                    await sessions.EnsureSessionAsync(sessionId, agent, scope, now, reopenIfEnded: false, ct);
                    var recorded = await sessions.RecordObservationAsync(hook.IdempotencyKey,
                        new Observation(sessionId, ObservationKind.SessionStart, "Início da sessão", string.Empty, now), ct);
                    var text = await context.ExecuteAsync(scope, sessionId, ct);
                    return new IngestResult(recorded ? IngestOutcome.Stored : IngestOutcome.Duplicate, text);
                }

            case "UserPromptSubmit":
                {
                    var prompt = CapturePolicy.CleanPrompt(hook.Prompt);
                    if (prompt.Length == 0) return new IngestResult(IngestOutcome.Ignored);
                    await sessions.EnsureSessionAsync(sessionId, agent, scope, now, reopenIfEnded: true, ct);
                    return await Record(hook, new Observation(sessionId, ObservationKind.UserPrompt, "Pedido", prompt, now), ct);
                }

            case "PostToolUse":
                {
                    if (!CapturePolicy.ShouldCaptureTool(hook.ToolName)) return new IngestResult(IngestOutcome.Ignored);
                    await sessions.EnsureSessionAsync(sessionId, agent, scope, now, reopenIfEnded: true, ct);
                    var tool = Sanitizer.Clean(hook.ToolName, 40).Trim();
                    return await Record(hook, new Observation(sessionId, ObservationKind.ToolUse, tool, CapturePolicy.CleanTarget(hook.ToolTarget), now), ct);
                }

            case "Stop":
                {
                    await sessions.EnsureSessionAsync(sessionId, agent, scope, now, reopenIfEnded: false, ct);
                    var response = capture is { Responses: false } ? string.Empty : CapturePolicy.CleanResponse(hook.Response);
                    return await Record(hook, new Observation(sessionId, ObservationKind.AssistantStop, "Turno concluído", response, now), ct);
                }

            case "SessionEnd":
                {
                    await sessions.EnsureSessionAsync(sessionId, agent, scope, now, reopenIfEnded: false, ct);
                    var recorded = await sessions.RecordObservationAsync(hook.IdempotencyKey,
                        new Observation(sessionId, ObservationKind.SessionEnd, "Fim da sessão", string.Empty, now), ct);
                    await endSession.ExecuteAsync(sessionId, ct);
                    return new IngestResult(recorded ? IngestOutcome.Stored : IngestOutcome.Duplicate);
                }

            default:
                return new IngestResult(IngestOutcome.Ignored);
        }
    }

    private async Task<IngestResult> Record(HookEvent hook, Observation observation, CancellationToken ct) =>
        new(await sessions.RecordObservationAsync(hook.IdempotencyKey, observation, ct) ? IngestOutcome.Stored : IngestOutcome.Duplicate);
}
