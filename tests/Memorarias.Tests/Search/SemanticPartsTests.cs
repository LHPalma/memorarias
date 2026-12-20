using Memorarias.Application.Abstractions;
using Memorarias.Application.Search.Semantic;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Server;

namespace Memorarias.Tests.Search;

public class PageChunkerTests
{
    [Fact]
    public void Pagina_curta_vira_um_trecho_com_o_titulo()
    {
        var chunks = PageChunker.Chunk("Banco", "Usamos migrations.");

        Assert.Equal(["Banco\n\nUsamos migrations."], chunks);
    }

    [Fact]
    public void Pagina_sem_corpo_vira_so_o_titulo()
    {
        Assert.Equal(["Vazia"], PageChunker.Chunk("Vazia", ""));
    }

    [Fact]
    public void Trechos_respeitam_o_limite_e_todos_levam_o_titulo()
    {
        var body = string.Join("\n\n", Enumerable.Range(0, 40).Select(i => $"Parágrafo {i} com um texto de tamanho razoável para encher o trecho."));

        var chunks = PageChunker.Chunk("Título", body, maxChars: 400, maxChunks: 50);

        Assert.True(chunks.Count > 3);
        Assert.All(chunks, chunk =>
        {
            Assert.True(chunk.Length <= 400, $"trecho de {chunk.Length} caracteres");
            Assert.StartsWith("Título\n\n", chunk);
        });
    }

    [Fact]
    public void Paragrafo_gigante_e_cortado_em_espaco_e_nada_se_perde()
    {
        var words = Enumerable.Range(0, 500).Select(i => $"palavra{i}").ToArray();

        var chunks = PageChunker.Chunk("T", string.Join(' ', words), maxChars: 300, maxChunks: 100);

        var recovered = chunks.SelectMany(c => c["T\n\n".Length..].Split(' ')).ToArray();
        Assert.Equal(words, recovered);
    }

    [Fact]
    public void Paginas_enormes_ficam_limitadas_ao_maximo_de_trechos()
    {
        var body = string.Join("\n\n", Enumerable.Range(0, 400).Select(i => $"Parágrafo número {i} com texto de enchimento suficiente."));

        Assert.Equal(5, PageChunker.Chunk("T", body, maxChars: 300, maxChunks: 5).Count);
    }
}

public class RankFusionTests
{
    private static readonly Scope Scope1 = Scope.ForProject("forte", "firc");

    private static SearchHit Text(string path) => new(Scope1, PagePath.Parse(path), path, "...", 1);

    private static VectorHit Vector(string path, double score = 0.9) => new(PagePath.Parse(path), path, score);

    [Fact]
    public void Quem_esta_nas_duas_listas_vence_quem_esta_em_uma_so()
    {
        var fused = RankFusion.Fuse([Text("a.md"), Text("b.md")], [Vector("c.md"), Vector("b.md")]);

        Assert.Equal(["b.md", "a.md", "c.md"], fused.Select(f => f.Path.Value));
        Assert.NotNull(fused[0].Text);
        Assert.NotNull(fused[0].Vector);
    }

    [Fact]
    public void Em_empate_vale_a_ordem_da_busca_textual()
    {
        var fused = RankFusion.Fuse([Text("a.md")], [Vector("b.md")]);

        Assert.Equal(["a.md", "b.md"], fused.Select(f => f.Path.Value));
    }

    [Fact]
    public void A_caixa_do_caminho_nao_duplica_o_resultado()
    {
        var fused = RankFusion.Fuse([Text("Concepts/A.md")], [Vector("concepts/a.md")]);

        Assert.Single(fused);
    }

    [Fact]
    public void Listas_vazias_dao_resultado_vazio()
    {
        Assert.Empty(RankFusion.Fuse([], []));
    }
}

public class SemanticConfigTests
{
    private static SemanticConfig Read(Dictionary<string, string> env) =>
        SemanticConfig.Read(name => env.GetValueOrDefault(name), "/home/x/.memorarias");

