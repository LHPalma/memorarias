using System.Text;
using System.Text.RegularExpressions;
using Memorarias.Domain.Scopes;

namespace Memorarias.Cli.Import;

public sealed record ImportItem(string? Workspace, string? Project, ScopeCategory Category, string Path, string Title, string Body, IReadOnlyList<string> Tags, string Source)
{
    public string Destination => Workspace is null ? $"global/{Path}" : $"{Workspace}/{Category.DirectoryName()}/{Project}/{Path}";

    /// <summary>Nome do tipo (<c>projetos</c>/<c>areas</c>) para enviar ao servidor; nulo no perfil global.</summary>
    public string? Kind => Workspace is null ? null : Category.DirectoryName();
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

    /// <summary>Quando uma seção de um escopo passa disto, as páginas passam a ser agrupadas em subpastas pela pasta de origem no export.</summary>
    public const int GroupThreshold = 12;

    public static ImportPlan Plan(IReadOnlyList<ExportFile> files, ImportMap map, string? exportDate, string sourceLabel = ClaudeSource)
    {
        var unmapped = new List<string>();
        var ignored = new List<string>();
        var candidates = new List<Candidate>();

        foreach (var file in files)
        {
            if (map.Match(file.RelativePath) is not { } match) { unmapped.Add(file.RelativePath); continue; }
            if (match.Target.Ignore) { ignored.Add(file.RelativePath); continue; }

            var (group, parent) = FoldersOf(file.RelativePath, match.Prefix);
            candidates.Add(new Candidate(file, match.Target, match.Prefix, group, parent));
        }

        // Num export do Notion, "Tema.md" e a pasta "Tema/" andam juntas: a página do tema entra na subpasta dos filhos.
        var folders = candidates.Where(c => c.Group is not null).Select(c => (c.Prefix, Folder: c.Group!)).ToHashSet();
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var stem = Path.GetFileNameWithoutExtension(c.File.RelativePath);
            if (c.Group is null && !c.Target.IsGlobal && folders.Contains((c.Prefix, stem)) && IsDirectlyUnder(c.File.RelativePath, c.Prefix))
                candidates[i] = c with { Group = stem };
        }

        // Seção grande demais para ficar solta: as pastas de origem com 2+ páginas viram subpasta (um nível só).
        var sectionSize = candidates.Where(c => !c.Target.IsGlobal).GroupBy(c => (Scope: c.Target.ToString(), Section: SectionOf(c))).ToDictionary(g => g.Key, g => g.Count());
        var grouped = candidates
            .Where(c => !c.Target.IsGlobal && c.Group is not null && sectionSize[(c.Target.ToString(), SectionOf(c))] > GroupThreshold)
            .GroupBy(c => (Scope: c.Target.ToString(), Section: SectionOf(c), c.Group))
            .Where(g => g.Count() >= 2)
            .Select(g => g.Key)
            .ToHashSet();

