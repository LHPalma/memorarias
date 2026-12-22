using Memorarias.Application.Abstractions;
using Memorarias.Domain.Sessions;

namespace Memorarias.Application.Sessions;

public sealed record CheckpointFailure(SessionId Session, Exception Error);

public sealed record CheckpointReport(int Saved, int Closed, IReadOnlyList<CheckpointFailure> Failures);

/// <summary>
/// Uma rodada do salvamento periódico: salva as sessões abertas com novidade desde a última rodada e encerra as paradas.
/// Existe porque nem todo agente avisa que a sessão acabou (no app desktop não há /exit, e a janela pode só ser fechada).
/// Encerrar por inatividade é reversível: um novo pedido na mesma sessão a reabre.
/// </summary>
public sealed class CheckpointSessions(ISessionStore sessions, EndSession endSession, TimeProvider clock)
{
    /// <param name="idleAfter">Tempo sem atividade para encerrar a sessão; null nunca encerra.</param>
    public async Task<CheckpointReport> ExecuteAsync(TimeSpan? idleAfter, CancellationToken ct = default)
    {
        DateTimeOffset? idleSince = idleAfter is { } idle ? clock.GetUtcNow() - idle : null;
        var saved = 0;
        var closed = 0;
        var failures = new List<CheckpointFailure>();

        foreach (var id in await sessions.GetCheckpointCandidatesAsync(idleSince, ct))
        {
            try
            {
                switch (await endSession.CheckpointAsync(id, idleSince, ct))
                {
                    case CheckpointOutcome.Saved: saved++; break;
                    case CheckpointOutcome.Closed: closed++; break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(new CheckpointFailure(id, ex)); // uma sessão com problema não impede as outras; a próxima rodada tenta de novo
            }
        }

        return new CheckpointReport(saved, closed, failures);
    }
}
