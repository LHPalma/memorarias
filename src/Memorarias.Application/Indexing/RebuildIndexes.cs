using System.Globalization;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Application.Indexing;

/// <summary>Uma linha para o <c>_log.md</c> de um escopo (importação, migração, consolidação).</summary>
public sealed record LogEntry(Scope Scope, string Text);

public sealed record RebuildIndexesResult(int Scopes, int Written, int Removed);

/// <summary>
/// Reescreve os mapas da wiki (<c>_index.md</c> de cada escopo, de cada pasta grande, de cada workspace e da raiz) e registra
/// as linhas pedidas no <c>_log.md</c>. Roda ao fim de uma importação, migração ou reindex, e não a cada escrita, para não
/// transformar cada página gravada em dois commits. O conteúdo igual ao que já está em disco não é reescrito.
/// </summary>
public sealed class RebuildIndexes(IWikiStore wiki, TimeProvider clock)
{
    public async Task<RebuildIndexesResult> ExecuteAsync(IReadOnlyList<LogEntry>? log = null, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        foreach (var entry in log ?? [])
            await wiki.AppendLogAsync(entry.Scope, $"{now} — {entry.Text}", ct);

        var pages = new Dictionary<Scope, List<IndexEntry>>();
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var file in wiki.EnumerateAsync(ct))
        {
            if (file.Path.IsGenerated)
            {
                if (file.Path.Value.EndsWith(PagePath.IndexFileName, StringComparison.OrdinalIgnoreCase)) existing.Add($"{file.Scope.RelativeRoot}/{file.Path.Value}");
                continue;
            }

            var page = PageDocument.Parse(file.Scope, file.Path, file.Content, file.ModifiedAt);
            if (!pages.TryGetValue(file.Scope, out var list)) pages[file.Scope] = list = [];
            list.Add(new IndexEntry(file.Path, page.Title, WikiIndexBuilder.Describe(page.Body)));
        }

        var written = 0;
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (scope, entries) in pages)
        {
            foreach (var (relative, content) in WikiIndexBuilder.ForScope(scope, entries))
            {
                var full = $"{scope.RelativeRoot}/{relative}";
                wanted.Add(full);
                if (await wiki.WriteGeneratedAsync(full, content, ct)) written++;
            }
        }

        // Só pastas que ainda são grandes mantêm o índice; o de uma pasta que encolheu ou sumiu sai.
        var removed = 0;
        foreach (var stale in existing.Where(path => !wanted.Contains(path)))
        {
            await wiki.DeleteGeneratedAsync(stale, ct);
            removed++;
        }

        var counts = pages.Select(p => new ScopeCount(p.Key, p.Value.Count(e => e.Path.Section != "sessions"))).ToList();
        foreach (var workspace in counts.Where(c => c.Scope.Kind == ScopeKind.Project).GroupBy(c => c.Scope.Workspace))
            if (await wiki.WriteGeneratedAsync($"{workspace.Key}/{PagePath.IndexFileName}", WikiIndexBuilder.ForWorkspace(workspace.Key, [.. workspace]), ct)) written++;
        if (counts.Count > 0 && await wiki.WriteGeneratedAsync(PagePath.IndexFileName, WikiIndexBuilder.ForRoot(counts), ct)) written++;

        if (written > 0 || removed > 0 || log is { Count: > 0 })
            await wiki.CheckpointAsync("update indexes", ct);
        return new RebuildIndexesResult(pages.Count, written, removed);
    }
}
