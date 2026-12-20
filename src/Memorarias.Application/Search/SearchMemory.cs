using Memorarias.Application.Abstractions;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Security;

namespace Memorarias.Application.Search;

/// <summary>Resultado separado por camada: o que é do projeto e o que vem do perfil global.</summary>
public sealed record SearchResult(IReadOnlyList<SearchHit> ProjectHits, IReadOnlyList<SearchHit> GlobalHits);

/// <summary>Busca no projeto (se houver) e no perfil global, sempre mantendo as duas camadas distintas.</summary>
public sealed class SearchMemory(IMemoryIndex index)
{
    public const int MaxQueryLength = 500;

    public async Task<SearchResult> ExecuteAsync(string text, Scope? project, int limit = 10, CancellationToken ct = default)
    {
        var query = Sanitizer.Clean(text, MaxQueryLength).Trim();
        if (query.Length == 0) return new SearchResult([], []);

        var projectHits = project is { Kind: ScopeKind.Project }
            ? await index.SearchAsync(new SearchQuery(query, project, limit), ct)
            : [];
        var globalHits = await index.SearchAsync(new SearchQuery(query, Scope.Global, limit), ct);

        return new SearchResult(projectHits, globalHits);
    }
}
