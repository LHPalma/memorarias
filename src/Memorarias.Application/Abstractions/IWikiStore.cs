using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Application.Abstractions;

/// <summary>Um arquivo markdown encontrado na wiki, ainda sem interpretação.</summary>
public sealed record WikiFile(Scope Scope, PagePath Path, string Content, DateTimeOffset ModifiedAt);

/// <summary>
/// Porta da wiki em disco: a fonte da verdade. Implementada na Infrastructure.Wiki
/// (a interface fica aqui porque os casos de uso é que a consomem).
/// </summary>
public interface IWikiStore
{
    Task<string?> ReadAsync(Scope scope, PagePath path, CancellationToken ct);

    /// <summary>Grava de forma atômica: ou o arquivo novo inteiro aparece, ou continua o antigo.</summary>
    Task WriteAsync(Scope scope, PagePath path, string content, CancellationToken ct);

    IAsyncEnumerable<WikiFile> EnumerateAsync(CancellationToken ct);

    /// <summary>
    /// Grava um arquivo gerado (<c>_index.md</c>) em caminho relativo à raiz da wiki. Devolve false se o conteúdo já era igual
    /// (assim reconstruir os índices sem mudanças não suja o git).
    /// </summary>
    Task<bool> WriteGeneratedAsync(string relativePath, string content, CancellationToken ct);

    /// <summary>Apaga um arquivo gerado que não faz mais sentido (ex.: o índice de uma pasta que encolheu).</summary>
    Task DeleteGeneratedAsync(string relativePath, CancellationToken ct);

    /// <summary>Acrescenta uma linha ao <c>_log.md</c> do escopo (só acréscimo; cria o arquivo com cabeçalho se preciso).</summary>
    Task AppendLogAsync(Scope scope, string line, CancellationToken ct);

    /// <summary>Pastas no formato antigo (sem a pasta de tipo) que ainda têm páginas e por isso ficam fora do índice.</summary>
    IReadOnlyList<string> LegacyDirectories();

    /// <summary>Registra um checkpoint no git. Devolve o id do commit, ou null se nada mudou.</summary>
    Task<string?> CheckpointAsync(string message, CancellationToken ct);
}
