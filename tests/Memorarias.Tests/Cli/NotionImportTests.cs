using Memorarias.Cli.Import;

namespace Memorarias.Tests.Cli;

public sealed class NotionImportTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_dir.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Tira_hash_usa_o_titulo_h1_ignora_csv_e_pastas_em_comum()
    {
        Write("Raiz/Sub/Cérebro 11111111111111111111111111111111/🎵 Música 22222222222222222222222222222222.md", "# 🎵 Música\n\nTexto da raiz");
        Write("Raiz/Sub/Cérebro 11111111111111111111111111111111/🎵 Música/Nirvana 33333333333333333333333333333333.md", "# Nirvana\n\nCategoria: Música\n\nResumo.");
        Write("Raiz/Sub/Cérebro 11111111111111111111111111111111/Tabela 44444444444444444444444444444444.csv", "a,b");

        var (files, _, skipped) = NotionExport.ReadDirectory(_dir.Path);

        Assert.Empty(skipped);
        Assert.Equal(2, files.Count);
        var nirvana = files.Single(f => f.Title == "Nirvana");
        Assert.Equal("🎵 Música/Nirvana.md", nirvana.RelativePath);
        Assert.StartsWith("Categoria: Música", nirvana.Body);
        Assert.DoesNotContain("# Nirvana", nirvana.Body);
    }

    [Fact]
    public void Slug_tira_acentos_e_emoji_e_nome_usa_a_pasta_pai()
    {
        var file = new ExportFile("🏰 História da Europa/Muralha de Adriano.md", "🏰 História da Europa-Muralha de Adriano", null, [], "corpo", null, "Muralha de Adriano");

        var plan = ImportPlanner.Plan([file], ImportMap.Parse("🏰 História da Europa => pessoal/conhecimento"), null, NotionExport.SourceLabel);

        var item = Assert.Single(plan.Items);
        Assert.Equal("concepts/historia-da-europa-muralha-de-adriano.md", item.Path);
        Assert.Equal("Muralha de Adriano", item.Title);
        Assert.Contains("> Fonte: export do Notion, `🏰 História da Europa/Muralha de Adriano.md`", item.Body);
    }

    [Theory]
    [InlineData("pessoal/conhecimento", "projeto")]
    [InlineData("global", "perfil")]
    public void Tag_de_tipo_segue_o_destino_e_a_de_origem_segue_a_fonte(string destino, string tipo)
    {
        var file = new ExportFile("Pasta/Nota.md", "Nota", null, [], "corpo");

        var notion = Assert.Single(ImportPlanner.Plan([file], ImportMap.Parse($"Pasta => {destino}"), null, NotionExport.SourceLabel).Items);
        var outra = Assert.Single(ImportPlanner.Plan([file], ImportMap.Parse($"Pasta => {destino}"), null, "docs de um repositório").Items);
        var claude = Assert.Single(ImportPlanner.Plan([file], ImportMap.Parse($"Pasta => {destino}"), null).Items);

        Assert.Equal(["importado-notion", tipo], notion.Tags);
        Assert.Equal(["importado", tipo], outra.Tags);
        Assert.Equal([ImportPlanner.ImportTag, tipo], claude.Tags);
    }

    [Fact]
    public void Mapa_aceita_secao_e_recusa_secao_desconhecida()
    {
        var map = ImportMap.Parse("a => w/p#decisions");
        var plan = ImportPlanner.Plan([new ExportFile("a/x.md", "x", null, [], "c", null, "X")], map, null);

        Assert.Equal("decisions/x.md", Assert.Single(plan.Items).Path);
        Assert.Contains("seção", Assert.Throws<Memorarias.Cli.MemoryApiException>(() => ImportMap.Parse("a => w/p#outra")).Message);
    }

    [Fact]
    public void Sem_titulo_h1_usa_o_nome_do_arquivo()
    {
        Write("A/Sem titulo 55555555555555555555555555555555.md", "só texto");

        var (files, _, _) = NotionExport.ReadDirectory(_dir.Path);

        Assert.Equal("Sem titulo", Assert.Single(files).Title);
    }

    private static ExportFile Nota(string pasta, string nome) => new($"Base/{pasta}/{nome}.md", nome, null, [], "corpo", null, nome);

    [Fact]
    public void Secao_grande_agrupa_pelas_pastas_de_origem_e_deixa_soltas_as_de_uma_pagina()
    {
        var musica = Enumerable.Range(1, 8).Select(i => Nota("🎵 Música", $"Banda {i}"));
        var jogos = Enumerable.Range(1, 5).Select(i => Nota("🎮 Jogos", $"Jogo {i}"));
        var unica = Nota("⚖️ Direito", "Processo");

        var plan = ImportPlanner.Plan([.. musica, .. jogos, unica], ImportMap.Parse("Base => pessoal/areas/conhecimento"), null, NotionExport.SourceLabel);

        Assert.Empty(plan.Conflicts);
        Assert.All(plan.Items.Where(i => i.Source.Contains("Música")), i => Assert.StartsWith("concepts/musica/banda-", i.Path));
        Assert.All(plan.Items.Where(i => i.Source.Contains("Jogos")), i => Assert.StartsWith("concepts/jogos/jogo-", i.Path));
        Assert.Equal("concepts/processo.md", plan.Items.Single(i => i.Source.Contains("Direito")).Path);
        Assert.All(plan.Items, i => Assert.Equal(Memorarias.Domain.Scopes.ScopeCategory.Areas, i.Category));
        Assert.Equal("areas", plan.Items[0].Kind);
        Assert.All(plan.Items, i => Assert.True(Memorarias.Domain.Pages.PagePath.TryParse(i.Path, out _, out _)));
    }

    [Fact]
    public void Secao_pequena_fica_solta_mesmo_com_pastas_na_origem()
    {
        var files = Enumerable.Range(1, ImportPlanner.GroupThreshold).Select(i => Nota("🎵 Música", $"Banda {i}")).ToList();

        var plan = ImportPlanner.Plan(files, ImportMap.Parse("Base => w/p"), null, NotionExport.SourceLabel);

        Assert.All(plan.Items, i => Assert.StartsWith("concepts/banda-", i.Path));
    }

    [Fact]
    public void Pagina_do_tema_entra_na_subpasta_dos_filhos()
    {
        var files = Enumerable.Range(1, ImportPlanner.GroupThreshold).Select(i => Nota("🎵 Música", $"Banda {i}")).ToList();
        files.Add(new ExportFile("Base/🎵 Música.md", "🎵 Música", null, [], "índice", null, "🎵 Música"));

        var plan = ImportPlanner.Plan(files, ImportMap.Parse("Base => w/p"), null, NotionExport.SourceLabel);

        Assert.Equal("concepts/musica/musica.md", plan.Items.Single(i => i.Source == "Base/🎵 Música.md").Path);
    }

    [Fact]
    public void Nome_repetido_em_pastas_pequenas_e_desempatado_pela_pasta_de_origem()
    {
        var plan = ImportPlanner.Plan([Nota("História SP", "Resumo"), Nota("História da Europa", "Resumo")], ImportMap.Parse("Base => pessoal/conhecimento"), null, NotionExport.SourceLabel);

        Assert.Empty(plan.Conflicts);
        Assert.Equal(["concepts/historia-sp-resumo.md", "concepts/historia-da-europa-resumo.md"], plan.Items.Select(i => i.Path));
    }

    [Fact]
    public void Plano_segue_a_ordem_do_export_mesmo_com_subpastas()
    {
        var files = Enumerable.Range(1, ImportPlanner.GroupThreshold + 1).Select(i => Nota("Grande", $"N{i:00}")).Append(Nota("Pequena", "Solta")).ToList();

        var plan = ImportPlanner.Plan(files, ImportMap.Parse("Base => w/p"), null, NotionExport.SourceLabel);

        Assert.Equal(files.Select(f => f.RelativePath), plan.Items.Select(i => i.Source));
    }

    [Theory]
    [InlineData("pessoal/areas/musica", "pessoal/areas/musica")]
    [InlineData("pessoal/projetos/app", "pessoal/projetos/app")]
    [InlineData("pessoal/app", "pessoal/projetos/app")]
    public void Mapa_aceita_o_tipo_no_destino(string destino, string esperado) =>
        Assert.Equal(esperado, ImportMap.Parse($"x => {destino}").Resolve("x/a.md")!.ToString());

    [Fact]
    public void Mapa_com_tres_partes_exige_o_tipo_no_meio() =>
        Assert.Throws<Memorarias.Cli.MemoryApiException>(() => ImportMap.Parse("x => a/b/c"));

    [Fact]
    public void Nome_da_subpasta_usa_so_o_que_vem_antes_do_travessao()
    {
        var files = Enumerable.Range(1, 7).Select(i => Nota("🎭 Filosofia — Cinismo, Sátira e Lugar de Fala", $"Tópico {i}"))
            .Concat(Enumerable.Range(1, 6).Select(i => Nota("🎮 Jogos", $"Jogo {i}"))).ToList();

        var plan = ImportPlanner.Plan(files, ImportMap.Parse("Base => pessoal/areas/conhecimento"), null, NotionExport.SourceLabel);

        Assert.Contains(plan.Items, i => i.Path.StartsWith("concepts/filosofia/topico-", StringComparison.Ordinal));
    }
}
