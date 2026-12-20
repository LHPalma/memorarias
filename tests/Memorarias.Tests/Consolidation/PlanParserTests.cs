using Memorarias.Application.Consolidation;

namespace Memorarias.Tests.Consolidation;

public class PlanParserTests
{
    private const string Body = "Corpo com conteúdo suficiente.";

    [Fact]
    public void Aceita_json_dentro_de_cerca_de_codigo_e_com_texto_em_volta()
    {
        var raw = "Aqui está:\n```json\n{\"pages\":[{\"path\":\"decisions/a.md\",\"title\":\"A\",\"body\":\"" + Body + "\"}]}\n```\nPronto.";

        var plan = ConsolidationPlanParser.Parse(raw);

        var page = Assert.Single(plan.Accepted);
        Assert.Equal(PlannedScope.Project, page.Scope);
        Assert.Equal("decisions/a.md", page.Path.Value);
    }

    [Theory]
    [InlineData("sem json nenhum")]
    [InlineData("{\"pages\": 3}")]
    [InlineData("{\"outra\": []}")]
    [InlineData("{ quebrado ")]
    public void Resposta_fora_do_formato_levanta_erro_de_formato(string raw) =>
        Assert.Throws<ConsolidationFormatException>(() => ConsolidationPlanParser.Parse(raw));

    [Fact]
    public void Rejeita_titulo_vazio_conteudo_curto_e_grande_e_caminho_repetido()
    {
        var big = new string('x', ConsolidationPlanParser.MaxBodyLength + 1);
        var raw = $$"""
            {"pages":[
              {"path":"decisions/a.md","title":"","body":"{{Body}}"},
              {"path":"decisions/b.md","title":"B","body":"curto"},
              {"path":"decisions/c.md","title":"C","body":"{{big}}"},
              {"path":"decisions/d.md","title":"D","body":"{{Body}}"},
              {"path":"decisions/D.md","title":"D","body":"{{Body}}"},
              {"path":"decisions/d.md","title":"D2","body":"{{Body}}"},
              42
            ]}
            """;

        var plan = ConsolidationPlanParser.Parse(raw);

        Assert.Equal(["decisions/d.md"], plan.Accepted.Select(p => p.Path.Value));
        Assert.Equal(6, plan.Rejected.Count);
    }

    [Fact]
    public void Limita_paginas_por_rodada()
    {
        var items = string.Join(',', Enumerable.Range(0, 12).Select(i => $"{{\"path\":\"concepts/c{i}.md\",\"title\":\"T\",\"body\":\"{Body}\"}}"));

        var plan = ConsolidationPlanParser.Parse($"{{\"pages\":[{items}]}}");

        Assert.Equal(ConsolidationPlanParser.MaxProjectPages, plan.Accepted.Count);
        Assert.Equal(4, plan.Rejected.Count);
    }

    [Fact]
    public void Rodape_e_removido_e_recolocado_sem_duplicar()
    {
        var withFooter = "Texto\n\n> Fontes: sessions/a.md, sessions/b.md";

        var clean = SourceFooter.Strip(withFooter, out var sources);

        Assert.Equal("Texto", clean);
        Assert.Equal(["a", "b"], sources);
        Assert.Equal("Texto\n\n> Fontes: sessions/a.md, sessions/b.md, sessions/c.md",
            SourceFooter.Append(withFooter, sources, [Memorarias.Domain.Sessions.SessionId.Parse("c")]));
    }

    [Fact]
    public void Rodape_guarda_so_as_fontes_mais_recentes()
    {
        var ids = Enumerable.Range(0, 30).Select(i => Memorarias.Domain.Sessions.SessionId.Parse($"s{i}")).ToList();

        var body = SourceFooter.Append("Texto", [], ids);
        SourceFooter.Strip(body, out var kept);

        Assert.Equal(SourceFooter.MaxSources, kept.Count);
        Assert.Equal("s29", kept[^1]);
    }

    [Theory]
    [InlineData("gotcha/Minha_Armadilha.md", "gotchas/minha-armadilha.md")]
    [InlineData("Decisões/Usar SQLite", "decisions/usar-sqlite.md")]
    [InlineData("./procedures/passo-a-passo", "procedures/passo-a-passo.md")]
    [InlineData("project/concepts/Indice--Derivado.md", "concepts/indice-derivado.md")]
    [InlineData("conceito\\vocabulario.md", "concepts/vocabulario.md")]
    [InlineData("decisions/Nome Com Espaco.md", "decisions/nome-com-espaco.md")]
    [InlineData("decisions/.oculto.md", "decisions/oculto.md")]
    public void Conserta_erros_de_forma_evidentes_e_registra_o_reparo(string given, string expected)
    {
        var raw = $$"""{"pages":[{"path":"{{given.Replace("\\", "\\\\")}}","title":"T","body":"{{Body}}"}]}""";

        var plan = ConsolidationPlanParser.Parse(raw);

        Assert.Equal(expected, Assert.Single(plan.Accepted).Path.Value);
        Assert.Empty(plan.Rejected);
        Assert.Single(plan.Repairs!);
    }

    [Theory]
    [InlineData("notes/x.md")]
    [InlineData("decisions/a/b.md")]
    [InlineData("decisions/.md")]
    [InlineData("sessions/x.md")]
    [InlineData("x.md")]
    public void Nao_inventa_secao_nem_estrutura_e_deixa_o_item_para_a_segunda_tentativa(string given)
    {
        var plan = ConsolidationPlanParser.Parse($$"""{"pages":[{"path":"{{given}}","title":"T","body":"{{Body}}"}]}""");

        Assert.Empty(plan.Accepted);
        var rejected = Assert.Single(plan.Rejected);
        Assert.True(rejected.Fixable);
        Assert.Single(plan.FixableItems!);
    }

    [Fact]
    public void Conserta_o_caminho_global_mas_nao_troca_de_escopo()
    {
        var raw = $$"""
            {"pages":[
              {"scope":"global","path":"Perfil/Meu Jeito.md","title":"T","body":"{{Body}}"},
              {"scope":"global","path":"decisions/x.md","title":"T","body":"{{Body}}"}
            ]}
            """;

        var plan = ConsolidationPlanParser.Parse(raw);

        Assert.Equal("profile/meu-jeito.md", Assert.Single(plan.Accepted).Path.Value);
        Assert.Single(plan.Rejected);
    }

    [Fact]
    public void Limite_de_paginas_e_item_que_nao_e_objeto_nao_vao_para_a_segunda_tentativa()
    {
        var items = string.Join(',', Enumerable.Range(0, 9).Select(i => $"{{\"path\":\"concepts/c{i}.md\",\"title\":\"T\",\"body\":\"{Body}\"}}"));

        var plan = ConsolidationPlanParser.Parse($"{{\"pages\":[{items},42]}}");

        Assert.All(plan.Rejected, r => Assert.False(r.Fixable));
        Assert.Empty(plan.FixableItems!);
    }
}
