using Memorarias.Application.Abstractions;
using Memorarias.Application.Pages;
using Memorarias.Application.Search;
using Memorarias.Application.Search.Semantic;
using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Sqlite;

namespace Memorarias.Tests.Search;

public sealed class SemanticSearchTests : IDisposable
{
    private static readonly Scope Firc = Scope.ForProject("forte", "firc");
    private static readonly Scope Tcc = Scope.ForProject("fatec", "tcc");
    private readonly Harness _h = new();
    private readonly SqliteVectorIndex _vectors;
    private readonly ConceptEmbedder _embedder = new();

    public SemanticSearchTests() => _vectors = new SqliteVectorIndex(_h.Database);

    public void Dispose() => _h.Dispose();

    private SearchMemory Semantic(SemanticSettings? settings = null, IEmbedder? embedder = null) =>
        new(_h.Index, embedder ?? _embedder, _vectors, settings);

    private Task Write(Scope scope, string path, string title, string body) =>
        _h.WritePage.ExecuteAsync(new WritePageCommand(scope, path, title, body));

    private Task<SemanticSyncResult> Sync() => new SemanticIndexer(_embedder, _vectors).SyncAsync();

    [Fact]
    public async Task Pagina_que_nao_tem_a_palavra_da_consulta_so_e_achada_pelos_vetores()
    {
        await Write(Firc, "concepts/banco.md", "Banco de dados", "Usamos migrations para versionar o esquema.");
        await Sync();

        var textual = await new SearchMemory(_h.Index).ExecuteAsync("ORM", Firc);
        var hybrid = await Semantic().ExecuteAsync("ORM", Firc);

        Assert.Empty(textual.ProjectHits);
        var hit = Assert.Single(hybrid.ProjectHits);
        Assert.Equal("concepts/banco.md", hit.Path.Value);
        Assert.StartsWith("Usamos migrations", hit.Snippet);
        Assert.Null(hybrid.Notes);
    }

    [Fact]
    public async Task Quem_aparece_nas_duas_listas_fica_na_frente()
    {
        await Write(Firc, "concepts/so-vetor.md", "Esquema", "Migrations versionam o esquema.");
        await Write(Firc, "concepts/nas-duas.md", "ORM do projeto", "O ORM cuida das migrations.");
        await Sync();

        var result = await Semantic().ExecuteAsync("ORM", Firc);

        Assert.Equal(["concepts/nas-duas.md", "concepts/so-vetor.md"], result.ProjectHits.Select(h => h.Path.Value));
    }

    [Fact]
    public async Task O_piso_de_similaridade_corta_vizinhos_sem_relacao()
    {
        await Write(Firc, "concepts/banco.md", "Banco de dados", "Usamos migrations para versionar o esquema.");
        await Sync();

        var result = await Semantic().ExecuteAsync("receita bolo", Firc);

        Assert.Empty(result.ProjectHits);
    }

    [Fact]
    public async Task Piso_e_margem_zerados_deixam_passar_qualquer_vizinho()
    {
        await Write(Firc, "concepts/banco.md", "Banco de dados", "Usamos migrations para versionar o esquema.");
        await Sync();

        var result = await Semantic(new SemanticSettings(MinScore: 0, RelativeMargin: 1)).ExecuteAsync("receita bolo", Firc);

        Assert.Single(result.ProjectHits);
    }

    [Fact]
    public async Task Escopos_nao_se_misturam()
    {
        await Write(Tcc, "concepts/banco.md", "Banco", "Usamos migrations.");
        await Write(Firc, "concepts/outra.md", "Outra", "Receita de bolo.");
        await Sync();

        var result = await Semantic().ExecuteAsync("ORM", Firc);

        Assert.Empty(result.ProjectHits);
    }

    [Fact]
    public async Task Sem_modelo_a_busca_textual_continua_e_o_aviso_diz_o_que_fazer()
    {
        await Write(Firc, "concepts/orm.md", "ORM", "Usamos ORM.");
        var unavailable = new UnavailableEmbedder("modelo-x", "o modelo não está instalado. Rode `memorarias semantic download`.");

        var result = await Semantic(embedder: unavailable).ExecuteAsync("ORM", Firc);

        Assert.Single(result.ProjectHits);
        var note = Assert.Single(result.Notes!);
        Assert.Contains("semantic download", note);
    }

    [Fact]
    public async Task Desligada_nao_chama_o_modelo_nem_avisa()
    {
        await Write(Firc, "concepts/orm.md", "ORM", "Usamos ORM.");

        var result = await Semantic(embedder: new DisabledEmbedder()).ExecuteAsync("ORM", Firc);

        Assert.Single(result.ProjectHits);
        Assert.Null(result.Notes);
    }

