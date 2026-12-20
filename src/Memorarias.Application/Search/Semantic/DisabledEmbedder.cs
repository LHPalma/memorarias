using Memorarias.Application.Abstractions;

namespace Memorarias.Application.Search.Semantic;

/// <summary>Busca semântica desligada: o comportamento é exatamente o da busca textual.</summary>
public sealed class DisabledEmbedder : IEmbedder
{
    public bool IsEnabled => false;

    public string ModelId => "desligado";

    public Task<float[]> EmbedAsync(string text, EmbeddingKind kind, CancellationToken ct = default) =>
        throw new EmbedderUnavailableException("a busca semântica está desligada (defina MEMORARIAS_SEMANTIC=on).");
}

/// <summary>Ligada, mas o modelo não pôde ser carregado: cada uso explica o que fazer, e a busca textual segue funcionando.</summary>
public sealed class UnavailableEmbedder(string modelId, string reason) : IEmbedder
{
    public bool IsEnabled => true;

    public string ModelId => modelId;

    public Task<float[]> EmbedAsync(string text, EmbeddingKind kind, CancellationToken ct = default) =>
        throw new EmbedderUnavailableException(reason);
}
