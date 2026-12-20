using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;

namespace Memorarias.Application.Indexing;

public sealed record ReindexResult(int Pages, int Skipped, IReadOnlyList<string> LegacyDirectories);

/// <summary>
/// Reconstrói o índice a partir da wiki. É a prova de que o markdown manda: perder o SQLite não perde nada.
/// O histórico de versões do banco recomeça; o histórico completo continua no git.
/// </summary>
public sealed class Reindex(IWikiStore wiki, IMemoryIndex index)
{
    public async Task<ReindexResult> ExecuteAsync(CancellationToken ct = default)
    {
        await index.ResetAsync(ct);

        var pages = 0;
        var skipped = 0;
        await foreach (var file in wiki.EnumerateAsync(ct))
        {
            if (file.Path.IsGenerated) continue; // índice e registro são mapas para humanos, não memória
            try
            {
                await index.UpsertAsync(PageDocument.Parse(file.Scope, file.Path, file.Content, file.ModifiedAt), ct);
                pages++;
            }
            catch (ArgumentException)
            {
                skipped++;
            }
        }

        return new ReindexResult(pages, skipped, wiki.LegacyDirectories());
    }
}
