using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Application.Abstractions;

/// <summary><c>Scope</c> nulo busca em todos os escopos.</summary>
public sealed record SearchQuery(string Text, Scope? Scope, int Limit = 10);

public sealed record SearchHit(Scope Scope, PagePath Path, string Title, string Snippet, double Score);

public sealed record PageSummary(PagePath Path, string Title, DateTimeOffset UpdatedAt);

/// <summary>Um escopo que tem páginas no índice.</summary>
public sealed record ScopeSummary(Scope Scope, int Pages);

public sealed record PageVersion(int Version, string ContentHash, DateTimeOffset CreatedAt);

/// <summary>
/// Porta do índice derivado (SQLite). Pode ser apagado e reconstruído a partir da wiki a qualquer momento.
/// </summary>
public interface IMemoryIndex
{
    Task<Page?> GetAsync(Scope scope, PagePath path, CancellationToken ct);

    /// <summary>Grava a página como versão atual e guarda a anterior no histórico (supersession).</summary>
    Task UpsertAsync(Page page, CancellationToken ct);

    Task<IReadOnlyList<PageVersion>> HistoryAsync(Scope scope, PagePath path, CancellationToken ct);

    /// <summary>Busca full-text em um escopo (ou em todos, se a consulta não disser qual). Ordenado do mais para o menos relevante.</summary>
    Task<IReadOnlyList<SearchHit>> SearchAsync(SearchQuery query, CancellationToken ct);

    /// <summary>Lista páginas de um escopo cujo caminho começa com o prefixo (ex.: <c>profile/</c>), em ordem de caminho.</summary>
    Task<IReadOnlyList<PageSummary>> ListAsync(Scope scope, string pathPrefix, int limit, CancellationToken ct);

    /// <summary>Escopos que têm ao menos uma página, com a contagem, em ordem de workspace, tipo e nome.</summary>
    Task<IReadOnlyList<ScopeSummary>> ListScopesAsync(CancellationToken ct);

    /// <summary>Esvazia o índice. Usado só pelo reindex.</summary>
    Task ResetAsync(CancellationToken ct);
}
