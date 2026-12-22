using Memorarias.Application.Abstractions;
using Memorarias.Application.Pages;
using Memorarias.Domain.Sessions;

namespace Memorarias.Application.Sessions;

/// <summary>
/// Salva uma sessão, no fim dela ou no meio (salvamento periódico): escreve <c>sessions/&lt;id&gt;.md</c> na wiki
/// (resumo por regras) e, só depois, atualiza a sessão e o handoff numa única transação.
/// Se a página for gravada e o processo cair antes da transação, repetir a chamada converge sem duplicar nada.
/// </summary>
public sealed class EndSession(ISessionStore sessions, WritePage pages, TimeProvider clock)
{
    private const int MaxObservations = 10_000;

    /// <summary>Uma sessão parada há mais tempo que isto ganha página, mas não vira recado para a próxima sessão.</summary>
    public static readonly TimeSpan HandoffMaxAge = TimeSpan.FromDays(7);

    // Sem isto, um salvamento periódico que leu as observações antes do SessionEnd poderia regravar a página com o texto antigo.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<bool> ExecuteAsync(SessionId id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var session = await sessions.GetSessionAsync(id, ct);
            if (session is null || session.IsEnded) return false;
            return await sessions.CompleteSessionAsync(id, clock.GetUtcNow(), await WriteDigestAsync(session, ct), ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Salva uma sessão ainda aberta. Com <paramref name="idleSince"/>, também a encerra se nada aconteceu nela depois desse instante.
    /// </summary>
    public async Task<CheckpointOutcome> CheckpointAsync(SessionId id, DateTimeOffset? idleSince, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Lida antes das observações: o que chegar daqui em diante muda LastActivityAt e fica para o próximo salvamento.
            var session = await sessions.GetSessionAsync(id, ct);
            if (session is null || session.IsEnded) return CheckpointOutcome.Skipped;

            var close = session.LastActivityAt <= idleSince;
            var handoff = await WriteDigestAsync(session, ct);
            if (clock.GetUtcNow() - session.LastActivityAt > HandoffMaxAge) handoff = string.Empty;

            if (!await sessions.SaveCheckpointAsync(id, session.LastActivityAt, handoff, close, ct)) return CheckpointOutcome.Skipped;
            return close ? CheckpointOutcome.Closed : CheckpointOutcome.Saved;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Grava a página e devolve o texto do handoff, vazio se a sessão não teve trabalho real.</summary>
    private async Task<string> WriteDigestAsync(Session session, CancellationToken ct)
    {
        var observations = await sessions.GetObservationsAsync(session.Id, MaxObservations, ct);
        // Sessão sem trabalho real (só abriu e fechou) não vale uma página nem um handoff.
        if (!observations.Any(o => o.Kind is ObservationKind.UserPrompt or ObservationKind.ToolUse)) return string.Empty;

        await pages.ExecuteAsync(new WritePageCommand(
            session.Scope,
            $"sessions/{session.Id}.md",
            SessionDigest.Title(session),
            SessionDigest.BuildPageBody(session, observations),
            ["sessao"]), ct);

        return SessionDigest.BuildHandoff(session, observations);
    }
}

public enum CheckpointOutcome
{
    /// <summary>A sessão já tinha acabado ou voltou a ter atividade no meio do salvamento.</summary>
    Skipped,
    Saved,
    Closed,
}
