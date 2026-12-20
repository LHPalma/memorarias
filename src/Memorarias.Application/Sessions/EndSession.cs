using Memorarias.Application.Abstractions;
using Memorarias.Application.Pages;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Sessions;

namespace Memorarias.Application.Sessions;

/// <summary>
/// Encerra uma sessão: escreve <c>sessions/&lt;id&gt;.md</c> na wiki (resumo por regras) e, só depois,
/// marca a sessão como encerrada e abre o handoff numa única transação.
/// Se a página for gravada e o processo cair antes da transação, repetir o SessionEnd converge sem duplicar nada.
/// </summary>
public sealed class EndSession(ISessionStore sessions, WritePage pages, TimeProvider clock)
{
    private const int MaxObservations = 1_000;

    public async Task<bool> ExecuteAsync(SessionId id, CancellationToken ct = default)
    {
        var session = await sessions.GetSessionAsync(id, ct);
        if (session is null || session.IsEnded) return false;

        var observations = await sessions.GetObservationsAsync(id, MaxObservations, ct);
        // Sessão sem trabalho real (só abriu e fechou) não vale uma página nem um handoff.
        if (!observations.Any(o => o.Kind is ObservationKind.UserPrompt or ObservationKind.ToolUse))
            return await sessions.CompleteSessionAsync(id, clock.GetUtcNow(), string.Empty, ct);

        await pages.ExecuteAsync(new WritePageCommand(
            session.Scope,
            $"sessions/{id}.md",
            SessionDigest.Title(session),
            SessionDigest.BuildPageBody(session, observations),
            ["sessao"]), ct);

        return await sessions.CompleteSessionAsync(id, clock.GetUtcNow(), SessionDigest.BuildHandoff(session, observations), ct);
    }
}
