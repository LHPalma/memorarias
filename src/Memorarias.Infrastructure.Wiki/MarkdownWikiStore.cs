using System.Runtime.CompilerServices;
using LibGit2Sharp;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Infrastructure.Wiki;

public sealed record WikiOptions(string Root, string GitAuthorName = "memorarias", string GitAuthorEmail = "memorarias@localhost");

/// <summary>
/// Wiki em disco: <c>root/&lt;workspace&gt;/&lt;projetos|areas&gt;/&lt;nome&gt;/&lt;caminho&gt;.md</c> (e <c>_global/profile/</c>), dentro de um repositório git.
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

        await WriteAtomicAsync(target, content, ct);
    }

    private static async Task WriteAtomicAsync(string target, string content, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetDirectoryName(target)!, TempPrefix + Guid.NewGuid().ToString("N"));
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

    /// <summary>Só aceita <c>_index.md</c>/<c>_log.md</c> dentro da raiz, sem '..' nem caminho absoluto.</summary>
    private string ResolveGenerated(string relativePath)
    {
        if (!PagePath.IsGeneratedName(relativePath) || relativePath.Contains('\\') || relativePath.StartsWith('/')
            || relativePath.Split('/').Any(segment => segment is "" or "." or ".." || segment.StartsWith('.')))
            throw new ArgumentException("só arquivos _index.md e _log.md dentro da wiki podem ser gerados", nameof(relativePath));

        var full = Path.GetFullPath(Path.Combine(_root, relativePath));
        var prefix = _root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidOperationException("Caminho fora da raiz da wiki.");
        return full;
    }

    public async IAsyncEnumerable<WikiFile> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var workspaceDir in SortedDirectories(_root))
        {
            var workspace = Path.GetFileName(workspaceDir);
            if (workspace == Scope.GlobalWorkspace)
            {
                var profileDir = Path.Combine(workspaceDir, Scope.GlobalProject);
                if (Directory.Exists(profileDir))
                    await foreach (var file in FilesOf(profileDir, Scope.Global, ct)) yield return file;
                continue;
            }

            foreach (var categoryDir in SortedDirectories(workspaceDir))
            {
                if (!ScopeCategories.TryParse(Path.GetFileName(categoryDir), out var category)) continue; // layout antigo: ver LegacyDirectories

                foreach (var projectDir in SortedDirectories(categoryDir))
                {
                    Scope scope;
                    try
                    {
                        scope = Scope.FromDirectories(workspace, category, Path.GetFileName(projectDir));
                    }
                    catch (ArgumentException)
                    {
                        continue; // diretório que não é um escopo válido: ignora
                    }

                    await foreach (var file in FilesOf(projectDir, scope, ct)) yield return file;
                }
            }
        }
    }

    /// <summary>
    /// Pastas no formato antigo (<c>workspace/projeto</c>, sem a pasta de tipo) que ainda têm páginas.
    /// Elas não são indexadas; <c>migrate-layout</c> as move para <c>workspace/projetos/projeto</c>.
    /// </summary>
    public IReadOnlyList<string> LegacyDirectories()
    {
        var result = new List<string>();
        foreach (var workspaceDir in SortedDirectories(_root))
        {
            var workspace = Path.GetFileName(workspaceDir);
            if (workspace == Scope.GlobalWorkspace) continue;
            foreach (var directory in SortedDirectories(workspaceDir))
            {
                if (ScopeCategories.TryParse(Path.GetFileName(directory), out _)) continue;
                if (Directory.EnumerateFiles(directory, "*.md", SearchOption.AllDirectories).Any())
                    result.Add($"{workspace}/{Path.GetFileName(directory)}");
            }
        }

        return result;
    }

    private static async IAsyncEnumerable<WikiFile> FilesOf(string directory, Scope scope, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (!PagePath.TryParse(relative, out var pagePath, out _)) continue;

            yield return new WikiFile(
                scope,
                pagePath,
                await File.ReadAllTextAsync(file, ct),
                new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero));
        }
    }

    public async Task<bool> WriteGeneratedAsync(string relativePath, string content, CancellationToken ct)
    {
        var target = ResolveGenerated(relativePath);
        if (File.Exists(target) && await File.ReadAllTextAsync(target, ct) == content) return false;

        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        EnsureNoLinksBetweenRootAnd(directory);
        await WriteAtomicAsync(target, content, ct);
        return true;
    }

    public Task DeleteGeneratedAsync(string relativePath, CancellationToken ct)
    {
        var target = ResolveGenerated(relativePath);
        if (File.Exists(target)) File.Delete(target);
        return Task.CompletedTask;
    }

    public async Task AppendLogAsync(Scope scope, string line, CancellationToken ct)
    {
        var target = Resolve(scope, PagePath.Parse(PagePath.LogFileName));
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        EnsureNoLinksBetweenRootAnd(directory);

        var existing = File.Exists(target)
            ? await File.ReadAllTextAsync(target, ct)
            : $"# Registro de {scope}\n\n_Só acréscimos: uma linha por importação, migração ou consolidação. Gerado pelo Memorarias._\n\n";
        var flat = string.Join(' ', line.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        // Linha em branco entre o cabeçalho e o primeiro item para o markdown tratar como lista.
        var trimmed = existing.TrimEnd('\n');
        var separator = trimmed.Split('\n')[^1].StartsWith("- ", StringComparison.Ordinal) ? "\n" : "\n\n";
        await WriteAtomicAsync(target, trimmed + separator + "- " + flat + "\n", ct);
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
        var full = Path.GetFullPath(Path.Combine(_root, scope.RelativeRoot, path.Value));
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
