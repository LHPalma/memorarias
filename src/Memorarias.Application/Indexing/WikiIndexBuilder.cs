using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Application.Indexing;

/// <summary>Uma página como o índice a enxerga: caminho, título e uma linha de descrição.</summary>
public sealed record IndexEntry(PagePath Path, string Title, string Description);

/// <summary>Quantas páginas um escopo tem, para o índice do workspace.</summary>
public sealed record ScopeCount(Scope Scope, int Pages);

/// <summary>
/// Monta os mapas em markdown da wiki (<c>_index.md</c>), no formato "título — descrição" com contagens.
/// Função pura: quem grava é o <see cref="RebuildIndexes"/>. O índice do escopo é a porta de entrada: lista tudo o que
/// não está numa pasta grande e aponta para o índice de cada pasta grande, para ler do geral ao específico.
/// </summary>
public static partial class WikiIndexBuilder
{
    /// <summary>Pasta com mais páginas diretas que isto ganha um <c>_index.md</c> próprio em vez de listar tudo no do escopo.</summary>
    public const int InlineLimit = 12;

    private const int MaxDescriptionLength = 110;
    private const string Notice = "_Mapa gerado automaticamente pelo Memorarias; edições feitas aqui se perdem._";

    /// <summary>Arquivos do escopo: o <c>_index.md</c> da raiz e o de cada pasta grande, indexados pelo caminho relativo ao escopo.</summary>
    public static IReadOnlyDictionary<string, string> ForScope(Scope scope, IReadOnlyList<IndexEntry> entries)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var knowledge = entries.Where(e => !e.Path.IsGenerated && e.Path.Section != "sessions").OrderBy(e => e.Path.Value, StringComparer.Ordinal).ToList();
        var sessions = entries.Count(e => e.Path.Section == "sessions");

        var directories = knowledge
            .GroupBy(e => DirectoryOf(e.Path.Value), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        var big = directories.Where(g => g.Count() > InlineLimit).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

        var root = new StringBuilder();
        root.Append("# ").Append(scope).Append('\n').Append('\n').Append(Notice).Append('\n').Append('\n');
        root.Append(Count(knowledge.Count, "página")).Append(" de conhecimento").Append(sessions > 0 ? $"; {Count(sessions, "sessão", "sessões")} em `sessions/`." : ".").Append('\n');

        foreach (var directory in directories)
        {
            var name = directory.Key;
            if (big.Contains(name))
            {
                root.Append('\n').Append("- [").Append(name).Append("/](").Append(name).Append('/').Append(PagePath.IndexFileName).Append(") — ")
                    .Append(Count(directory.Count(), "página")).Append('\n');
                result[$"{name}/{PagePath.IndexFileName}"] = ForFolder(scope, name, [.. directory]);
                continue;
            }

            root.Append('\n').Append(name.Length == 0 ? "## (raiz)" : $"## {name}/ ({directory.Count()})").Append('\n').Append('\n');
            foreach (var entry in directory) root.Append(Line(entry, entry.Path.Value));
        }

        result[PagePath.IndexFileName] = root.ToString();
        return result;
    }

