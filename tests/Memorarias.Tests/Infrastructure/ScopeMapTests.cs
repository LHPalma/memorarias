using Memorarias.Infrastructure.Wiki.Scoping;

namespace Memorarias.Tests.Infrastructure;

public class ScopeMapTests
{
    private const string Text = """
        # pastas do Luiz
        C:\Users\luizp\Documents\GitHub\financarias => pessoal/projetos/financarias
        C:\Users\luizp\Documents\Trabalhando\financarias => pessoal/financarias
        C:\Users\luizp\Documents\GitHub\financarias-mobile => pessoal/projetos/financarias-mobile
        C:\Users\luizp\Documents\GitHub\financarias\docs => pessoal/areas/docs-financarias
        C:\Users\luizp\Documents\GitHub\IcrHub => forte/icrhub
        """;

    private static readonly ScopeMap Map = ScopeMap.Parse(Text);

    [Theory]
    [InlineData(@"C:\Users\luizp\Documents\GitHub\financarias", "pessoal/projetos/financarias")]
    [InlineData(@"C:\Users\luizp\Documents\GitHub\financarias\src\Api", "pessoal/projetos/financarias")]
    [InlineData(@"C:\Users\luizp\Documents\GitHub\financarias\.claude\worktrees\x", "pessoal/projetos/financarias")]
    [InlineData(@"c:\users\LUIZP\documents\github\FINANCARIAS", "pessoal/projetos/financarias")]
    [InlineData("C:/Users/luizp/Documents/Trabalhando/financarias", "pessoal/projetos/financarias")]
    [InlineData(@"C:\Users\luizp\Documents\GitHub\financarias-mobile\app", "pessoal/projetos/financarias-mobile")]
    [InlineData(@"C:\Users\luizp\Documents\GitHub\financarias\docs\srs", "pessoal/areas/docs-financarias")]
    [InlineData(@"C:\Users\luizp\Documents\GitHub\IcrHub", "forte/projetos/icrhub")]
    public void Acha_o_escopo_pela_pasta_mais_especifica_por_pedacos_inteiros(string cwd, string expected) =>
        Assert.Equal(expected, Map.Match(cwd)!.RelativeRoot);

    [Theory]
    [InlineData(@"C:\Users\luizp")]
    [InlineData(@"C:\Users\luizp\Documents\GitHub\financarias2")]
    [InlineData(@"C:\Users\luizp\Documents\GitHub")]
    [InlineData("")]
    [InlineData(null)]
    public void Pasta_fora_do_mapa_nao_casa(string? cwd) => Assert.Null(Map.Match(cwd));

    [Theory]
    [InlineData("sem seta")]
    [InlineData("C:\\x => so-um")]
    [InlineData("C:\\x => a/b/c/d")]
    [InlineData("C:\\x => ws/tipo-errado/proj")]
    [InlineData(" => ws/proj")]
    [InlineData("C:\\x => Ws Inválido/proj")]
    public void Linha_malformada_vira_erro_com_o_numero_da_linha(string line)
    {
        var error = Assert.Throws<FormatException>(() => ScopeMap.Parse("# ok\n" + line));
        Assert.Contains("linha 2", error.Message);
    }

    [Fact]
    public void Resolvedor_usa_o_mapa_depois_do_marcador_e_antes_do_git_e_recarrega_quando_o_arquivo_muda()
    {
        using var dir = new TempDirectory();
        var repo = dir.Combine("repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var mapFile = dir.Combine("scopes.map");
        var resolver = new MarkerScopeResolver(mapFile);

        Assert.Equal("default/projetos/repo", resolver.Resolve(repo).RelativeRoot); // sem arquivo: cai no git

        File.WriteAllText(mapFile, $"{repo} => pessoal/projetos/meu-repo");
        File.SetLastWriteTimeUtc(mapFile, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal("pessoal/projetos/meu-repo", resolver.Resolve(repo).RelativeRoot);

        File.WriteAllText(Path.Combine(repo, MarkerScopeResolver.MarkerFileName), "workspace = \"forte\"\nproject = \"marcado\"\n");
        Assert.Equal("forte/projetos/marcado", resolver.Resolve(repo).RelativeRoot); // o marcador mais próximo ganha

        File.WriteAllText(mapFile, "isto não é um mapa");
        File.SetLastWriteTimeUtc(mapFile, DateTime.UtcNow.AddMinutes(2));
        File.Delete(Path.Combine(repo, MarkerScopeResolver.MarkerFileName));
        Assert.Equal("pessoal/projetos/meu-repo", resolver.Resolve(repo).RelativeRoot); // mapa quebrado: fica o último bom
    }
}
