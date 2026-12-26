using Memorarias.Application.Abstractions;

namespace Memorarias.Application.Search.Semantic;

/// <summary>
/// Ajustes da busca semântica. Modelos E5 dão notas altas e coladas até para textos sem relação (medido com o multilingual-e5-small:
/// acertos entre 0,86 e 0,90, ruído entre 0,78 e 0,85), então um único limite não separa bem. Um resultado vetorial só entra se passar
/// nos três cortes: nota mínima absoluta (<see cref="MinScore"/>), nota a no máximo <see cref="RelativeMargin"/> do melhor e, quando o
/// escopo tem páginas suficientes para a estatística fazer sentido (<see cref="MinPagesForZScore"/>), nota pelo menos
/// <see cref="MinZScore"/> desvios-padrão acima da média das notas de todas as páginas do escopo. Os valores vieram de amostras
/// pequenas; ajuste pelo ambiente depois de medir na sua wiki (<c>memorarias semantic explain</c>).
/// </summary>
public sealed record SemanticSettings(
    double MinScore = 0.82,
    double RelativeMargin = 0.04,
    double MinZScore = 2.0,
    int MinPagesForZScore = 30,
    int RankConstant = 60,
    int MaxCandidates = 50)
{
    public static SemanticSettings Default { get; } = new();

    /// <summary>Quantos desvios-padrão acima da média uma nota está; zero se não há variação.</summary>
    public static double ZScore(double score, VectorRanking ranking) => ranking.StdDev > 1e-9 ? (score - ranking.Mean) / ranking.StdDev : 0;

    /// <summary>Mantém só os resultados que passam nos cortes. <c>Hits</c> precisa vir da mais para a menos parecida.</summary>
    public IReadOnlyList<VectorHit> Filter(VectorRanking ranking)
    {
        if (ranking.Hits.Count == 0) return ranking.Hits;
        var cut = Math.Max(MinScore, ranking.Hits[0].Score - RelativeMargin);
        var useZ = ranking.Count >= MinPagesForZScore;
        return [.. ranking.Hits.Where(hit => hit.Score >= cut && (!useZ || ZScore(hit.Score, ranking) >= MinZScore))];
    }
}