        var items = new List<ImportItem>();
        var conflicts = new List<string>();
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var clash in candidates
                     .Select(c => (Candidate: c, Folder: grouped.Contains((c.Target.ToString(), SectionOf(c), c.Group)) ? FolderSlug(c.Group!) : null))
                     .GroupBy(x => Destination(x.Candidate, x.Folder), StringComparer.OrdinalIgnoreCase))
        {
            // Nomes iguais em pastas diferentes do export: o nome da pasta de origem desempata.
            var qualify = clash.Count() > 1 && clash.All(x => x.Candidate.Parent is not null);
            foreach (var (candidate, folder) in clash)
            {
                var item = Build(candidate.File, candidate.Target, exportDate, sourceLabel, folder, qualify ? candidate.Parent : null);
                if (taken.TryGetValue(item.Destination, out var other))
                {
                    conflicts.Add($"{candidate.File.RelativePath} e {other} caem no mesmo lugar ({item.Destination})");
                    continue;
                }

                taken[item.Destination] = candidate.File.RelativePath;
                items.Add(item);
            }
        }

        // A ordem do plano segue a do export, não a dos grupos acima.
        var order = files.Select((f, i) => (f.RelativePath, i)).ToDictionary(x => x.RelativePath, x => x.i, StringComparer.Ordinal);
        items = [.. items.OrderBy(i => order[i.Source])];
        return new ImportPlan(items, unmapped, conflicts, ignored);
    }

    private sealed record Candidate(ExportFile File, ImportTarget Target, string Prefix, string? Group, string? Parent);

    /// <summary>Primeira pasta e pasta imediata do arquivo, contadas depois do prefixo do mapa (nulas se o arquivo está direto nele).</summary>
    private static (string? Group, string? Parent) FoldersOf(string relativePath, string prefix)
    {
        var rest = relativePath.Length > prefix.Length ? relativePath[(prefix.Length + 1)..] : string.Empty;
        var folders = rest.Split('/').SkipLast(1).ToArray();
        return folders.Length == 0 ? (null, null) : (folders[0], folders[^1]);
    }

    /// <summary>Nome curto da subpasta: só o que vem antes do " — " ("Filosofia — Cinismo, Sátira…" vira "filosofia").</summary>
    private static string FolderSlug(string folder)
    {
        var dash = folder.IndexOf(" — ", StringComparison.Ordinal);
        var short_ = dash > 0 ? Slug(folder[..dash]) : string.Empty;
        return short_.Length > 0 && short_ != "pagina" ? short_ : Slug(folder);
    }

    private static bool IsDirectlyUnder(string relativePath, string prefix) =>
        relativePath.Length > prefix.Length && !relativePath[(prefix.Length + 1)..].Contains('/');

    private static string SectionOf(Candidate c) => c.Target.Section ?? DefaultSection(c.File, Slug(c.File.Name));

    private static string DefaultSection(ExportFile file, string slug) =>
        RuleNames.Contains(slug) || file.Type == "feedback" ? "_rules"
        : slug.StartsWith("decisions", StringComparison.Ordinal) ? "decisions"
        : "concepts";

    private static string Destination(Candidate c, string? folder)
    {
        var slug = Slug(c.File.Name);
        var name = c.Target.IsGlobal ? $"profile/{slug}.md" : $"{SectionOf(c)}/{(folder is null ? "" : folder + "/")}{slug}.md";
        return c.Target.IsGlobal ? $"global/{name}" : $"{c.Target}/{name}";
    }

    /// <summary>Tag de origem: a do export do Claude é a original; Notion e o resto ganham a sua.</summary>
    private static string OriginTag(string sourceLabel)
        => sourceLabel == ClaudeSource ? ImportTag
            : sourceLabel == NotionExport.SourceLabel ? "importado-notion"
            : "importado";

    private static ImportItem Build(ExportFile file, ImportTarget target, string? exportDate, string sourceLabel, string? folder, string? qualifier)
    {
        var slug = Slug(qualifier is null ? file.Name : $"{qualifier}-{file.Name}");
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
            var section = target.Section ?? DefaultSection(file, Slug(file.Name));
            path = $"{section}/{(folder is null ? "" : folder + "/")}{slug}.md";
        }

        var title = TitleOf(file);
        var body = new StringBuilder();
        if (file.Description is { Length: > 0 } d && !d.Equals(title, StringComparison.Ordinal)) body.Append('_').Append(d).Append("_\n\n");
        if (file.Aliases.Count > 0) body.Append("Também chamado de: ").AppendJoin(", ", file.Aliases).Append("\n\n");
        body.Append(file.Body.Length > 0 ? file.Body : "(sem conteúdo)");
        body.Append($"\n\n> Fonte: {sourceLabel}").Append(exportDate is null ? "" : $" ({exportDate})").Append($", `{file.RelativePath}`");

        return new ImportItem(target.Workspace, target.Project, target.Category, path, title, body.ToString(), [OriginTag(sourceLabel), kind], file.RelativePath);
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