    [Fact]
    public void Por_padrao_esta_desligada_e_usa_a_pasta_de_modelos_dentro_dos_dados()
    {
        var config = Read([]);

        Assert.False(config.Enabled);
        Assert.Equal(Path.Combine("/home/x/.memorarias", "models", "multilingual-e5-small"), config.ModelDirectory);
        Assert.Equal(SemanticSettings.Default, config.Settings);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("ON")]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("sim")]
    public void Valores_que_ligam(string value) => Assert.True(Read(new() { ["MEMORARIAS_SEMANTIC"] = value }).Enabled);

    [Theory]
    [InlineData("off")]
    [InlineData("0")]
    [InlineData("talvez")]
    [InlineData("")]
    public void Qualquer_outro_valor_deixa_desligada(string value) => Assert.False(Read(new() { ["MEMORARIAS_SEMANTIC"] = value }).Enabled);

    [Fact]
    public void Pasta_do_modelo_e_piso_podem_ser_trocados()
    {
        var config = Read(new() { ["MEMORARIAS_EMBED_MODEL_DIR"] = "/modelos/e5", ["MEMORARIAS_SEMANTIC_MIN"] = "0.85" });

        Assert.Equal("/modelos/e5", config.ModelDirectory);
        Assert.Equal(0.85, config.Settings.MinScore);
    }

    [Fact]
    public void A_margem_tambem_pode_ser_trocada()
    {
        Assert.Equal(0.1, Read(new() { ["MEMORARIAS_SEMANTIC_MARGIN"] = "0.1" }).Settings.RelativeMargin);
        Assert.Equal(SemanticSettings.Default.RelativeMargin, Read(new() { ["MEMORARIAS_SEMANTIC_MARGIN"] = "2" }).Settings.RelativeMargin);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("-0.1")]
    public void Piso_invalido_e_ignorado(string value) =>
        Assert.Equal(SemanticSettings.Default.MinScore, Read(new() { ["MEMORARIAS_SEMANTIC_MIN"] = value }).Settings.MinScore);
}

public class SemanticSettingsTests
{
    private static VectorHit Hit(double score) => new(PagePath.Parse($"p{score}.md"), "t", score);

    private static VectorRanking Ranking(int count, double mean, double deviation, params double[] scores) =>
        new([.. scores.Select(Hit)], count, mean, deviation);

    [Fact]
    public void Nota_minima_e_distancia_do_melhor_valem_juntas()
    {
        var settings = new SemanticSettings(MinScore: 0.82, RelativeMargin: 0.04);

        var kept = settings.Filter(Ranking(5, 0.80, 0.02, 0.90, 0.87, 0.85, 0.83));

        Assert.Equal([0.90, 0.87], kept.Select(h => h.Score)); // 0.85 e 0.83 estão a mais de 0.04 do melhor
    }

    [Fact]
    public void Se_o_melhor_nao_passa_do_piso_nada_entra()
    {
        Assert.Empty(new SemanticSettings(MinScore: 0.82).Filter(Ranking(5, 0.7, 0.05, 0.81, 0.80)));
    }

    [Fact]
    public void Em_escopos_grandes_a_nota_precisa_destoar_da_media()
    {
        var settings = new SemanticSettings(MinScore: 0.80, RelativeMargin: 0.10, MinZScore: 2.0, MinPagesForZScore: 30);

        // média 0.80, desvio 0.02: 0.86 está 3 desvios acima; 0.82 está 1 desvio acima
        var kept = settings.Filter(Ranking(100, 0.80, 0.02, 0.86, 0.82));

        Assert.Equal([0.86], kept.Select(h => h.Score));
    }

    [Fact]
    public void Em_escopos_pequenos_a_estatistica_nao_e_usada()
    {
        var settings = new SemanticSettings(MinScore: 0.80, RelativeMargin: 0.10, MinZScore: 2.0, MinPagesForZScore: 30);

        var kept = settings.Filter(Ranking(10, 0.80, 0.02, 0.86, 0.82));

        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void Sem_variacao_nenhuma_nota_destoa()
    {
        Assert.Equal(0, SemanticSettings.ZScore(0.9, Ranking(50, 0.9, 0, 0.9)));
    }

    [Fact]
    public void Lista_vazia_continua_vazia()
    {
        Assert.Empty(SemanticSettings.Default.Filter(VectorRanking.Empty));
    }
}
