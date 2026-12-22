using System.Globalization;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Sessions;
using Microsoft.Data.Sqlite;

namespace Memorarias.Infrastructure.Sqlite;

public sealed class SqliteSessionStore(SqliteDatabase database) : ISessionStore
{
    public Task<Session> EnsureSessionAsync(SessionId id, AgentKind agent, Scope scope, DateTimeOffset now, bool reopenIfEnded, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO sessions (id, agent, workspace, category, project, started_at, last_activity_at)
                    VALUES ($id, $agent, $w, $c, $p, $now, $now)
                    ON CONFLICT (id) DO UPDATE SET
                        last_activity_at = excluded.last_activity_at,
                        ended_at = CASE WHEN $reopen = 1 THEN NULL ELSE sessions.ended_at END,
                        consolidated_at = CASE WHEN $reopen = 1 THEN NULL ELSE sessions.consolidated_at END
                    """;
                insert.Parameters.AddWithValue("$id", id.Value);
                insert.Parameters.AddWithValue("$agent", agent.ToString());
                insert.Parameters.AddWithValue("$w", scope.Workspace);
                insert.Parameters.AddWithValue("$c", scope.Category.DirectoryName());
                insert.Parameters.AddWithValue("$p", scope.Project);
                insert.Parameters.AddWithValue("$now", Format(now));
                insert.Parameters.AddWithValue("$reopen", reopenIfEnded ? 1 : 0);
                insert.ExecuteNonQuery();
            }
            return ReadSession(connection, transaction, id)!;
        }, ct);

    public Task<Session?> GetSessionAsync(SessionId id, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        return Task.FromResult(ReadSession(connection, null, id));
    }

    public Task<bool> RecordObservationAsync(string idempotencyKey, Observation observation, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO observations (session_id, kind, title, body, at, idempotency_key)
                VALUES ($session, $kind, $title, $body, $at, $key)
                ON CONFLICT (idempotency_key) DO NOTHING
                """;
            command.Parameters.AddWithValue("$session", observation.SessionId.Value);
            command.Parameters.AddWithValue("$kind", observation.Kind.ToString());
            command.Parameters.AddWithValue("$title", observation.Title);
            command.Parameters.AddWithValue("$body", observation.Body);
            command.Parameters.AddWithValue("$at", Format(observation.At));
            command.Parameters.AddWithValue("$key", idempotencyKey);
            var inserted = command.ExecuteNonQuery() == 1;

            if (inserted)
            {
                using var touch = connection.CreateCommand();
                touch.Transaction = transaction;
                touch.CommandText = "UPDATE sessions SET last_activity_at = $at WHERE id = $session";
                touch.Parameters.AddWithValue("$at", Format(observation.At));
                touch.Parameters.AddWithValue("$session", observation.SessionId.Value);
                touch.ExecuteNonQuery();
            }
            return inserted;
        }, ct);

    public Task<IReadOnlyList<Observation>> GetObservationsAsync(SessionId id, int limit, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT kind, title, body, at FROM observations
            WHERE session_id = $session ORDER BY id LIMIT $limit
            """;
        command.Parameters.AddWithValue("$session", id.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10_000));

        var result = new List<Observation>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new Observation(id, Enum.Parse<ObservationKind>(reader.GetString(0)), reader.GetString(1),
                reader.GetString(2), Parse(reader.GetString(3))));
        return Task.FromResult<IReadOnlyList<Observation>>(result);
    }

    public Task<bool> CompleteSessionAsync(SessionId id, DateTimeOffset at, string handoffSummary, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            // CAS: só quem encontra a sessão aberta consegue encerrar; as demais chamadas viram no-op.
            using var end = connection.CreateCommand();
            end.Transaction = transaction;
            end.CommandText = "UPDATE sessions SET ended_at = $at WHERE id = $id AND ended_at IS NULL RETURNING workspace, category, project";
            end.Parameters.AddWithValue("$at", Format(at));
            end.Parameters.AddWithValue("$id", id.Value);

            return UpdateSessionAndHandoff(connection, transaction, end, id, at, handoffSummary);
        }, ct);

    public Task<IReadOnlyList<SessionId>> GetCheckpointCandidatesAsync(DateTimeOffset? idleSince, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id FROM sessions
            WHERE ended_at IS NULL AND (checkpointed_at IS NOT last_activity_at OR last_activity_at <= $idle)
            ORDER BY last_activity_at, id
            """;
        command.Parameters.AddWithValue("$idle", idleSince is { } idle ? Format(idle) : DBNull.Value);

        var result = new List<SessionId>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(SessionId.Parse(reader.GetString(0)));
        return Task.FromResult<IReadOnlyList<SessionId>>(result);
    }

    public Task<bool> SaveCheckpointAsync(SessionId id, DateTimeOffset activity, string handoffSummary, bool close, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            // CAS: encerrar exige que nada tenha chegado desde a leitura; só salvar não exige, porque a novidade fica para a próxima rodada.
            using var save = connection.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = """
                UPDATE sessions SET checkpointed_at = $activity, ended_at = CASE WHEN $close = 1 THEN $activity END
                WHERE id = $id AND ended_at IS NULL AND ($close = 0 OR last_activity_at = $activity)
                RETURNING workspace, category, project
                """;
            save.Parameters.AddWithValue("$activity", Format(activity));
            save.Parameters.AddWithValue("$close", close ? 1 : 0);
            save.Parameters.AddWithValue("$id", id.Value);

            // O handoff leva a hora da atividade: uma sessão velha encerrada agora não passa na frente de uma mais recente.
            return UpdateSessionAndHandoff(connection, transaction, save, id, activity, handoffSummary);
        }, ct);

    /// <summary>Roda o UPDATE da sessão (que devolve o escopo dela) e, se ele valeu, grava o handoff.</summary>
    private static bool UpdateSessionAndHandoff(SqliteConnection connection, SqliteTransaction transaction, SqliteCommand update,
        SessionId id, DateTimeOffset at, string handoffSummary)
    {
        string workspace, category, project;
        using (var reader = update.ExecuteReader())
        {
            if (!reader.Read()) return false;
            workspace = reader.GetString(0);
            category = reader.GetString(1);
            project = reader.GetString(2);
        }

        if (handoffSummary.Length > 0)
        {
            using var handoff = connection.CreateCommand();
            handoff.Transaction = transaction;
            // Um recado já entregue só volta a valer se mudou: salvar de novo o mesmo texto não o entrega duas vezes.
            handoff.CommandText = """
                INSERT INTO handoffs (session_id, workspace, category, project, summary, created_at)
                VALUES ($id, $w, $c, $p, $summary, $at)
                ON CONFLICT (session_id) DO UPDATE SET
                    summary = excluded.summary, created_at = excluded.created_at,
                    consumed_at = CASE WHEN handoffs.summary = excluded.summary THEN handoffs.consumed_at END
                """;
            handoff.Parameters.AddWithValue("$id", id.Value);
            handoff.Parameters.AddWithValue("$w", workspace);
            handoff.Parameters.AddWithValue("$c", category);
            handoff.Parameters.AddWithValue("$p", project);
            handoff.Parameters.AddWithValue("$summary", handoffSummary);
            handoff.Parameters.AddWithValue("$at", Format(at));
            handoff.ExecuteNonQuery();
        }
        return true;
    }

    public Task<Handoff?> GetOpenHandoffAsync(Scope scope, SessionId? excluding, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, session_id, summary, created_at FROM handoffs
            WHERE workspace = $w AND category = $c AND project = $p AND consumed_at IS NULL
              AND ($excluding IS NULL OR session_id <> $excluding)
            ORDER BY created_at DESC, id DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$w", scope.Workspace);
        command.Parameters.AddWithValue("$c", scope.Category.DirectoryName());
        command.Parameters.AddWithValue("$p", scope.Project);
        command.Parameters.AddWithValue("$excluding", excluding is { } e ? e.Value : DBNull.Value);

        using var reader = command.ExecuteReader();
        return Task.FromResult<Handoff?>(!reader.Read()
            ? null
            : new Handoff(reader.GetInt64(0), SessionId.Parse(reader.GetString(1)), scope, reader.GetString(2), Parse(reader.GetString(3)), null));
    }

    public Task MarkHandoffConsumedAsync(long handoffId, DateTimeOffset at, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE handoffs SET consumed_at = $at WHERE id = $id AND consumed_at IS NULL";
            command.Parameters.AddWithValue("$at", Format(at));
            command.Parameters.AddWithValue("$id", handoffId);
            command.ExecuteNonQuery();
            return 0;
        }, ct);

    public Task<IReadOnlyList<Session>> GetPendingConsolidationAsync(int limit, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, agent, workspace, category, project, started_at, last_activity_at, ended_at FROM sessions
            WHERE ended_at IS NOT NULL AND consolidated_at IS NULL
            ORDER BY ended_at, id LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1_000));

        var result = new List<Session>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new Session(
                SessionId.Parse(reader.GetString(0)),
                Enum.Parse<AgentKind>(reader.GetString(1)),
                ScopeFrom(reader.GetString(2), reader.GetString(3), reader.GetString(4)),
                Parse(reader.GetString(5)),
                Parse(reader.GetString(6)),
                Parse(reader.GetString(7))));
        return Task.FromResult<IReadOnlyList<Session>>(result);
    }

    public Task MarkConsolidatedAsync(IReadOnlyCollection<SessionId> ids, DateTimeOffset at, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            foreach (var id in ids)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE sessions SET consolidated_at = $at WHERE id = $id AND ended_at IS NOT NULL";
                command.Parameters.AddWithValue("$at", Format(at));
                command.Parameters.AddWithValue("$id", id.Value);
                command.ExecuteNonQuery();
            }
            return 0;
        }, ct);

    private static Scope ScopeFrom(string workspace, string category, string project) =>
        Scope.FromDirectories(workspace, ScopeCategories.TryParse(category, out var parsed) ? parsed : ScopeCategory.Projects, project);

    private static Session? ReadSession(SqliteConnection connection, SqliteTransaction? transaction, SessionId id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT agent, workspace, category, project, started_at, last_activity_at, ended_at FROM sessions WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.Value);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return new Session(
            id,
            Enum.Parse<AgentKind>(reader.GetString(0)),
            ScopeFrom(reader.GetString(1), reader.GetString(2), reader.GetString(3)),
            Parse(reader.GetString(4)),
            Parse(reader.GetString(5)),
            reader.IsDBNull(6) ? null : Parse(reader.GetString(6)));
    }

    private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
