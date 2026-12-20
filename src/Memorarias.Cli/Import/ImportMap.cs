namespace Memorarias.Cli.Import;

/// <summary>Para onde um grupo de arquivos do export vai: perfil global ou workspace/projeto.</summary>
public sealed record ImportTarget(string? Workspace, string? Project, bool Ignore = false, string? Section = null)
{
    public bool IsGlobal => Workspace is null && !Ignore;
    public static ImportTarget Global { get; } = new(null, null);
    public static ImportTarget Skip { get; } = new(null, null, Ignore: true);
    public override string ToString() => Ignore ? "ignorar" : IsGlobal ? "global" : $"{Workspace}/{Project}" + (Section is null ? "" : $"#{Section}");
}

/// <summary>
/// Mapa do import: linhas <c>prefixo =&gt; destino</c>. O prefixo é um caminho do export (arquivo ou pasta, ex.:
/// <c>areas/firc-crm.md</c>, <c>projects/FIRC CRM</c>, <c>topics</c>); o destino é <c>global</c> ou <c>workspace/projeto</c> (com <c>#seção</c> opcional, ex.: <c>forte/firc#decisions</c>).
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
            if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
                throw new MemoryApiException($"mapa, linha {number}: o destino deve ser 'global', 'ignorar' ou 'workspace/projeto'.");
            map._rules.Add((prefix, new ImportTarget(parts[0].Trim(), parts[1].Trim(), Section: section)));
        }

        return map;
    }

    /// <summary>Destino do arquivo: a regra de prefixo mais longo, ou nulo se nenhuma serve.</summary>
    public ImportTarget? Resolve(string relativePath)
    {
        ImportTarget? best = null;
        var bestLength = -1;
        foreach (var (prefix, target) in _rules)
        {
            var matches = relativePath.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                          || relativePath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
            if (matches && prefix.Length > bestLength) { best = target; bestLength = prefix.Length; }
        }

        return best;
    }
}
