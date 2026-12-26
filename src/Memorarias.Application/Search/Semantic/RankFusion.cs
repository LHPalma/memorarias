using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;

namespace Memorarias.Application.Search.Semantic;

/// <summary>Um resultado da fusão: de onde veio e a nota combinada.</summary>
public sealed record FusedHit(PagePath Path, string Title, SearchHit? Text, VectorHit? Vector, double Score);

/// <summary>
/// Reciprocal Rank Fusion: cada lista contribui com 1/(k + posição). Não depende da escala das notas (bm25 e cosseno não
/// são comparáveis), e quem aparece nas duas listas sobe. Em empate, vale a ordem da busca textual.
/// </summary>
public static class RankFusion
{
    public static IReadOnlyList<FusedHit> Fuse(IReadOnlyList<SearchHit> text, IReadOnlyList<VectorHit> vector, int rankConstant = 60)
    {
        var merged = new Dictionary<string, (SearchHit? Text, VectorHit? Vector, double Score, int Order)>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < text.Count; i++)
            merged[text[i].Path.Value] = (text[i], null, 1.0 / (rankConstant + i + 1), i);

        for (var i = 0; i < vector.Count; i++)
        {
            var share = 1.0 / (rankConstant + i + 1);
            merged[vector[i].Path.Value] = merged.TryGetValue(vector[i].Path.Value, out var found)
                ? (found.Text, vector[i], found.Score + share, found.Order)
                : (null, vector[i], share, int.MaxValue - vector.Count + i);
        }

        return [.. merged.Values
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Order)
            .Select(item => new FusedHit(
                item.Text?.Path ?? item.Vector!.Path,
                item.Text?.Title ?? item.Vector!.Title,
                item.Text, item.Vector, item.Score))];
    }
}
