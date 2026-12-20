using Memorarias.Application.Abstractions;
using Memorarias.Application.Consolidation;
using Memorarias.Application.Pages;
using Memorarias.Application.Search;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Memorarias.Server;

public sealed record SearchRequest(string Query, string? Cwd = null, int? Limit = null);

public sealed record PageRequest(string Path, string? Scope = null, string? Cwd = null);

public sealed record WriteRequest(string Path, string Title, string Body, string[]? Tags = null, string? Scope = null, string? Cwd = null);

/// <summary>Gravação em escopo explícito, só para importação em lote pelo CLI (<c>Workspace</c> nulo = perfil global).</summary>
public sealed record ImportPageRequest(string? Workspace, string? Project, string Path, string Title, string Body, string[]? Tags = null);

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

    public static IEndpointRouteBuilder MapMemoryApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireRateLimiting(HookEndpoints.RateLimitPolicy).RequireToken();

        api.MapPost("/search", async (SearchRequest request, IScopeResolver scopes, SearchMemory search, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Query)) return Results.BadRequest(new { error = "consulta vazia" });
            var scope = scopes.Resolve(request.Cwd);
            var result = await search.ExecuteAsync(request.Query, scope, Math.Clamp(request.Limit ?? 8, 1, 25), ct);
            return Results.Json(new { scope = scope.ToString(), project = result.ProjectHits.Select(Hit), global = result.GlobalHits.Select(Hit) });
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
            if (ReservedPrefixes.Any(prefix => path.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new { error = "o caminho sessions/ é gerado pelo sistema e não aceita escrita manual" });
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
                scope = request.Workspace is null && request.Project is null
                    ? Scope.Global
                    : Scope.ForProject(request.Workspace ?? string.Empty, request.Project ?? string.Empty);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            if (!PagePath.TryParse(request.Path, out var path, out var pathError)) return Results.BadRequest(new { error = pathError });
            if (ReservedPrefixes.Any(prefix => path.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new { error = "o caminho sessions/ é gerado pelo sistema e não aceita escrita manual" });
            if (scope.Kind == ScopeKind.Global && !path.Value.StartsWith("profile/", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "no escopo global só é possível escrever em profile/" });

            var result = await write.ExecuteAsync(new WritePageCommand(scope, request.Path, request.Title, request.Body, request.Tags), ct);
            return Results.Json(new { scope = scope.ToString(), path = result.Path.Value, version = result.Version, changed = result.Changed });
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
