using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Application.Pages;

/// <summary>Lê a versão atual de uma página.</summary>
public sealed class ReadPage(IMemoryIndex index)
{
    public Task<Page?> ExecuteAsync(Scope scope, string path, CancellationToken ct = default) =>
        index.GetAsync(scope, PagePath.Parse(path), ct);
}

/// <summary>Lista os escopos que têm páginas. Serve a quem não tem uma pasta de trabalho para deduzir o projeto.</summary>
public sealed class ListScopes(IMemoryIndex index)
{
    public Task<IReadOnlyList<ScopeSummary>> ExecuteAsync(CancellationToken ct = default) => index.ListScopesAsync(ct);
}

/// <summary>Lista páginas de um escopo por prefixo de caminho (ex.: <c>decisions/</c>).</summary>
public sealed class ListPages(IMemoryIndex index)
{
    public const int MaxLimit = 100;

    public Task<IReadOnlyList<PageSummary>> ExecuteAsync(Scope scope, string? prefix, int limit = 50, CancellationToken ct = default) =>
        index.ListAsync(scope, prefix ?? string.Empty, Math.Clamp(limit, 1, MaxLimit), ct);
}
