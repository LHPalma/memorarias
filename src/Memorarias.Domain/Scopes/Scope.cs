using System.Text.RegularExpressions;

namespace Memorarias.Domain.Scopes;

public enum ScopeKind
{
    /// <summary>Preferências e jeito de trabalhar, válidos em qualquer projeto.</summary>
    Global,

    /// <summary>Conhecimento de um projeto dentro de um workspace.</summary>
    Project,
}

/// <summary>
/// Onde uma página mora: no perfil global ou em workspace/projeto.
/// Vira o prefixo de diretório da wiki, então só aceita slugs seguros.
/// </summary>
public sealed partial record Scope
{
    public const string GlobalWorkspace = "_global";
    public const string GlobalProject = "profile";

    public ScopeKind Kind { get; }
    public string Workspace { get; }
    public string Project { get; }

    private Scope(ScopeKind kind, string workspace, string project)
    {
        Kind = kind;
        Workspace = workspace;
        Project = project;
    }

    public static Scope Global { get; } = new(ScopeKind.Global, GlobalWorkspace, GlobalProject);

    public static Scope ForProject(string workspace, string project)
    {
        var w = Slug.Normalize(workspace);
        var p = Slug.Normalize(project);
        if (w == GlobalWorkspace)
            throw new ArgumentException($"'{GlobalWorkspace}' é reservado para o perfil global.", nameof(workspace));
        return new Scope(ScopeKind.Project, w, p);
    }

    /// <summary>Reconstrói um escopo a partir do prefixo de diretório (workspace/projeto).</summary>
    public static Scope FromDirectories(string workspace, string project) =>
        workspace == GlobalWorkspace && project == GlobalProject ? Global : ForProject(workspace, project);

    public string RelativeRoot => $"{Workspace}/{Project}";

    public override string ToString() => RelativeRoot;

    [GeneratedRegex("^[a-z0-9_][a-z0-9._-]{0,63}$")]
    private static partial Regex SlugPattern();

    private static class Slug
    {
        public static string Normalize(string value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            var slug = value.Trim().ToLowerInvariant();
            if (!SlugPattern().IsMatch(slug) || slug.EndsWith('.'))
                throw new ArgumentException(
                    $"'{value}' não é um slug válido (use a-z, 0-9, '.', '_' e '-', até 64 caracteres).", nameof(value));
            return slug;
        }
    }
}