    [Fact]
    public async Task Vetores_de_outra_dimensao_viram_aviso_e_nao_erro()
    {
        await Write(Firc, "concepts/orm.md", "ORM", "Usamos ORM.");
        await Sync();
        await _vectors.StoreAsync(_embedder.ModelId, (await _h.Index.GetAsync(Firc, Memorarias.Domain.Pages.PagePath.Parse("concepts/orm.md"), default))!.ContentHash, [[1f, 0f]], default);

        var result = await Semantic().ExecuteAsync("ORM", Firc);

        Assert.Single(result.ProjectHits);
        Assert.Contains(result.Notes!, note => note.Contains("dimensões"));
    }

    [Fact]
    public async Task Sincronizar_calcula_so_o_que_falta_e_recalcula_o_que_mudou()
    {
        await Write(Firc, "concepts/a.md", "A", "Usamos migrations.");
        await Write(Firc, "concepts/b.md", "B", "Receita de bolo.");

        var first = await Sync();
        var second = await Sync();
        await Write(Firc, "concepts/a.md", "A", "Agora com ORM e entity.");
        var third = await Sync();

        Assert.Equal(2, first.PagesEmbedded);
        Assert.Equal(0, second.PagesEmbedded);
        Assert.Equal(1, third.PagesEmbedded);
        Assert.Equal(2, third.Stats.PagesWithVectors);
    }

    [Fact]
    public async Task O_conteudo_antigo_sai_quando_nao_ha_mais_nada_a_calcular()
    {
        await Write(Firc, "concepts/a.md", "A", "Usamos migrations.");
        await Sync();
        var before = (await _vectors.StatsAsync(_embedder.ModelId, default)).Chunks;
        await Write(Firc, "concepts/a.md", "A", "Agora com ORM.");
        await Sync();

        var cleanup = await Sync();

        Assert.Equal(1, before);
        Assert.Equal(1, cleanup.Pruned);
        Assert.Equal(1, cleanup.Stats.Chunks);
    }

    [Fact]
    public async Task Reindex_nao_obriga_a_calcular_os_vetores_de_novo()
    {
        await Write(Firc, "concepts/a.md", "A", "Usamos migrations.");
        await Sync();
        var calls = _embedder.Calls;

        await _h.Reindex.ExecuteAsync();
        var again = await Sync();

        Assert.Equal(0, again.PagesEmbedded);
        Assert.Equal(calls, _embedder.Calls);
        Assert.Equal(1, again.Stats.PagesWithVectors);
    }

    [Fact]
    public async Task Indice_vazio_nao_apaga_vetores_no_meio_de_um_reindex()
    {
        await Write(Firc, "concepts/a.md", "A", "Usamos migrations.");
        await Sync();
        await _h.Index.ResetAsync(default);

        var pruned = await _vectors.PruneAsync(_embedder.ModelId, default);

        Assert.Equal(0, pruned);
        Assert.Equal(1, (await _vectors.StatsAsync(_embedder.ModelId, default)).Chunks);
    }

    [Fact]
    public async Task Desligada_a_sincronizacao_nao_faz_nada()
    {
        await Write(Firc, "concepts/a.md", "A", "Usamos migrations.");

        var result = await new SemanticIndexer(new DisabledEmbedder(), _vectors).SyncAsync();

        Assert.False(result.Enabled);
        Assert.Equal(0, result.PagesEmbedded);
    }

    [Fact]
    public async Task Paginas_longas_geram_varios_trechos_e_o_melhor_trecho_decide()
    {
        var filler = string.Join("\n\n", Enumerable.Range(0, 30).Select(i => $"Parágrafo {i} sobre assuntos variados e sem relação nenhuma com o resto."));
        await Write(Firc, "concepts/longa.md", "Página longa", filler + "\n\n" + string.Concat(Enumerable.Repeat("ORM migrations esquema. ", 40)));
        var sync = await Sync();

        var result = await Semantic().ExecuteAsync("ORM", Firc);

        Assert.True(sync.Chunks > 1);
        Assert.Single(result.ProjectHits);
    }

    [Fact]
    public void Produto_escalar_com_simd_bate_com_a_conta_simples()
    {
        var a = Enumerable.Range(0, 37).Select(i => (float)Math.Sin(i)).ToArray();
        var b = Enumerable.Range(0, 37).Select(i => (float)Math.Cos(i * 0.5)).ToArray();

        var expected = a.Zip(b, (x, y) => (double)x * y).Sum();

        Assert.Equal(expected, SqliteVectorIndex.Dot(a, b), 4);
    }
}
