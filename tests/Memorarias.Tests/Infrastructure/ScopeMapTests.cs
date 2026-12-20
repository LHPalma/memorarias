using Memorarias.Infrastructure.Wiki.Scoping;

namespace Memorarias.Tests.Infrastructure;

public class ScopeMapTests
{
    private const string Text = """
        # pastas da Ana (exemplo fictício)
        C:\Users\ana\Documents\GitHub\loja => pessoal/projetos/loja
        C:\Users\ana\Documents\Projetos\loja => pessoal/loja
        C:\Users\ana\Documents\GitHub\loja-mobile => pessoal/projetos/loja-mobile
        C:\Users\ana\Documents\GitHub\loja\docs => pessoal/areas/docs-loja
        C:\Users\ana\Documents\GitHub\painel => forte/painel
        """;

    private static readonly ScopeMap Map = ScopeMap.Parse(Text);

    [Theory]
    [InlineData(@"C:\Users\ana\Documents\GitHub\loja", "pessoal/projetos/loja")]
    [InlineData(@"C:\Users\ana\Documents\GitHub\loja\src\Api", "pessoal/projetos/loja")]
    [InlineData(@"C:\Users\ana\Documents\GitHub\loja\.claude\worktrees\x", "pessoal/projetos/loja")]
    [InlineData(@"c:\users\ANA\documents\github\LOJA", "pessoal/projetos/loja")]
    [InlineData("C:/Users/ana/Documents/Projetos/loja", "pessoal/projetos/loja")]
    [InlineData(@"C:\Users\ana\Documents\GitHub\loja-mobile\app", "pessoal/projetos/loja-mobile")]
    [InlineData(@"C:\Users\ana\Documents\GitHub\loja\docs\srs", "pessoal/areas/docs-loja")]
    [InlineData(@"C:\Users\ana\Documents\GitHub\painel", "forte/projetos/painel")]
    public void Acha_o_escopo_pela_pasta_mais_especifica_por_pedacos_inteiros(string cwd, string expected) =>
        Assert.Equal(expected, Map.Match(cwd)!.RelativeRoot);

    [Theory]
    [InlineData(@"C:\Users\ana")]
    [InlineData(@"C:\Users\ana\Documents\GitHub\loja2")]
    [InlineData(@"C:\Users\ana\Documents\GitHub")]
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
