using System.Text.RegularExpressions;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Scopes;

namespace Memorarias.Infrastructure.Wiki.Scoping;

/// <summary>
/// Resolve o escopo a partir da pasta de trabalho. Sobe a árvore procurando o marcador mais próximo:
/// <c>.memorarias.toml</c> (<c>workspace</c> e <c>project</c> explícitos, e <c>kind</c> opcional: "projetos", o padrão, ou "areas"); sem ele, usa a raiz do repositório git como projeto
/// do workspace "default"; sem nada, cai em default/geral.
/// Antes de cair no git, vale o mapa de pastas (<c>scopes.map</c> em ~/.memorarias), se existir; o marcador mais próximo ainda ganha dele.
/// </summary>
public sealed partial class MarkerScopeResolver(string? mapFile = null) : IScopeResolver
{
    public const string MarkerFileName = ".memorarias.toml";
    public const string DefaultWorkspace = "default";
    public const string FallbackProject = "geral";
    private const int MaxLevels = 40;

    private readonly Lock _gate = new();
    private ScopeMap _map = ScopeMap.Empty;
    private DateTime _mapStamp = DateTime.MinValue;

    public Scope Resolve(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Path.IsPathRooted(workingDirectory))
            return Scope.ForProject(DefaultWorkspace, FallbackProject);

        string? gitRoot = null;
        var directory = new DirectoryInfo(workingDirectory);
        for (var level = 0; directory is not null && level < MaxLevels; level++, directory = directory.Parent)
        {
            var marker = Path.Combine(directory.FullName, MarkerFileName);
            if (File.Exists(marker) && TryReadMarker(marker, directory.Name, out var scope))
                return scope;

            if (gitRoot is null && (Directory.Exists(Path.Combine(directory.FullName, ".git")) || File.Exists(Path.Combine(directory.FullName, ".git"))))
                gitRoot = directory.Name;
        }

        if (CurrentMap().Match(workingDirectory) is { } mapped) return mapped;

        return gitRoot is not null && Slugify(gitRoot) is { Length: > 0 } project
            ? Scope.ForProject(DefaultWorkspace, project)
            : Scope.ForProject(DefaultWorkspace, FallbackProject);
    }

    /// <summary>Relê o mapa quando o arquivo muda; mapa ausente ou quebrado não derruba o hook (vale o que já estava carregado).</summary>
    private ScopeMap CurrentMap()
    {
        if (mapFile is null) return ScopeMap.Empty;
        lock (_gate)
        {
            try
            {
                var stamp = File.Exists(mapFile) ? File.GetLastWriteTimeUtc(mapFile) : DateTime.MinValue;
                if (stamp != _mapStamp)
                {
                    _map = ScopeMap.Load(mapFile);
                    _mapStamp = stamp;
                }
            }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
            {
                // mantém o mapa anterior
            }
            return _map;
        }
    }

    /// <summary>Lê só o que interessa do TOML (workspace e project como strings). Marcador inválido é ignorado, não derruba o hook.</summary>
    private static bool TryReadMarker(string file, string directoryName, out Scope scope)
    {
        scope = Scope.Global;
        string? workspace = null, project = null, kind = null;
        try
        {
            foreach (var raw in File.ReadLines(file).Take(200))
            {
                var match = KeyValue().Match(raw);
                if (!match.Success) continue;
                var value = match.Groups["value"].Value;
                switch (match.Groups["key"].Value)
                {
                    case "workspace": workspace = value; break;
                    case "project": project = value; break;
                    case "kind": kind = value; break;
                }
            }

            if (string.IsNullOrWhiteSpace(workspace)) return false;
            var category = ScopeCategories.TryParse(kind, out var parsed) ? parsed : ScopeCategory.Projects;
            scope = Scope.ForProject(workspace, string.IsNullOrWhiteSpace(project) ? Slugify(directoryName) : project, category);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string Slugify(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' ? c : '-').ToArray();
        var slug = new string(chars).Trim('-', '.');
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        return slug.Length > 64 ? slug[..64].TrimEnd('-', '.') : slug;
    }

    [GeneratedRegex("""^\s*(?<key>workspace|project|kind)\s*=\s*"(?<value>[^"\r\n]*)"\s*(#.*)?$""")]
    private static partial Regex KeyValue();
}
