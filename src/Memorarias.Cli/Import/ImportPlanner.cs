using System.Text;
using System.Text.RegularExpressions;

namespace Memorarias.Cli.Import;

public sealed record ImportItem(string? Workspace, string? Project, string Path, string Title, string Body, IReadOnlyList<string> Tags, string Source)
{
    public string Destination => Workspace is null ? $"global/{Path}" : $"{Workspace}/{Project}/{Path}";
}

public sealed record ImportPlan(IReadOnlyList<ImportItem> Items, IReadOnlyList<string> Unmapped, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Ignored);

/// <summary>Transforma os arquivos do export em páginas da wiki; não grava nada.</summary>
public static partial class ImportPlanner
{
    public const string ImportTag = "importado-claude";
    private const int MaxTitleLength = 90;
    private const int MaxSlugLength = 100;

    private static readonly string[] RuleNames = ["preferences", "ways-of-working", "conventions", "notion-conventions", "conventions-and-workflow"];

    public const string ClaudeSource = "export de memórias do Claude";

    /// <summary>Rótulo da fonte no rodapé da página: uma linha curta, sem crases nem quebras, ou o padrão.</summary>
    public static string CleanSourceLabel(string? label, string fallback)
    {
        if (string.IsNullOrWhiteSpace(label)) return fallback;
        var cleaned = string.Join(' ', label.Replace('`', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length > 80) cleaned = cleaned[..80].TrimEnd();
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    public static ImportPlan Plan(IReadOnlyList<ExportFile> files, ImportMap map, string? exportDate, string sourceLabel = ClaudeSource)
    {
        var items = new List<ImportItem>();
        var unmapped = new List<string>();
        var conflicts = new List<string>();
        var ignored = new List<string>();
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            var target = map.Resolve(file.RelativePath);
            if (target is null) { unmapped.Add(file.RelativePath); continue; }
            if (target.Ignore) { ignored.Add(file.RelativePath); continue; }

            var item = Build(file, target, exportDate, sourceLabel);
            if (taken.TryGetValue(item.Destination, out var other))
            {
                conflicts.Add($"{file.RelativePath} e {other} caem no mesmo lugar ({item.Destination})");
                continue;
            }

            taken[item.Destination] = file.RelativePath;
            items.Add(item);
        }

        return new ImportPlan(items, unmapped, conflicts, ignored);
    }

    /// <summary>Tag de origem: a do export do Claude é a original; Notion e o resto ganham a sua.</summary>
    private static string OriginTag(string sourceLabel)
        => sourceLabel == ClaudeSource ? ImportTag
            : sourceLabel == NotionExport.SourceLabel ? "importado-notion"
            : "importado";

    private static ImportItem Build(ExportFile file, ImportTarget target, string? exportDate, string sourceLabel)
    {
        var slug = Slug(file.Name);
        var root = file.RelativePath.IndexOf('/') < 0;
        var kind = file.RelativePath.StartsWith("topics/", StringComparison.OrdinalIgnoreCase) ? "topico"
            : file.RelativePath.Contains("areas/", StringComparison.OrdinalIgnoreCase) ? "area"
            : file.RelativePath.StartsWith("projects/", StringComparison.OrdinalIgnoreCase) ? "projeto-claude"
            : target.IsGlobal ? "perfil"
            : "projeto";

        string path;
        if (target.IsGlobal)
        {
            var name = root ? slug switch { "profile" => "perfil", "preferences" => "preferencias", _ => slug } : slug;
            path = $"profile/{name}.md";
        }
        else
        {
            // "feedback" é como o Claude Code marca as instruções do usuário sobre o jeito de trabalhar.
            var section = target.Section
                ?? (RuleNames.Contains(slug) || file.Type == "feedback" ? "_rules"
                    : slug.StartsWith("decisions", StringComparison.Ordinal) ? "decisions"
                    : "concepts");
            path = $"{section}/{slug}.md";
        }

        var title = TitleOf(file);
        var body = new StringBuilder();
        if (file.Description is { Length: > 0 } d && !d.Equals(title, StringComparison.Ordinal)) body.Append('_').Append(d).Append("_\n\n");
        if (file.Aliases.Count > 0) body.Append("Também chamado de: ").AppendJoin(", ", file.Aliases).Append("\n\n");
        body.Append(file.Body.Length > 0 ? file.Body : "(sem conteúdo)");
        body.Append($"\n\n> Fonte: {sourceLabel}").Append(exportDate is null ? "" : $" ({exportDate})").Append($", `{file.RelativePath}`");

        return new ImportItem(target.Workspace, target.Project, path, title, body.ToString(), [OriginTag(sourceLabel), kind], file.RelativePath);
    }

    /// <summary>Título curto: a descrição até o primeiro " — " (ou cortada em palavra); sem descrição, o nome do arquivo.</summary>
    public static string TitleOf(ExportFile file)
    {
        if (file.Title is { Length: > 0 } explicitTitle) return explicitTitle.Length <= 200 ? explicitTitle.Trim() : explicitTitle[..200].Trim();

        var text = file.Description ?? Humanize(file.Name);
        var dash = text.IndexOf(" — ", StringComparison.Ordinal);
        if (dash > 8) text = text[..dash];
        if (text.Length > MaxTitleLength)
        {
            var cut = text.LastIndexOf(' ', MaxTitleLength);
            text = text[..(cut > 20 ? cut : MaxTitleLength)].TrimEnd(',', ';', ':', ' ') + "…";
        }

        return text.Trim();
    }

    private static string Humanize(string name)
    {
        var text = name.Replace('-', ' ').Replace('_', ' ').Trim();
        return text.Length == 0 ? name : char.ToUpperInvariant(text[0]) + text[1..];
    }

    internal static string Slug(string name)
    {
        // "História" vira "historia", não "hist-ria". Tabela própria em vez de Normalize(FormD), que não decompõe nada
        // quando o runtime roda em modo invariante de globalização.
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Trim().ToLowerInvariant())
            sb.Append(Folded.TryGetValue(c, out var plain) ? plain : c);

        var slug = Hyphens().Replace(NotSlug().Replace(sb.ToString(), "-"), "-").Trim('-', '.');
        if (slug.Length > MaxSlugLength) slug = slug[..MaxSlugLength].TrimEnd('-', '.');
        return slug.Length == 0 ? "pagina" : slug;
    }

    private static readonly Dictionary<char, char> Folded = BuildFolded();

    private static Dictionary<char, char> BuildFolded()
    {
        var map = new Dictionary<char, char>();
        foreach (var (plain, accented) in new[] { ('a', "àáâãäåā"), ('e', "èéêëē"), ('i', "ìíîïī"), ('o', "òóôõöøō"), ('u', "ùúûüū"), ('c', "çć"), ('n', "ñ"), ('y', "ýÿ") })
            foreach (var c in accented) map[c] = plain;
        return map;
    }

    [GeneratedRegex("-{2,}")]
    private static partial Regex Hyphens();

    [GeneratedRegex(@"[^a-z0-9._-]+")]
    private static partial Regex NotSlug();
}
