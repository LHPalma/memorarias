using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Security;

namespace Memorarias.Application.Pages;

public sealed record WritePageCommand(
    Scope Scope,
    string Path,
    string Title,
    string Body,
    IReadOnlyList<string>? Tags = null);

public sealed record WritePageResult(PagePath Path, int Version, bool Changed);

/// <summary>
/// Cria ou atualiza uma página. Ordem importa: o arquivo é gravado primeiro (fonte da verdade),
/// depois o índice, depois o checkpoint no git. Conteúdo idêntico não gera nova versão.
/// </summary>
public sealed class WritePage(IWikiStore wiki, IMemoryIndex index, TimeProvider clock)
{
    public const int MaxTitleLength = 200;
    public const int MaxBodyLength = 200_000;

    // Uso de um único usuário: um lock simples garante versões sem lacunas.
    // Em modo equipe isto vira lock por caminho ou uma transação no writer.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<WritePageResult> ExecuteAsync(WritePageCommand command, CancellationToken ct = default)
    {
        var path = PagePath.Parse(command.Path);
        if (path.IsGenerated) throw new ArgumentException($"{PagePath.IndexFileName} e {PagePath.LogFileName} são gerados pelo sistema", nameof(command));
        var title = Sanitizer.Clean(command.Title, MaxTitleLength).Replace('\n', ' ').Trim();
        var body = Page.NormalizeBody(Sanitizer.Clean(command.Body, MaxBodyLength));
        if (title.Length == 0) title = PageDocument.TitleFromPath(path);

        await Gate.WaitAsync(ct);
        try
        {
            var current = await index.GetAsync(command.Scope, path, ct);
            // "A.md" e "a.md" são o mesmo arquivo no Windows; mantemos uma única grafia nos dois sistemas.
            if (current is not null) path = current.Path;

            var candidate = new Page
            {
                Scope = command.Scope,
                Path = path,
                Title = title,
                Body = body,
                Tags = PageDocument.NormalizeTags(command.Tags),
                Version = (current?.Version ?? 0) + 1,
                UpdatedAt = clock.GetUtcNow(),
            };

            if (current is not null && current.ContentHash == candidate.ContentHash)
                return new WritePageResult(path, current.Version, Changed: false);

            await wiki.WriteAsync(command.Scope, path, PageDocument.Render(candidate), ct);
            await index.UpsertAsync(candidate, ct);
            await wiki.CheckpointAsync($"{(current is null ? "add" : "update")} {command.Scope}/{path}", ct);

            return new WritePageResult(path, candidate.Version, Changed: true);
        }
        finally
        {
            Gate.Release();
        }
    }
}
