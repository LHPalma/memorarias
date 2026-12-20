using Memorarias.Domain.Scopes;

namespace Memorarias.Cli.Import;

/// <summary>Para onde um grupo de arquivos do export vai: perfil global ou workspace/tipo/projeto.</summary>
public sealed record ImportTarget(string? Workspace, string? Project, bool Ignore = false, string? Section = null, ScopeCategory Category = ScopeCategory.Projects)
{
    public bool IsGlobal => Workspace is null && !Ignore;
    public static ImportTarget Global { get; } = new(null, null);
    public static ImportTarget Skip { get; } = new(null, null, Ignore: true);
    public override string ToString() => Ignore ? "ignorar" : IsGlobal ? "global" : $"{Workspace}/{Category.DirectoryName()}/{Project}" + (Section is null ? "" : $"#{Section}");
}

/// <summary>
/// Mapa do import: linhas <c>prefixo =&gt; destino</c>. O prefixo é um caminho do export (arquivo ou pasta, ex.:
/// <c>areas/firc-crm.md</c>, <c>projects/FIRC CRM</c>, <c>topics</c>); o destino é <c>global</c>, <c>workspace/projeto</c> ou <c>workspace/areas/nome</c>
/// (<c>workspace/projetos/nome</c> é o mesmo que <c>workspace/nome</c>), com <c>#seção</c> opcional, ex.: <c>forte/firc#decisions</c>.
/// O destino <c>ignorar</c> deixa o arquivo de fora de propósito (ex.: duplicata). Vale o prefixo mais longo. Linhas vazias e as que começam com <c>#</c> são ignoradas.
/// </summary>
public sealed class ImportMap
{
    private static readonly string[] AllowedSections = ["concepts", "decisions", "gotchas", "procedures", "_rules"];
    private readonly List<(string Prefix, ImportTarget Target)> _rules = [];

    public static ImportMap Default { get; } = Parse("""
        profile.md => global
        preferences.md => global
        topics => global
        """);

    public IReadOnlyList<(string Prefix, ImportTarget Target)> Rules => _rules;

    public static ImportMap Parse(string text)
    {
        var map = new ImportMap();
        var number = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var arrow = line.IndexOf("=>", StringComparison.Ordinal);
            if (arrow <= 0) throw new MemoryApiException($"mapa, linha {number}: use 'prefixo => destino'.");
            var prefix = line[..arrow].Trim().Replace('\\', '/').Trim('/');
            var target = line[(arrow + 2)..].Trim();
            if (prefix.Length == 0) throw new MemoryApiException($"mapa, linha {number}: prefixo vazio.");

            if (target.Equals("global", StringComparison.OrdinalIgnoreCase))
            {
                map._rules.Add((prefix, ImportTarget.Global));
                continue;
            }

            if (target.Equals("ignorar", StringComparison.OrdinalIgnoreCase))
            {
                map._rules.Add((prefix, ImportTarget.Skip));
                continue;
            }

            string? section = null;
            var hash = target.IndexOf('#');
            if (hash >= 0)
            {
                section = target[(hash + 1)..].Trim().ToLowerInvariant();
                target = target[..hash].Trim();
                if (!AllowedSections.Contains(section))
                    throw new MemoryApiException($"mapa, linha {number}: a seção deve ser concepts, decisions, gotchas, procedures ou _rules.");
            }

            var parts = target.Split('/');
            var category = ScopeCategory.Projects;
            if (parts.Length == 3 && ScopeCategories.TryParse(parts[1], out category))
                parts = [parts[0], parts[2]];
            if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
                throw new MemoryApiException($"mapa, linha {number}: o destino deve ser 'global', 'ignorar', 'workspace/projeto' ou 'workspace/areas/nome'.");
            map._rules.Add((prefix, new ImportTarget(parts[0].Trim(), parts[1].Trim(), Section: section, Category: category)));
        }

        return map;
    }

    /// <summary>Destino do arquivo: a regra de prefixo mais longo, ou nulo se nenhuma serve.</summary>
    public ImportTarget? Resolve(string relativePath) => Match(relativePath)?.Target;

    /// <summary>Como <see cref="Resolve"/>, mas devolve também o prefixo que casou (o importador usa o resto do caminho para montar subpastas).</summary>
    public (ImportTarget Target, string Prefix)? Match(string relativePath)
    {
        (ImportTarget Target, string Prefix)? best = null;
        var bestLength = -1;
        foreach (var (prefix, target) in _rules)
        {
            var matches = relativePath.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                          || relativePath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
            if (matches && prefix.Length > bestLength) { best = (target, prefix); bestLength = prefix.Length; }
        }

        return best;
    }
}
