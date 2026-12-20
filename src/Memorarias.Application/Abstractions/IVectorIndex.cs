using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Application.Abstractions;

/// <summary>Conteúdo de uma página que ainda não tem vetores para o modelo atual.</summary>
public sealed record PageToEmbed(string ContentHash, string Title, string Body);

public sealed record VectorHit(PagePath Path, string Title, double Score);

/// <summary>
/// As páginas mais parecidas com a consulta e a distribuição das notas de <b>todas</b> as páginas do escopo. A distribuição importa
/// porque os modelos E5 dão notas altas e coladas para quase tudo: um resultado só vale se destoar do resto.
/// </summary>
public sealed record VectorRanking(IReadOnlyList<VectorHit> Hits, int Count, double Mean, double StdDev)
{
    public static VectorRanking Empty { get; } = new([], 0, 0, 0);
}

/// <summary>Quantas páginas existem, quantas já têm vetores e quantos trechos (chunks) estão guardados.</summary>
public sealed record VectorStats(int Pages, int PagesWithVectors, int Chunks);

/// <summary>
/// Vetores das páginas, derivados como o resto do índice. Ficam presos ao hash do conteúdo (e não ao id da página),
/// então um <c>reindex</c> não obriga a calcular tudo de novo e páginas que não mudaram nunca são reprocessadas.
/// </summary>
public interface IVectorIndex
{
    /// <summary>Páginas (por conteúdo distinto) sem vetores para o modelo, no máximo <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<PageToEmbed>> MissingAsync(string model, int limit, CancellationToken ct);

    /// <summary>Guarda os vetores (um por trecho) de um conteúdo, substituindo os anteriores do mesmo modelo.</summary>
    Task StoreAsync(string model, string contentHash, IReadOnlyList<float[]> chunks, CancellationToken ct);

    /// <summary>Páginas do escopo mais parecidas com a consulta, melhor trecho de cada página, da mais para a menos parecida.</summary>
    Task<VectorRanking> NearestAsync(Scope scope, string model, float[] query, int limit, CancellationToken ct);

    /// <summary>Apaga vetores de outros modelos e de conteúdos que não existem mais. Devolve quantos trechos saíram.</summary>
    Task<int> PruneAsync(string model, CancellationToken ct);

    Task<VectorStats> StatsAsync(string model, CancellationToken ct);
}
