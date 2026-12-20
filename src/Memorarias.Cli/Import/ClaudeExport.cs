using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Memorarias.Cli.Import;

/// <summary>Um arquivo do export de memórias do Claude (frontmatter simples + marcadores).</summary>
public sealed record ExportFile(string RelativePath, string Name, string? Description, IReadOnlyList<string> Aliases, string Body, string? Type = null, string? Title = null);

/// <summary>Lê o export de memórias do Claude: uma pasta (ou .zip) com profile.md, preferences.md, areas/, topics/ e projects/.</summary>
public static partial class ClaudeExport
{
    public const int MaxFiles = 2000;
    public const long MaxFileBytes = 200_000;
    public const long MaxZipBytes = 50_000_000;

    /// <summary>Lê uma pasta ou um .zip. O conteúdo é tratado como dado: nada é executado e links simbólicos são ignorados.</summary>
    public static (IReadOnlyList<ExportFile> Files, string? ExportDate, IReadOnlyList<string> Skipped) Read(string source)
    {
        if (File.Exists(source) && source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var temp = Path.Combine(Path.GetTempPath(), "memorarias-import-" + Guid.NewGuid().ToString("N"));
            try
            {
                ExtractZip(source, temp);
                return ReadDirectory(temp, Path.GetFileNameWithoutExtension(source));
            }
            finally
            {
                try { Directory.Delete(temp, recursive: true); } catch (IOException) { /* temporário: o sistema limpa depois */ }
            }
        }

        if (!Directory.Exists(source)) throw new MemoryApiException($"'{source}' não é uma pasta nem um arquivo .zip.");
        return ReadDirectory(source, new DirectoryInfo(source).Name);
    }

    public static (IReadOnlyList<ExportFile> Files, string? ExportDate, IReadOnlyList<string> Skipped) ReadDirectory(string root, string label)
    {
        // O zip do Claude traz tudo dentro de uma pasta "claude-memory-AAAA-MM-DD"; desce um nível se for o caso.
        var rootInfo = new DirectoryInfo(root);
        var subdirs = rootInfo.GetDirectories();
        if (rootInfo.GetFiles("*.md").Length == 0 && subdirs.Length == 1 && !IsExportFolder(subdirs[0].Name))
        {
            rootInfo = subdirs[0];
            label = rootInfo.Name;
        }

        var date = DateInName().Match(label) is { Success: true } m ? m.Value : null;
        var files = new List<ExportFile>();
        var skipped = new List<string>();

        foreach (var path in Directory.EnumerateFiles(rootInfo.FullName, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            var relative = Path.GetRelativePath(rootInfo.FullName, path).Replace('\\', '/');
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped.Add($"{relative} (link simbólico)"); continue; }
            if (info.Length > MaxFileBytes) { skipped.Add($"{relative} (maior que {MaxFileBytes / 1000} KB)"); continue; }
            if (files.Count >= MaxFiles) { skipped.Add($"{relative} (limite de {MaxFiles} arquivos)"); continue; }
            files.Add(Parse(relative, File.ReadAllText(path, Encoding.UTF8)));
        }

        return (files, date, skipped);
    }

    public static ExportFile Parse(string relativePath, string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF');
        string? description = null;
        string? type = null;
        var aliases = new List<string>();
        var body = text;

        if (text.StartsWith("---\n", StringComparison.Ordinal))
        {
            var end = text.IndexOf("\n---", 4, StringComparison.Ordinal);
            if (end >= 0)
            {
                foreach (var line in text[4..end].Split('\n'))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var key = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();
                    if (key.Equals("description", StringComparison.OrdinalIgnoreCase)) description = Unquote(value);
                    else if (key.Equals("type", StringComparison.OrdinalIgnoreCase) && value.Length > 0) type = Unquote(value).ToLowerInvariant(); // memória do Claude Code: feedback|project|user|reference
                    else if (key.Equals("aliases", StringComparison.OrdinalIgnoreCase))
                        aliases.AddRange(Unquote(value.Trim('[', ']')).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Unquote));
                }

                var after = text.IndexOf('\n', end + 1);
                body = after < 0 ? string.Empty : text[(after + 1)..];
            }
        }

        var name = Path.GetFileNameWithoutExtension(relativePath);
        return new ExportFile(relativePath, name, string.IsNullOrWhiteSpace(description) ? null : description, aliases, CleanBody(body), type);
    }

    /// <summary>Remove linhas soltas de lixo de escrita ("FINAL WRITE") e aparas de espaço; o resto do texto fica como está.</summary>
    private static string CleanBody(string body) =>
        string.Join('\n', body.Split('\n').Where(line => !line.Trim().Equals("FINAL WRITE", StringComparison.Ordinal))).Trim();

    private static string Unquote(string value)
    {
        value = value.Trim();
        return value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))
            ? value[1..^1].Replace("\\\"", "\"")
            : value;
    }

    private static bool IsExportFolder(string name) => name is "areas" or "topics" or "projects";

    public static void ExtractZip(string zipPath, string destination)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxFiles) throw new MemoryApiException("O zip tem arquivos demais para ser um export de memórias.");
        if (archive.Entries.Sum(e => e.Length) > MaxZipBytes) throw new MemoryApiException("O zip é grande demais para ser um export de memórias.");

        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        foreach (var entry in archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)))
        {
            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(root, StringComparison.Ordinal))
                throw new MemoryApiException($"O zip tem um caminho fora da pasta ({entry.FullName}); importação cancelada.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
        }
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}")]
    private static partial Regex DateInName();
}
