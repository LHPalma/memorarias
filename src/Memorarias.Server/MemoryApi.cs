using Memorarias.Application.Abstractions;
using Memorarias.Application.Consolidation;
using Memorarias.Application.Indexing;
using Memorarias.Application.Pages;
using Memorarias.Application.Search;
using Memorarias.Application.Search.Semantic;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Memorarias.Server;

public sealed record SearchRequest(string Query, string? Cwd = null, int? Limit = null);

public sealed record SemanticSyncRequest(int? MaxPages = null);

public sealed record PageRequest(string Path, string? Scope = null, string? Cwd = null);

public sealed record WriteRequest(string Path, string Title, string Body, string[]? Tags = null, string? Scope = null, string? Cwd = null);

/// <summary>Gravação em escopo explícito, só para importação em lote pelo CLI (<c>Workspace</c> nulo = perfil global).</summary>
public sealed record ImportPageRequest(string? Workspace, string? Project, string Path, string Title, string Body, string[]? Tags = null, string? Kind = null);

public sealed record IndexScope(string? Workspace, string? Project, string? Kind = null);

/// <summary>Fim de uma importação: reconstrói os mapas (<c>_index.md</c>) e registra uma linha no <c>_log.md</c> de cada escopo tocado.</summary>
public sealed record RebuildIndexesRequest(string? Note = null, IndexScope[]? Scopes = null);

public sealed record ConsolidateRequest(bool DryRun = false, int? Limit = null);

public sealed record ListRequest(string? Prefix = null, string? Scope = null, string? Cwd = null, int? Limit = null);

/// <summary>
/// API que o servidor MCP (processo stdio lançado pelo agente) usa. O servidor local continua sendo o único dono
/// do banco e da wiki; quem fala MCP só traduz. O projeto vem do <c>cwd</c> do agente, não de um palpite do modelo.
/// </summary>
public static class MemoryApi
{
    public const string GlobalScope = "global";
    public const string ProjectScope = "project";

    /// <summary>Seções que só o sistema escreve: o agente não pode forjar o histórico de sessões.</summary>
    private static readonly string[] ReservedPrefixes = ["sessions/"];

