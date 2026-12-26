using Memorarias.Application.Abstractions;

namespace Memorarias.Application.Search.Semantic;

public sealed record SemanticSyncResult(bool Enabled, string Model, int PagesEmbedded, int Chunks, int Pruned, VectorStats Stats);

/// <summary>
/// Calcula os vetores das páginas que ainda não têm (ou que mudaram desde o último cálculo). É idempotente e retomável:
/// cada rodada leva no máximo <c>maxPages</c> páginas, e uma falha no meio não desfaz o que já foi guardado.
/// </summary>
public sealed class SemanticIndexer(IEmbedder embedder, IVectorIndex vectors)
{
    public const int DefaultBatch = 25;

    public async Task<SemanticSyncResult> SyncAsync(int maxPages = DefaultBatch, CancellationToken ct = default)
    {
        if (!embedder.IsEnabled)
            return new SemanticSyncResult(false, embedder.ModelId, 0, 0, 0, new VectorStats(0, 0, 0));

        var pending = await vectors.MissingAsync(embedder.ModelId, Math.Clamp(maxPages, 1, 500), ct);
        var chunkCount = 0;
        foreach (var page in pending)
        {
            ct.ThrowIfCancellationRequested();
            var embedded = new List<float[]>();
            foreach (var chunk in PageChunker.Chunk(page.Title, page.Body))
                embedded.Add(await embedder.EmbedAsync(chunk, EmbeddingKind.Passage, ct));
            await vectors.StoreAsync(embedder.ModelId, page.ContentHash, embedded, ct);
            chunkCount += embedded.Count;
        }

        // Só limpa quando não sobrou nada a calcular: antes disso um conteúdo "órfão" pode ser só uma página ainda não reindexada.
        var pruned = pending.Count == 0 ? await vectors.PruneAsync(embedder.ModelId, ct) : 0;
        return new SemanticSyncResult(true, embedder.ModelId, pending.Count, chunkCount, pruned, await vectors.StatsAsync(embedder.ModelId, ct));
    }

    public async Task<VectorStats> StatsAsync(CancellationToken ct = default) =>
        embedder.IsEnabled ? await vectors.StatsAsync(embedder.ModelId, ct) : new VectorStats(0, 0, 0);
}
