namespace Memorarias.Application.Abstractions;

/// <summary>Para modelos da família E5, consulta e texto guardado levam prefixos diferentes.</summary>
public enum EmbeddingKind
{
    Query,
    Passage,
}

/// <summary>O modelo de embeddings não pode ser usado agora (desligado por engano de configuração, arquivos ausentes, falha ao carregar).</summary>
public sealed class EmbedderUnavailableException(string message) : Exception(message);

/// <summary>
/// Transforma texto em vetor. Todo vetor devolvido tem norma 1, então o produto escalar entre dois deles é a similaridade do cosseno.
/// </summary>
public interface IEmbedder
{
    /// <summary>Falso quando a busca semântica está desligada (o padrão). Nada mais deve ser chamado nesse caso.</summary>
    bool IsEnabled { get; }

    /// <summary>Nome estável do modelo; vetores de modelos diferentes nunca são comparados nem misturados no banco.</summary>
    string ModelId { get; }

    Task<float[]> EmbedAsync(string text, EmbeddingKind kind, CancellationToken ct = default);
}
