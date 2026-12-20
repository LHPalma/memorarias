using System.Text;
using System.Text.RegularExpressions;

namespace Memorarias.Cli.Import;

/// <summary>
/// Lê um export de Markdown do Notion (pasta ou .zip): tira o hash de 32 caracteres dos nomes, usa o primeiro "# " como título
/// e ignora as tabelas (.csv). O caminho que o mapa enxerga começa depois das pastas que todos os arquivos têm em comum.
/// </summary>
public static partial class NotionExport
{
    public const string SourceLabel = "export do Notion";

    public static (IReadOnlyList<ExportFile> Files, string? ExportDate, IReadOnlyList<string> Skipped) Read(string source)
    {
        if (File.Exists(source) && source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var temp = Path.Combine(Path.GetTempPath(), "memorarias-import-" + Guid.NewGuid().ToString("N"));
            try
            {
                ClaudeExport.ExtractZip(source, temp);
                return ReadDirectory(temp);
            }
            finally
            {
                try { Directory.Delete(temp, recursive: true); } catch (IOException) { /* temporário: o sistema limpa depois */ }
            }
        }

        if (!Directory.Exists(source)) throw new MemoryApiException($"'{source}' não é uma pasta nem um arquivo .zip.");
        return ReadDirectory(source);
    }

    public static (IReadOnlyList<ExportFile> Files, string? ExportDate, IReadOnlyList<string> Skipped) ReadDirectory(string root)
    {
        var skipped = new List<string>();
        var raw = new List<(string[] Segments, string Text)>();
        foreach (var path in Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped.Add($"{relative} (link simbólico)"); continue; }
            if (info.Length > ClaudeExport.MaxFileBytes) { skipped.Add($"{relative} (maior que {ClaudeExport.MaxFileBytes / 1000} KB)"); continue; }
            if (raw.Count >= ClaudeExport.MaxFiles) { skipped.Add($"{relative} (limite de {ClaudeExport.MaxFiles} arquivos)"); continue; }
            raw.Add((relative.Split('/').Select(StripHash).ToArray(), File.ReadAllText(path, Encoding.UTF8)));
        }

        // Pastas que todo arquivo tem em comum ("Particular e Compartilhado/Cérebro Claude") só atrapalham o mapa.
        var skip = 0;
        while (raw.Count > 0 && raw.All(r => r.Segments.Length > skip + 1) && raw.Select(r => r.Segments[skip]).Distinct(StringComparer.Ordinal).Count() == 1) skip++;

        var files = raw.Select(r => ToFile(r.Segments[skip..], r.Text)).ToList();
        return (files, null, skipped);
    }

    private static ExportFile ToFile(string[] segments, string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF');
        var fileName = Path.GetFileNameWithoutExtension(segments[^1]);
        var relative = string.Join('/', [.. segments[..^1], fileName + ".md"]);
        // Pasta pai + nome basta para ser único e curto o bastante para o limite de caminho; páginas soltas na raiz ficam só com o nome.
        var name = segments.Length > 2 ? $"{segments[^2]}-{fileName}" : fileName;

        string? title = null;
        var lines = text.Split('\n').ToList();
        var index = lines.FindIndex(l => l.Trim().Length > 0);
        if (index >= 0 && lines[index].StartsWith("# ", StringComparison.Ordinal))
        {
            title = lines[index][2..].Trim();
            lines.RemoveAt(index);
        }

        var body = string.Join('\n', lines).Trim();
        return new ExportFile(relative, name, null, [], body, null, string.IsNullOrWhiteSpace(title) ? fileName : title);
    }

    private static string StripHash(string segment)
    {
        var stripped = TrailingHash().Replace(segment, string.Empty);
        return stripped.Length == 0 ? segment : stripped;
    }

    [GeneratedRegex(@" [0-9a-f]{32}(?=(\.[A-Za-z0-9]+)?$)")]
    private static partial Regex TrailingHash();
}
