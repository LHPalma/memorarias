using System.Runtime.CompilerServices;
using LibGit2Sharp;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Infrastructure.Wiki;

public sealed record WikiOptions(string Root, string GitAuthorName = "memorarias", string GitAuthorEmail = "memorarias@localhost");

/// <summary>
/// Wiki em disco: <c>root/&lt;workspace&gt;/&lt;projeto&gt;/&lt;caminho&gt;.md</c>, dentro de um repositório git.
/// Toda escrita é atômica (arquivo temporário + rename) e confinada à raiz.
/// </summary>
public sealed class MarkdownWikiStore : IWikiStore
{
    private const string TempPrefix = ".tmp-";
    private readonly string _root;
    private readonly WikiOptions _options;
    private readonly object _gitLock = new();

    public MarkdownWikiStore(WikiOptions options)
    {
        _options = options;
        _root = Path.GetFullPath(options.Root);
        Directory.CreateDirectory(_root);
        EnsureRepository();
    }

    public Task<string?> ReadAsync(Scope scope, PagePath path, CancellationToken ct)
    {
        var file = Resolve(scope, path);
        return File.Exists(file)
            ? File.ReadAllTextAsync(file, ct).ContinueWith(t => (string?)t.Result, ct)
            : Task.FromResult<string?>(null);
    }

    public async Task WriteAsync(Scope scope, PagePath path, string content, CancellationToken ct)
    {
        var target = Resolve(scope, path);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        EnsureNoLinksBetweenRootAnd(directory);

        var temp = Path.Combine(directory, TempPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(temp, content, new System.Text.UTF8Encoding(false), ct);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public async IAsyncEnumerable<WikiFile> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var workspaceDir in SortedDirectories(_root))
        {
            foreach (var projectDir in SortedDirectories(workspaceDir))
            {
                Scope scope;
                try
                {
                    scope = Scope.FromDirectories(Path.GetFileName(workspaceDir), Path.GetFileName(projectDir));
                }
                catch (ArgumentException)
                {
                    continue; // diretório que não é um escopo válido: ignora
                }

                foreach (var file in Directory.EnumerateFiles(projectDir, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
                    if (!PagePath.TryParse(relative, out var pagePath, out _)) continue;

                    yield return new WikiFile(
                        scope,
                        pagePath,
                        await File.ReadAllTextAsync(file, ct),
                        new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero));
                }
            }
        }
    }

    public Task<string?> CheckpointAsync(string message, CancellationToken ct)
    {
        lock (_gitLock)
        {
            using var repo = new Repository(_root);
            Commands.Stage(repo, "*");
            if (!repo.RetrieveStatus(new StatusOptions()).IsDirty)
                return Task.FromResult<string?>(null);

            var signature = new Signature(_options.GitAuthorName, _options.GitAuthorEmail, DateTimeOffset.UtcNow);
            var commit = repo.Commit(message, signature, signature);
            return Task.FromResult<string?>(commit.Sha);
        }
    }

    private string Resolve(Scope scope, PagePath path)
    {
        var full = Path.GetFullPath(Path.Combine(_root, scope.Workspace, scope.Project, path.Value));
        var prefix = _root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Caminho fora da raiz da wiki.");
        return full;
    }

    /// <summary>Recusa escrever atravessando link simbólico, que poderia levar a escrita para fora da wiki.</summary>
    private void EnsureNoLinksBetweenRootAnd(string directory)
    {
        var current = new DirectoryInfo(directory);
        while (current is not null && !string.Equals(current.FullName.TrimEnd(Path.DirectorySeparatorChar), _root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
        {
            if (current.LinkTarget is not null)
                throw new InvalidOperationException("Link simbólico dentro da wiki não é permitido.");
            current = current.Parent;
        }
    }

    private static IEnumerable<string> SortedDirectories(string parent) =>
        Directory.EnumerateDirectories(parent)
            .Where(d => !Path.GetFileName(d).StartsWith('.'))
            .Order(StringComparer.Ordinal);

    private void EnsureRepository()
    {
        if (!Repository.IsValid(_root))
            Repository.Init(_root);

        var ignore = Path.Combine(_root, ".gitignore");
        if (!File.Exists(ignore))
            File.WriteAllText(ignore, TempPrefix + "*\n");

        // O conteúdo gravado já usa LF; impede que o autocrlf do Windows mude os arquivos ao commitar.
        var attributes = Path.Combine(_root, ".gitattributes");
        if (!File.Exists(attributes))
            File.WriteAllText(attributes, "*.md text eol=lf\n");
    }
}
