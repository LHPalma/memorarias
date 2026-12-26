using Memorarias.Application.Abstractions;

namespace Memorarias.Tests.Search;

/// <summary>
/// Embedder de mentira, sem modelo: cada grupo de palavras vira uma dimensão. Palavras do mesmo grupo ("orm", "migrations") ficam
/// com cosseno 1 entre si e 0 com os outros grupos, o que deixa o teste dizer exatamente o que deve ser achado.
/// </summary>
public sealed class ConceptEmbedder : IEmbedder
{
    private static readonly string[][] Groups =
    [
        ["orm", "migrations", "migration", "entity", "esquema"],
        ["receita", "bolo", "farinha"],
        ["rugby", "scrum", "try"],
    ];

    public int Calls { get; private set; }

    public bool IsEnabled => true;

    public string ModelId => "conceitos-teste";

    public Task<float[]> EmbedAsync(string text, EmbeddingKind kind, CancellationToken ct = default)
    {
        Calls++;
        var words = text.ToLowerInvariant().Split([' ', '\n', '.', ',', ':', ';', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        var vector = new float[Groups.Length + 1];
        for (var g = 0; g < Groups.Length; g++)
            vector[g] = words.Count(word => Groups[g].Contains(word));
        if (vector.Take(Groups.Length).All(x => x == 0)) vector[^1] = 1; // nenhum conceito: vetor próprio, longe de todos os grupos

        var norm = (float)Math.Sqrt(vector.Sum(x => x * x));
        return Task.FromResult(vector.Select(x => x / norm).ToArray());
    }
}
