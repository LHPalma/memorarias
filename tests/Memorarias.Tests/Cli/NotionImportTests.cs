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
}
