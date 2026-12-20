using System.Text;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Infrastructure.Wiki;

public sealed record RawFile(string RelativePath, byte[] Content);

public sealed record RawSnapshotResult(int Added, int Updated, int Removed, int Unchanged)
{
    public bool Changed => Added + Updated + Removed > 0;
}

/// <summary>
/// Cópia de documentos de um repositório (SRS, ADRs…) para <c>&lt;escopo&gt;/raw/&lt;nome&gt;/</c>. Não é memória: a pasta <c>raw/</c> é reservada,
/// nada nela entra na busca nem no contexto das sessões, mas vai no git da wiki. A cópia é um espelho: o que sumiu da origem sai dela.
/// Ao lado fica <c>raw/&lt;nome&gt;.origem.txt</c>, com de onde veio e de qual commit.
/// </summary>
public static class RawSnapshot
{
    public const long MaxFileBytes = 512 * 1024;
    public const long MaxTotalBytes = 20L * 1024 * 1024;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".puml", ".mmd", ".sql", ".yml", ".yaml", ".json",
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea",
    };

    /// <summary>Arquivos de texto da pasta, sem seguir links nem entrar em pastas de build. Estourar o limite total é erro, não corte silencioso.</summary>
    public static IReadOnlyList<RawFile> Collect(string sourceDirectory, out IReadOnlyList<string> skipped)
    {
        var root = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"pasta não encontrada: {sourceDirectory}");

        var files = new List<RawFile>();
        var ignored = new List<string>();
        long total = 0;

        void Walk(string directory)
        {
            foreach (var file in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
            {
                var info = new FileInfo(file);
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (info.LinkTarget is not null || !Extensions.Contains(info.Extension)) { ignored.Add(relative); continue; }
                if (info.Length > MaxFileBytes) { ignored.Add($"{relative} (maior que {MaxFileBytes / 1024} KB)"); continue; }

                total += info.Length;
                if (total > MaxTotalBytes) throw new InvalidOperationException($"os documentos passam de {MaxTotalBytes / (1024 * 1024)} MB; aponte uma pasta menor");
                files.Add(new RawFile(relative, File.ReadAllBytes(file)));
            }

            foreach (var child in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
            {
                var info = new DirectoryInfo(child);
                if (info.LinkTarget is not null || SkippedDirectories.Contains(info.Name)) continue;
                Walk(child);
            }
        }

        Walk(root);
        skipped = ignored;
        return files;
    }

    public static RawSnapshotResult Apply(string wikiRoot, Scope scope, string name, IReadOnlyList<RawFile> files, string origin)
    {
        if (scope.Kind != ScopeKind.Project) throw new ArgumentException("a pasta raw/ é de um projeto ou área, não do perfil global", nameof(scope));
        if (name.Length == 0 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) || name.StartsWith('.'))
            throw new ArgumentException("nome da cópia inválido (use letras, números, '-', '_' ou '.')", nameof(name));

        var rawRoot = Path.Combine(Path.GetFullPath(wikiRoot), scope.RelativeRoot.Replace('/', Path.DirectorySeparatorChar), PagePath.RawDirectoryName);
        var target = Path.Combine(rawRoot, name);
        Directory.CreateDirectory(target);

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        int added = 0, updated = 0, unchanged = 0;
        foreach (var file in files)
        {
            var destination = SafeDestination(target, file.RelativePath);
            wanted.Add(Path.GetFullPath(destination));

            if (File.Exists(destination))
            {
                if (File.ReadAllBytes(destination).AsSpan().SequenceEqual(file.Content)) { unchanged++; continue; }
                updated++;
            }
            else
            {
                added++;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, file.Content);
        }

        var removed = 0;
        foreach (var existing in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).ToList())
        {
            if (wanted.Contains(Path.GetFullPath(existing))) continue;
            File.Delete(existing);
            removed++;
        }
        foreach (var directory in Directory.EnumerateDirectories(target, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);

        var originFile = Path.Combine(rawRoot, $"{name}.origem.txt");
        var originText = origin.TrimEnd() + "\n";
        if (!File.Exists(originFile) || File.ReadAllText(originFile, Encoding.UTF8) != originText)
            File.WriteAllText(originFile, originText, new UTF8Encoding(false));

        return new RawSnapshotResult(added, updated, removed, unchanged);
    }

    private static string SafeDestination(string target, string relative)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Split('/').Any(s => s is "" or "." or ".."))
            throw new ArgumentException($"caminho inválido na cópia: {relative}");

        var full = Path.GetFullPath(Path.Combine(target, relative));
        if (!full.StartsWith(Path.GetFullPath(target) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException($"caminho fora da pasta da cópia: {relative}");
        return full;
    }
}
