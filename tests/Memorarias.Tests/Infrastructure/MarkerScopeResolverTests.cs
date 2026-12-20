using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Wiki.Scoping;

namespace Memorarias.Tests.Infrastructure;

public class MarkerScopeResolverTests
{
    private readonly MarkerScopeResolver _resolver = new();

    [Fact]
    public void Marcador_define_workspace_e_projeto_mesmo_em_subpasta()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.Combine(".memorarias.toml"), "# comentário\nworkspace = \"Forte\"\nproject = \"FIRC\" # crm\n");
        Directory.CreateDirectory(dir.Combine("src", "api"));

        var scope = _resolver.Resolve(dir.Combine("src", "api"));

        Assert.Equal("forte/projetos/firc", scope.RelativeRoot);
    }

    [Fact]
    public void Marcador_mais_proximo_vence()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.Combine(".memorarias.toml"), "workspace = \"a\"\nproject = \"externo\"\n");
        Directory.CreateDirectory(dir.Combine("interno"));
        File.WriteAllText(dir.Combine("interno", ".memorarias.toml"), "workspace = \"a\"\nproject = \"interno\"\n");

        Assert.Equal("a/projetos/interno", _resolver.Resolve(dir.Combine("interno")).RelativeRoot);
    }

    [Fact]
    public void Sem_projeto_no_marcador_usa_o_nome_da_pasta()
    {
        using var dir = new TempDirectory();
        Directory.CreateDirectory(dir.Combine("Meu App"));
        File.WriteAllText(dir.Combine("Meu App", ".memorarias.toml"), "workspace = \"pessoal\"\n");

        Assert.Equal("pessoal/projetos/meu-app", _resolver.Resolve(dir.Combine("Meu App")).RelativeRoot);
    }

    [Fact]
    public void Sem_marcador_usa_a_raiz_do_git_como_projeto_do_workspace_default()
    {
        using var dir = new TempDirectory();
        Directory.CreateDirectory(dir.Combine("MeuRepo", ".git"));
        Directory.CreateDirectory(dir.Combine("MeuRepo", "src"));

        Assert.Equal("default/projetos/meurepo", _resolver.Resolve(dir.Combine("MeuRepo", "src")).RelativeRoot);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relativo/x")]
    public void Entrada_ausente_ou_relativa_cai_no_padrao(string? cwd) =>
        Assert.Equal("default/projetos/geral", _resolver.Resolve(cwd).RelativeRoot);

    [Fact]
    public void Marcador_invalido_e_ignorado_sem_derrubar()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.Combine(".memorarias.toml"), "workspace = \"../../etc\"\nproject = \"x\"\n");

        var scope = _resolver.Resolve(dir.Path);

        Assert.Equal(ScopeKind.Project, scope.Kind);
        Assert.DoesNotContain("..", scope.RelativeRoot);
    }

    [Theory]
    [InlineData("areas", "pessoal/areas/musica")]
    [InlineData("AREAS", "pessoal/areas/musica")]
    [InlineData("projetos", "pessoal/projetos/musica")]
    [InlineData("qualquer-coisa", "pessoal/projetos/musica")]
    public void Marcador_aceita_o_tipo_e_cai_em_projetos_quando_invalido(string kind, string expected)
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.Combine(".memorarias.toml"), $"workspace = \"pessoal\"\nproject = \"musica\"\nkind = \"{kind}\"\n");

        Assert.Equal(expected, _resolver.Resolve(dir.Path).RelativeRoot);
    }
}