    private static bool IsReserved(PagePath path) =>
        path.IsGenerated || ReservedPrefixes.Any(prefix => path.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    public static IEndpointRouteBuilder MapMemoryApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireRateLimiting(HookEndpoints.RateLimitPolicy).RequireToken();

        api.MapPost("/search", async (SearchRequest request, IScopeResolver scopes, SearchMemory search, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Query)) return Results.BadRequest(new { error = "consulta vazia" });
            var scope = scopes.Resolve(request.Cwd);
            var result = await search.ExecuteAsync(request.Query, scope, Math.Clamp(request.Limit ?? 8, 1, 25), ct);
            return Results.Json(new { scope = scope.ToString(), project = result.ProjectHits.Select(Hit), global = result.GlobalHits.Select(Hit), notes = result.Notes ?? [] });
        });

        // Busca semântica: estado e sincronização dos vetores. Rotina do usuário (CLI), fora do MCP.
        api.MapPost("/semantic/status", async (SemanticConfig config, IEmbedder embedder, SemanticIndexer indexer, SemanticSyncState state, CancellationToken ct) =>
        {
            var stats = await indexer.StatsAsync(ct);
            return Results.Json(new
            {
                enabled = embedder.IsEnabled,
                model = embedder.ModelId,
                modelDirectory = config.ModelDirectory,
                minScore = config.Settings.MinScore,
                margin = config.Settings.RelativeMargin,
                pages = stats.Pages,
                pagesWithVectors = stats.PagesWithVectors,
                chunks = stats.Chunks,
                lastSyncAt = state.LastSyncAt,
                lastError = state.LastError,
            });
        });

        api.MapPost("/semantic/sync", async (SemanticSyncRequest request, SemanticIndexer indexer, SemanticSyncState state, CancellationToken ct) =>
        {
            await state.Gate.WaitAsync(ct);
            try
            {
                var result = await indexer.SyncAsync(request.MaxPages ?? SemanticIndexer.DefaultBatch, ct);
                state.LastError = null;
                state.LastSyncAt = DateTimeOffset.UtcNow;
                return Results.Json(result);
            }
            catch (EmbedderUnavailableException ex)
            {
                state.LastError = ex.Message;
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            finally
            {
                state.Gate.Release();
            }
        });

        api.MapPost("/read", async (PageRequest request, IScopeResolver scopes, ReadPage read, CancellationToken ct) =>
        {
            if (!TryScope(request.Scope, request.Cwd, scopes, out var scope, out var error)) return Results.BadRequest(new { error });
            if (!PagePath.TryParse(request.Path, out _, out var pathError)) return Results.BadRequest(new { error = pathError });

            var page = await read.ExecuteAsync(scope, request.Path, ct);
            return page is null
                ? Results.NotFound(new { error = $"página não encontrada em {scope}: {request.Path}" })
                : Results.Json(new
                {
                    scope = scope.ToString(),
                    path = page.Path.Value,
                    title = page.Title,
                    body = page.Body,
                    tags = page.Tags,
                    version = page.Version,
                    updated = page.UpdatedAt,
                });
        });

        api.MapPost("/write", async (WriteRequest request, IScopeResolver scopes, WritePage write, CancellationToken ct) =>
        {
            if (!TryScope(request.Scope, request.Cwd, scopes, out var scope, out var error)) return Results.BadRequest(new { error });
            if (!PagePath.TryParse(request.Path, out var path, out var pathError)) return Results.BadRequest(new { error = pathError });
            if (IsReserved(path))
                return Results.BadRequest(new { error = "sessions/, _index.md e _log.md são gerados pelo sistema e não aceitam escrita manual" });
            // O perfil global só recebe preferências ("profile/..."): conhecimento de projeto não vaza para todos os projetos.
            if (scope.Kind == ScopeKind.Global && !path.Value.StartsWith("profile/", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "no escopo global só é possível escrever em profile/" });

            var result = await write.ExecuteAsync(new WritePageCommand(scope, request.Path, request.Title, request.Body, request.Tags), ct);
            return Results.Json(new { scope = scope.ToString(), path = result.Path.Value, version = result.Version, changed = result.Changed });
        });

        // Importação: o CLI informa o escopo (workspace/projeto) em vez de deduzi-lo de uma pasta. As mesmas travas
        // do /write valem aqui, e o conteúdo passa pelo mesmo WritePage (sanitização, versão, git).
        api.MapPost("/import", async (ImportPageRequest request, WritePage write, CancellationToken ct) =>
        {
            Scope scope;
            try
            {
                if (request.Kind is not null && !ScopeCategories.TryParse(request.Kind, out _))
                    return Results.BadRequest(new { error = "kind deve ser 'projetos' ou 'areas'" });
                var category = ScopeCategories.TryParse(request.Kind, out var parsed) ? parsed : ScopeCategory.Projects;
                scope = request.Workspace is null && request.Project is null
                    ? Scope.Global
                    : Scope.ForProject(request.Workspace ?? string.Empty, request.Project ?? string.Empty, category);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            if (!PagePath.TryParse(request.Path, out var path, out var pathError)) return Results.BadRequest(new { error = pathError });
            if (IsReserved(path))
                return Results.BadRequest(new { error = "sessions/, _index.md e _log.md são gerados pelo sistema e não aceitam escrita manual" });
            if (scope.Kind == ScopeKind.Global && !path.Value.StartsWith("profile/", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "no escopo global só é possível escrever em profile/" });

            var result = await write.ExecuteAsync(new WritePageCommand(scope, request.Path, request.Title, request.Body, request.Tags), ct);
            return Results.Json(new { scope = scope.ToString(), path = result.Path.Value, version = result.Version, changed = result.Changed });
        });

        // Mapas e registro da wiki: o CLI chama no fim de uma importação (não a cada página, para não dobrar os commits).
        api.MapPost("/indexes", async (RebuildIndexesRequest request, RebuildIndexes rebuild, CancellationToken ct) =>
        {
            var log = new List<LogEntry>();
            try
            {
                foreach (var scope in request.Scopes ?? [])
                {
                    if (scope.Kind is not null && !ScopeCategories.TryParse(scope.Kind, out _))
                        return Results.BadRequest(new { error = "kind deve ser 'projetos' ou 'areas'" });
                    var category = ScopeCategories.TryParse(scope.Kind, out var parsed) ? parsed : ScopeCategory.Projects;
                    var resolved = scope.Workspace is null && scope.Project is null
                        ? Scope.Global
                        : Scope.ForProject(scope.Workspace ?? string.Empty, scope.Project ?? string.Empty, category);
                    log.Add(new LogEntry(resolved, Sanitizer.Clean(request.Note ?? "índices atualizados", 300)));
                }
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var result = await rebuild.ExecuteAsync(log, ct);
            return Results.Json(new { scopes = result.Scopes, written = result.Written, removed = result.Removed });
        });

        api.MapPost("/list", async (ListRequest request, IScopeResolver scopes, ListPages list, CancellationToken ct) =>
        {
            if (!TryScope(request.Scope, request.Cwd, scopes, out var scope, out var error)) return Results.BadRequest(new { error });
            var pages = await list.ExecuteAsync(scope, request.Prefix, request.Limit ?? 50, ct);
            return Results.Json(new
            {
                scope = scope.ToString(),
                pages = pages.Select(p => new { path = p.Path.Value, title = p.Title, updated = p.UpdatedAt }),
            });
        });

        // Consolidação: lê as sessões pendentes e pede ao LLM o conhecimento durável. Não faz parte do MCP:
        // é uma rotina do usuário (CLI), não uma ferramenta que o agente dispara sozinho.
        api.MapPost("/consolidate", async (ConsolidateRequest request, Consolidate consolidate, CancellationToken ct) =>
        {
            try
            {
                var report = await consolidate.ExecuteAsync(request.Limit ?? Consolidate.DefaultLimit, request.DryRun, ct);
                return Results.Json(report);
            }
            catch (ConsolidationBusyException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (LlmUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (LlmException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        return app;
    }

    private static bool TryScope(string? requested, string? cwd, IScopeResolver scopes, out Scope scope, out string error)
    {
        error = string.Empty;
        switch ((requested ?? ProjectScope).Trim().ToLowerInvariant())
        {
            case ProjectScope:
                scope = scopes.Resolve(cwd);
                return true;
            case GlobalScope:
                scope = Scope.Global;
                return true;
            default:
                scope = Scope.Global;
                error = "scope deve ser 'project' ou 'global'";
                return false;
        }
    }

    private static object Hit(SearchHit hit) => new { path = hit.Path.Value, title = hit.Title, snippet = hit.Snippet, score = hit.Score };
}
