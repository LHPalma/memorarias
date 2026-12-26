using Memorarias.Application.Abstractions;
using Memorarias.Application.Search.Semantic;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Security;

namespace Memorarias.Application.Search;

/// <summary>Resultado separado por camada: o que é do projeto e o que vem do perfil global. <c>Notes</c> avisa quando algo degradou.</summary>
public sealed record SearchResult(IReadOnlyList<SearchHit> ProjectHits, IReadOnlyList<SearchHit> GlobalHits, IReadOnlyList<string>? Notes = null);

/// <summary>
/// Busca no projeto (se houver) e no perfil global, sempre mantendo as duas camadas distintas. Com a busca semântica ligada,
/// funde a lista textual (FTS5) com a vetorial por Reciprocal Rank Fusion; sem ela, ou se ela falhar, vale só a textual.
/// </summary>
public sealed class SearchMemory(
    IMemoryIndex index,
    IEmbedder? embedder = null,
    IVectorIndex? vectors = null,
    SemanticSettings? settings = null)
{
    public const int MaxQueryLength = 500;
    private const int SnippetLength = 160;

    private readonly SemanticSettings _settings = settings ?? SemanticSettings.Default;

    public async Task<SearchResult> ExecuteAsync(string text, Scope? project, int limit = 10, CancellationToken ct = default)
    {
        var query = Sanitizer.Clean(text, MaxQueryLength).Trim();
        if (query.Length == 0) return new SearchResult([], []);

        var notes = new List<string>();
        var vector = await TryEmbedQueryAsync(query, notes, ct);

        var projectHits = project is { Kind: ScopeKind.Project }
            ? await SearchScopeAsync(project, query, vector, limit, notes, ct)
            : [];
        var globalHits = await SearchScopeAsync(Scope.Global, query, vector, limit, notes, ct);

        return new SearchResult(projectHits, globalHits, notes.Count == 0 ? null : [.. notes.Distinct()]);
    }

    /// <summary>
    /// Busca em todos os escopos de uma vez, só textual: as notas do FTS5 são comparáveis entre escopos, mas os cortes da busca
    /// semântica foram calibrados dentro de um escopo e a fusão por posição não ordena bem resultados de escopos diferentes.
    /// </summary>
    public async Task<IReadOnlyList<SearchHit>> ExecuteEverywhereAsync(string text, int limit = 10, CancellationToken ct = default)
    {
        var query = Sanitizer.Clean(text, MaxQueryLength).Trim();
        return query.Length == 0 ? [] : await index.SearchAsync(new SearchQuery(query, Scope: null, limit), ct);
    }

    private async Task<float[]?> TryEmbedQueryAsync(string query, List<string> notes, CancellationToken ct)
    {
        if (embedder is not { IsEnabled: true } || vectors is null) return null;
        try
        {
            return await embedder.EmbedAsync(query, EmbeddingKind.Query, ct);
        }
        catch (EmbedderUnavailableException ex)
        {
            notes.Add($"busca semântica indisponível, usei só a textual: {ex.Message}");
            return null;
        }
    }

    private async Task<IReadOnlyList<SearchHit>> SearchScopeAsync(Scope scope, string query, float[]? vector, int limit, List<string> notes, CancellationToken ct)
    {
        if (vector is null || embedder is null || vectors is null)
            return await index.SearchAsync(new SearchQuery(query, scope, limit), ct);

        var candidates = Math.Clamp(Math.Max(limit * 3, 20), 1, _settings.MaxCandidates);
        var textHits = await index.SearchAsync(new SearchQuery(query, scope, candidates), ct);

        IReadOnlyList<VectorHit> vectorHits;
        try
        {
            vectorHits = _settings.Filter(await vectors.NearestAsync(scope, embedder.ModelId, vector, candidates, ct));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            notes.Add($"busca semântica falhou, usei só a textual: {ex.Message}");
            return [.. textHits.Take(limit)];
        }

        var fused = RankFusion.Fuse(textHits, vectorHits, _settings.RankConstant).Take(limit).ToList();
        var hits = new List<SearchHit>(fused.Count);
        foreach (var item in fused)
        {
            var snippet = item.Text?.Snippet ?? await SnippetAsync(scope, item, ct);
            hits.Add(new SearchHit(scope, item.Path, item.Title, snippet, item.Score));
        }
        return hits;
    }

    /// <summary>Resultado só vetorial não tem trecho destacado pelo FTS5: usa o começo da página.</summary>
    private async Task<string> SnippetAsync(Scope scope, FusedHit item, CancellationToken ct)
    {
        var page = await index.GetAsync(scope, item.Path, ct);
        if (page is null) return string.Empty;
        var flat = string.Join(' ', page.Body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= SnippetLength ? flat : flat[..SnippetLength].TrimEnd() + "…";
    }
}
