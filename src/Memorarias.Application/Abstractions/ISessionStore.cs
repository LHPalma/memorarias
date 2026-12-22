using Memorarias.Domain.Scopes;
using Memorarias.Domain.Sessions;

namespace Memorarias.Application.Abstractions;

/// <summary>
/// Estado operacional das sessões (observações e handoffs). Diferente do índice de páginas, isto não
/// é derivado da wiki: o que importa de uma sessão encerrada já foi resumido numa página.
/// </summary>
public interface ISessionStore
{
    /// <summary>Cria a sessão se não existir. Se estava encerrada e o agente voltou (resume), reabre.</summary>
    Task<Session> EnsureSessionAsync(SessionId id, AgentKind agent, Scope scope, DateTimeOffset now, bool reopenIfEnded, CancellationToken ct);

    Task<Session?> GetSessionAsync(SessionId id, CancellationToken ct);

    /// <summary>Grava a observação. Devolve false se a chave de idempotência já foi usada (reenvio).</summary>
    Task<bool> RecordObservationAsync(string idempotencyKey, Observation observation, CancellationToken ct);

    Task<IReadOnlyList<Observation>> GetObservationsAsync(SessionId id, int limit, CancellationToken ct);

    /// <summary>
    /// Numa única transação: marca a sessão como encerrada (só se ainda estava aberta) e grava o handoff.
    /// Devolve false se outra chamada já encerrou a sessão.
    /// </summary>
    Task<bool> CompleteSessionAsync(SessionId id, DateTimeOffset at, string handoffSummary, CancellationToken ct);

    /// <summary>
    /// Sessões abertas que mudaram desde o último salvamento ou que estão paradas desde <paramref name="idleSince"/>
    /// (null ignora as paradas), da atividade mais antiga para a mais nova.
    /// </summary>
    Task<IReadOnlyList<SessionId>> GetCheckpointCandidatesAsync(DateTimeOffset? idleSince, CancellationToken ct);

    /// <summary>
    /// Numa única transação: registra que a sessão está salva até <paramref name="activity"/> (a última atividade lida),
    /// grava o handoff e, se <paramref name="close"/>, encerra a sessão. Devolve false, sem mudar nada, se ela já foi
    /// encerrada ou se era para encerrar e chegou atividade nova.
    /// </summary>
    Task<bool> SaveCheckpointAsync(SessionId id, DateTimeOffset activity, string handoffSummary, bool close, CancellationToken ct);

    /// <summary>Handoff mais recente ainda não entregue neste escopo, ignorando o de uma sessão específica.</summary>
    Task<Handoff?> GetOpenHandoffAsync(Scope scope, SessionId? excluding, CancellationToken ct);

    Task MarkHandoffConsumedAsync(long handoffId, DateTimeOffset at, CancellationToken ct);

    /// <summary>Sessões encerradas que ainda não passaram pela consolidação, da mais antiga para a mais nova.</summary>
    Task<IReadOnlyList<Session>> GetPendingConsolidationAsync(int limit, CancellationToken ct);

    Task MarkConsolidatedAsync(IReadOnlyCollection<SessionId> ids, DateTimeOffset at, CancellationToken ct);
}