    private static string ForFolder(Scope scope, string folder, IReadOnlyList<IndexEntry> entries)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(scope).Append('/').Append(folder).Append('/').Append('\n').Append('\n').Append(Notice).Append('\n').Append('\n');
        sb.Append(Count(entries.Count, "página")).Append(". [← índice de ").Append(scope).Append("](").Append(string.Concat(Enumerable.Repeat("../", folder.Count(c => c == '/') + 1))).Append(PagePath.IndexFileName).Append(")\n\n");
        foreach (var entry in entries) sb.Append(Line(entry, entry.Path.Value[(folder.Length + 1)..]));
        return sb.ToString();
    }

    /// <summary>Índice do workspace: seus projetos e áreas com a contagem de páginas.</summary>
    public static string ForWorkspace(string workspace, IReadOnlyList<ScopeCount> scopes)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(workspace).Append('\n').Append('\n').Append(Notice).Append('\n');
        foreach (var category in new[] { ScopeCategory.Projects, ScopeCategory.Areas })
        {
            var group = scopes.Where(s => s.Scope.Category == category).OrderBy(s => s.Scope.Project, StringComparer.Ordinal).ToList();
            if (group.Count == 0) continue;
            sb.Append('\n').Append("## ").Append(category.DirectoryName()).Append(" (").Append(group.Count).Append(")\n\n");
            foreach (var item in group)
                sb.Append("- [").Append(item.Scope.Project).Append("](").Append(category.DirectoryName()).Append('/').Append(item.Scope.Project).Append('/').Append(PagePath.IndexFileName)
                  .Append(") — ").Append(Count(item.Pages, "página")).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>Índice da raiz da wiki: o perfil global e cada workspace.</summary>
    public static string ForRoot(IReadOnlyList<ScopeCount> scopes)
    {
        var sb = new StringBuilder();
        sb.Append("# Memória\n\n").Append(Notice).Append('\n');
        var global = scopes.FirstOrDefault(s => s.Scope.Kind == ScopeKind.Global);
        if (global is not null)
            sb.Append("\n- [Perfil global](").Append(Scope.GlobalWorkspace).Append('/').Append(Scope.GlobalProject).Append('/').Append(PagePath.IndexFileName).Append(") — ")
              .Append(Count(global.Pages, "página")).Append('\n');

        sb.Append('\n').Append("## Workspaces\n\n");
        foreach (var workspace in scopes.Where(s => s.Scope.Kind == ScopeKind.Project).GroupBy(s => s.Scope.Workspace).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var projects = workspace.Count(s => s.Scope.Category == ScopeCategory.Projects);
            var areas = workspace.Count(s => s.Scope.Category == ScopeCategory.Areas);
            sb.Append("- [").Append(workspace.Key).Append("](").Append(workspace.Key).Append('/').Append(PagePath.IndexFileName).Append(") — ")
              .Append(Count(projects, "projeto")).Append(", ").Append(Count(areas, "área")).Append(", ").Append(Count(workspace.Sum(s => s.Pages), "página")).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Uma linha de descrição para a página: o "Resumo:" se houver (linhas de banco do Notion), senão a primeira linha de texto
    /// que não seja título, citação ou tabela, sem marcação markdown e cortada em palavra.
    /// </summary>
    public static string Describe(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(40).ToList();
        var summary = lines.FirstOrDefault(l => l.StartsWith("Resumo:", StringComparison.OrdinalIgnoreCase));
        var text = summary is not null ? summary["Resumo:".Length..] : lines.FirstOrDefault(IsProse) ?? string.Empty;
        text = Markup().Replace(Links().Replace(text, "$1"), string.Empty);
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (text.Length <= MaxDescriptionLength) return text;

        var cut = text.LastIndexOf(' ', MaxDescriptionLength);
        return text[..(cut > 30 ? cut : MaxDescriptionLength)].TrimEnd(',', ';', ':', '.', ' ') + "…";
    }

    private static bool IsProse(string line) =>
        !(line.StartsWith('#') || line.StartsWith('>') || line.StartsWith('|') || line.StartsWith("---", StringComparison.Ordinal)
          || line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("!["));

    private static string Line(IndexEntry entry, string link)
    {
        var title = entry.Title.Replace("[", "(").Replace("]", ")");
        var target = link.Replace(" ", "%20", StringComparison.Ordinal);
        return $"- [{title}]({target})" + (entry.Description.Length > 0 && !entry.Description.Equals(entry.Title, StringComparison.OrdinalIgnoreCase) ? $" — {entry.Description}" : string.Empty) + "\n";
    }

    private static string DirectoryOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : string.Empty;

    private static string Count(int n, string singular, string? plural = null) =>
        n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? singular : plural ?? singular + "s");

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Links();

    [GeneratedRegex(@"[*_`~]+")]
    private static partial Regex Markup();
}
