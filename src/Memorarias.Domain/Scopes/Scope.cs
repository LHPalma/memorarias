using System.Text.RegularExpressions;

namespace Memorarias.Domain.Scopes;

public enum ScopeKind
{
    /// <summary>Preferências e jeito de trabalhar, válidos em qualquer projeto.</summary>
    Global,

    /// <summary>Conhecimento de um projeto dentro de um workspace.</summary>
    Project,
}

/// <summary>Tipo de um escopo de projeto: o que tem repositório (<c>projetos</c>) ou o que é uma área de interesse (<c>areas</c>).</summary>
public enum ScopeCategory
{
    /// <summary>Tem repositório; os hooks resolvem o escopo pela pasta de trabalho.</summary>
    Projects,

    /// <summary>Assunto sem repositório: estudo, hobby, conhecimento.</summary>
    Areas,
}

public static class ScopeCategories
{
    public const string ProjectsDirectory = "projetos";
    public const string AreasDirectory = "areas";

    public static string DirectoryName(this ScopeCategory category) =>
        category == ScopeCategory.Areas ? AreasDirectory : ProjectsDirectory;

    public static bool TryParse(string? text, out ScopeCategory category)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case ProjectsDirectory: category = ScopeCategory.Projects; return true;
            case AreasDirectory: category = ScopeCategory.Areas; return true;
            default: category = ScopeCategory.Projects; return false;
        }
    }
}

/// <summary>
/// Onde uma página mora: no perfil global ou em workspace/tipo/projeto (<c>pessoal/projetos/financarias</c>).
/// Vira o prefixo de diretório da wiki, então só aceita slugs seguros.
/// </summary>
public sealed partial record Scope
{
    public const string GlobalWorkspace = "_global";
    public const string GlobalProject = "profile";

    public ScopeKind Kind { get; }
    public string Workspace { get; }

    /// <summary>Tipo do projeto. No perfil global não existe pasta de tipo, e o valor não é usado.</summary>
    public ScopeCategory Category { get; }

    public string Project { get; }

    private Scope(ScopeKind kind, string workspace, ScopeCategory category, string project)
    {
        Kind = kind;
        Workspace = workspace;
        Category = category;
        Project = project;
    }

    public static Scope Global { get; } = new(ScopeKind.Global, GlobalWorkspace, ScopeCategory.Projects, GlobalProject);

    public static Scope ForProject(string workspace, string project, ScopeCategory category = ScopeCategory.Projects)
    {
        var w = Slug.Normalize(workspace);
        var p = Slug.Normalize(project);
        if (w == GlobalWorkspace)
            throw new ArgumentException($"'{GlobalWorkspace}' é reservado para o perfil global.", nameof(workspace));
        return new Scope(ScopeKind.Project, w, category, p);
    }

    /// <summary>Reconstrói um escopo a partir dos diretórios <c>workspace/tipo/projeto</c>; o perfil global é <c>_global/profile</c>.</summary>
    public static Scope FromDirectories(string workspace, ScopeCategory category, string project) =>
        workspace == GlobalWorkspace && project == GlobalProject ? Global : ForProject(workspace, project, category);

    public string RelativeRoot => Kind == ScopeKind.Global
        ? $"{Workspace}/{Project}"
        : $"{Workspace}/{Category.DirectoryName()}/{Project}";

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
