using Memorarias.Domain.Scopes;

namespace Memorarias.Infrastructure.Wiki;

/// <summary>Uma pasta do layout antigo (<c>workspace/nome</c>) e para onde ela vai (<c>workspace/tipo/nome</c>).</summary>
public sealed record LayoutMove(string Workspace, string Name, ScopeCategory Category, int Pages)
{
    public string From => $"{Workspace}/{Name}";
    public string To => $"{Workspace}/{Category.DirectoryName()}/{Name}";
}

public sealed record LayoutPlan(IReadOnlyList<LayoutMove> Moves, IReadOnlyList<string> Problems);

/// <summary>
/// Move as pastas do layout antigo (<c>workspace/projeto</c>) para <c>workspace/projetos|areas/projeto</c>. Só move diretórios
/// inteiros, sem tocar no conteúdo, então o git registra renomeações e o histórico de cada página continua.
/// O mapa diz quais pastas são <c>areas</c>; as demais viram <c>projetos</c>.
/// </summary>
public static class LayoutMigration
{
    /// <summary>Linhas <c>workspace/nome =&gt; areas|projetos</c>; <c>#</c> comenta.</summary>
    public static IReadOnlyDictionary<string, ScopeCategory> ParseMap(string text)
    {
        var map = new Dictionary<string, ScopeCategory>(StringComparer.OrdinalIgnoreCase);
        var number = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var arrow = line.IndexOf("=>", StringComparison.Ordinal);
            if (arrow <= 0 || !ScopeCategories.TryParse(line[(arrow + 2)..], out var category))
                throw new ArgumentException($"mapa, linha {number}: use 'workspace/nome => areas' ou 'workspace/nome => projetos'.");
            var key = line[..arrow].Trim().Replace('\\', '/').Trim('/');
            if (key.Split('/').Length != 2 || key.Split('/').Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException($"mapa, linha {number}: a origem deve ser 'workspace/nome'.");
            map[key] = category;
        }

        return map;
    }

    public static LayoutPlan Plan(string wikiRoot, IReadOnlyDictionary<string, ScopeCategory> map)
    {
        var moves = new List<LayoutMove>();
        var problems = new List<string>();
        var root = Path.GetFullPath(wikiRoot);

        foreach (var workspaceDir in Directory.EnumerateDirectories(root).Where(d => !Path.GetFileName(d).StartsWith('.')).Order(StringComparer.Ordinal))
        {
            var workspace = Path.GetFileName(workspaceDir);
            if (workspace == Scope.GlobalWorkspace) continue;

            foreach (var directory in Directory.EnumerateDirectories(workspaceDir).Where(d => !Path.GetFileName(d).StartsWith('.')).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(directory);
                if (ScopeCategories.TryParse(name, out _)) continue; // já é pasta de tipo

                var pages = Directory.EnumerateFiles(directory, "*.md", SearchOption.AllDirectories).Count();
                if (pages == 0) continue;

                try
                {
                    _ = Scope.ForProject(workspace, name);
                }
                catch (ArgumentException)
                {
                    problems.Add($"{workspace}/{name}: nome que não é um escopo válido; renomeie ou apague a pasta antes de migrar.");
                    continue;
                }

                var category = map.TryGetValue($"{workspace}/{name}", out var mapped) ? mapped : ScopeCategory.Projects;
                var move = new LayoutMove(workspace, name, category, pages);
                if (Directory.Exists(Path.Combine(root, move.To)))
                    problems.Add($"{move.From}: o destino {move.To} já existe; junte as duas pastas à mão antes de migrar.");
                else
                    moves.Add(move);
            }
        }

        // Uma linha do mapa que já foi aplicada (a pasta já está em workspace/tipo/nome) não é problema: rodar de novo é seguro.
        foreach (var (key, category) in map.Where(m => !moves.Any(x => x.From.Equals(m.Key, StringComparison.OrdinalIgnoreCase))
                     && !Directory.Exists(Path.Combine(root, m.Key))))
        {
            var parts = key.Split('/');
            if (!Directory.Exists(Path.Combine(root, parts[0], category.DirectoryName(), parts[1])))
                problems.Add($"mapa: {key} não existe na wiki.");
        }

        return new LayoutPlan(moves, problems);
    }

    /// <summary>Aplica o plano. Recusa se houver problema, para nunca migrar pela metade.</summary>
    public static void Apply(string wikiRoot, LayoutPlan plan)
    {
        if (plan.Problems.Count > 0) throw new InvalidOperationException("O plano tem problemas; nada foi movido.");

        var root = Path.GetFullPath(wikiRoot);
        foreach (var move in plan.Moves)
        {
            var target = Path.Combine(root, move.To);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(Path.Combine(root, move.From), target);
        }
    }
}
