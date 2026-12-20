using Memorarias.Domain.Scopes;

namespace Memorarias.Infrastructure.Wiki.Scoping;

/// <summary>
/// Mapa de pastas para escopos, para quem não quer espalhar <c>.memorarias.toml</c> pelos repositórios.
/// Uma regra por linha: <c>pasta =&gt; workspace/projeto</c> ou <c>pasta =&gt; workspace/projetos|areas/projeto</c>; <c>#</c> comenta.
/// Vale a regra de pasta mais longa que contém a pasta de trabalho (comparando por pedaços inteiros do caminho, sem diferenciar maiúsculas).
/// </summary>
public sealed class ScopeMap
{
    public static ScopeMap Empty { get; } = new([]);

    private readonly IReadOnlyList<(string[] Segments, Scope Scope)> _rules;

    private ScopeMap(IReadOnlyList<(string[] Segments, Scope Scope)> rules) => _rules = rules;

    public int Count => _rules.Count;

    /// <summary>Linha malformada vira erro com o número da linha: mapa errado não pode falhar em silêncio.</summary>
    public static ScopeMap Parse(string text)
    {
        var rules = new List<(string[], Scope)>();
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var arrow = line.IndexOf("=>", StringComparison.Ordinal);
            if (arrow <= 0) throw new FormatException($"linha {number}: esperado \"pasta => workspace/projeto\"");

            var segments = Split(line[..arrow].Trim());
            if (segments.Length == 0) throw new FormatException($"linha {number}: pasta vazia");

            var parts = line[(arrow + 2)..].Trim().Split('/', StringSplitOptions.TrimEntries);
            try
            {
                rules.Add((segments, parts switch
                {
                    [var workspace, var project] => Scope.ForProject(workspace, project),
                    [var workspace, var kind, var project] when ScopeCategories.TryParse(kind, out var category) => Scope.ForProject(workspace, project, category),
                    _ => throw new FormatException("esperado workspace/projeto ou workspace/projetos|areas/projeto"),
                }));
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                throw new FormatException($"linha {number}: {ex.Message}");
            }
        }
        return new ScopeMap(rules);
    }

    public static ScopeMap Load(string file) => File.Exists(file) ? Parse(File.ReadAllText(file)) : Empty;

    public Scope? Match(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)) return null;
        var target = Split(workingDirectory);

        (string[] Segments, Scope Scope)? best = null;
        foreach (var rule in _rules)
        {
            if (rule.Segments.Length > target.Length) continue;
            if (!rule.Segments.Zip(target).All(p => string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase))) continue;
            if (best is null || rule.Segments.Length > best.Value.Segments.Length) best = rule;
        }
        return best?.Scope;
    }

    private static string[] Split(string path) =>
        path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
