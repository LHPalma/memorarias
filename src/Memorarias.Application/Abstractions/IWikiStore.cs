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

    /// <summary>Registra um checkpoint no git. Devolve o id do commit, ou null se nada mudou.</summary>
    Task<string?> CheckpointAsync(string message, CancellationToken ct);
}
