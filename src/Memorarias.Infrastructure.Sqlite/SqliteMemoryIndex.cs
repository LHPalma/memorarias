using System.Globalization;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Microsoft.Data.Sqlite;

namespace Memorarias.Infrastructure.Sqlite;

/// <summary>Índice derivado das páginas: busca FTS5 com bm25 e histórico de versões.</summary>
public sealed class SqliteMemoryIndex(SqliteDatabase database) : IMemoryIndex
{
    public Task<Page?> GetAsync(Scope scope, PagePath path, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT path, title, body, tags, version, updated_at FROM pages
            WHERE workspace = $w AND category = $c AND project = $p AND path = $path
            """;
        command.Parameters.AddWithValue("$w", scope.Workspace);
        command.Parameters.AddWithValue("$c", scope.Category.DirectoryName());
        command.Parameters.AddWithValue("$p", scope.Project);
        command.Parameters.AddWithValue("$path", path.Value);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return Task.FromResult<Page?>(null);

        return Task.FromResult<Page?>(new Page
        {
            Scope = scope,
            Path = PagePath.Parse(reader.GetString(0)), // caixa original gravada, não a da consulta
            Title = reader.GetString(1),
            Body = reader.GetString(2),
            Tags = SplitTags(reader.GetString(3)),
            Version = reader.GetInt32(4),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
        });
    }

    public Task UpsertAsync(Page page, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            long pageId;
            using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = "SELECT id FROM pages WHERE workspace = $w AND category = $c AND project = $p AND path = $path";
                Bind(find, page);
                pageId = find.ExecuteScalar() is long id ? id : 0;
            }

            using (var save = connection.CreateCommand())
            {
                save.Transaction = transaction;
                save.CommandText = pageId == 0
                    ? """
                      INSERT INTO pages (workspace, category, project, path, title, body, tags, content_hash, version, updated_at)
                      VALUES ($w, $c, $p, $path, $title, $body, $tags, $hash, $version, $updated)
                      RETURNING id
                      """
                    : """
                      UPDATE pages SET title = $title, body = $body, tags = $tags, content_hash = $hash,
                                       version = $version, updated_at = $updated
                      WHERE id = $id
                      RETURNING id
                      """;
                Bind(save, page);
                save.Parameters.AddWithValue("$title", page.Title);
                save.Parameters.AddWithValue("$body", page.Body);
                save.Parameters.AddWithValue("$tags", string.Join(' ', page.Tags));
                save.Parameters.AddWithValue("$hash", page.ContentHash);
                save.Parameters.AddWithValue("$version", page.Version);
                save.Parameters.AddWithValue("$updated", page.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                if (pageId != 0) save.Parameters.AddWithValue("$id", pageId);
                pageId = Convert.ToInt64(save.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using var version = connection.CreateCommand();
            version.Transaction = transaction;
            version.CommandText = """
                INSERT INTO page_versions (page_id, version, title, body, content_hash, created_at)
                VALUES ($id, $version, $title, $body, $hash, $created)
                ON CONFLICT (page_id, version) DO UPDATE SET
                    title = excluded.title, body = excluded.body,
                    content_hash = excluded.content_hash, created_at = excluded.created_at
                """;
            version.Parameters.AddWithValue("$id", pageId);
            version.Parameters.AddWithValue("$version", page.Version);
            version.Parameters.AddWithValue("$title", page.Title);
            version.Parameters.AddWithValue("$body", page.Body);
            version.Parameters.AddWithValue("$hash", page.ContentHash);
            version.Parameters.AddWithValue("$created", page.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            version.ExecuteNonQuery();
            return 0;
        }, ct);

    public Task<IReadOnlyList<PageVersion>> HistoryAsync(Scope scope, PagePath path, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT v.version, v.content_hash, v.created_at
            FROM page_versions v JOIN pages p ON p.id = v.page_id
            WHERE p.workspace = $w AND p.category = $c AND p.project = $p AND p.path = $path
            ORDER BY v.version
            """;
        command.Parameters.AddWithValue("$w", scope.Workspace);
        command.Parameters.AddWithValue("$c", scope.Category.DirectoryName());
        command.Parameters.AddWithValue("$p", scope.Project);
        command.Parameters.AddWithValue("$path", path.Value);

        var versions = new List<PageVersion>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            versions.Add(new PageVersion(reader.GetInt32(0), reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture)));
        return Task.FromResult<IReadOnlyList<PageVersion>>(versions);
    }

    public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchQuery query, CancellationToken ct)
    {
        var match = BuildMatch(query.Text);
        if (match is null) return Task.FromResult<IReadOnlyList<SearchHit>>([]);

        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.path, p.title,
                   snippet(pages_fts, 1, '[', ']', '…', 16) AS snippet,
                   bm25(pages_fts, 5.0, 1.0, 2.0) AS score,
                   p.workspace, p.category, p.project
            FROM pages_fts
            JOIN pages p ON p.id = pages_fts.rowid
            WHERE pages_fts MATCH $match AND ($w IS NULL OR (p.workspace = $w AND p.category = $c AND p.project = $p))
            ORDER BY score
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$match", match);
        command.Parameters.AddWithValue("$w", (object?)query.Scope?.Workspace ?? DBNull.Value);
        command.Parameters.AddWithValue("$c", (object?)query.Scope?.Category.DirectoryName() ?? DBNull.Value);
        command.Parameters.AddWithValue("$p", (object?)query.Scope?.Project ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 100));

        var hits = new List<SearchHit>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            hits.Add(new SearchHit(
                query.Scope ?? ReadScope(reader, 4),
                PagePath.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                // bm25 do SQLite é negativo (menor = melhor); invertemos para "maior = melhor".
                -reader.GetDouble(3)));
        }
        return Task.FromResult<IReadOnlyList<SearchHit>>(hits);
    }

    public Task<IReadOnlyList<PageSummary>> ListAsync(Scope scope, string pathPrefix, int limit, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        // substr em vez de LIKE: '_' em "_rules/" é curinga no LIKE.
        command.CommandText = """
            SELECT path, title, updated_at FROM pages
            WHERE workspace = $w AND category = $c AND project = $p AND substr(path, 1, length($prefix)) = $prefix
            ORDER BY path
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$w", scope.Workspace);
        command.Parameters.AddWithValue("$c", scope.Category.DirectoryName());
        command.Parameters.AddWithValue("$p", scope.Project);
        command.Parameters.AddWithValue("$prefix", pathPrefix);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));

        var pages = new List<PageSummary>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            pages.Add(new PageSummary(PagePath.Parse(reader.GetString(0)), reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture)));
        return Task.FromResult<IReadOnlyList<PageSummary>>(pages);
    }

    public Task<IReadOnlyList<ScopeSummary>> ListScopesAsync(CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT workspace, category, project, COUNT(*) FROM pages
            GROUP BY workspace, category, project
            ORDER BY workspace, category, project
            """;

        var scopes = new List<ScopeSummary>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) scopes.Add(new ScopeSummary(ReadScope(reader, 0), reader.GetInt32(3)));
        return Task.FromResult<IReadOnlyList<ScopeSummary>>(scopes);
    }

    public Task ResetAsync(CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM pages;"; // cascata limpa o histórico; triggers limpam o FTS
            command.ExecuteNonQuery();
            return 0;
        }, ct);

    /// <summary>
    /// Transforma texto livre em uma consulta FTS5 segura: cada palavra vira um termo entre aspas com prefixo,
    /// unidos por OR. Evita que o usuário (ou um agente) injete operadores do FTS5.
    /// </summary>
    internal static string? BuildMatch(string text)
    {
        var terms = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) current.Append(c);
            else Flush();
        }
        Flush();
        return terms.Count == 0 ? null : string.Join(" OR ", terms.Distinct().Take(16));

        void Flush()
        {
            if (current.Length >= 2) terms.Add($"\"{current}\"*");
            current.Clear();
        }
    }

    /// <summary>Lê workspace, category e project a partir da coluna <paramref name="first"/>.</summary>
    private static Scope ReadScope(SqliteDataReader reader, int first)
    {
        ScopeCategories.TryParse(reader.GetString(first + 1), out var category);
        return Scope.FromDirectories(reader.GetString(first), category, reader.GetString(first + 2));
    }

    private static void Bind(SqliteCommand command, Page page)
    {
        command.Parameters.AddWithValue("$w", page.Scope.Workspace);
        command.Parameters.AddWithValue("$c", page.Scope.Category.DirectoryName());
        command.Parameters.AddWithValue("$p", page.Scope.Project);
        command.Parameters.AddWithValue("$path", page.Path.Value);
    }

    private static IReadOnlyList<string> SplitTags(string tags) =>
        tags.Length == 0 ? [] : tags.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
