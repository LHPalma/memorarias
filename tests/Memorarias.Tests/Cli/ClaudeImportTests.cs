using System.IO.Compression;
using Memorarias.Cli;
using Memorarias.Cli.Import;

namespace Memorarias.Tests.Cli;

public sealed class ClaudeImportTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private static ExportFile File(string path, string? description = "Descrição curta", string body = "- fato", params string[] aliases) =>
        new(path, System.IO.Path.GetFileNameWithoutExtension(path), description, aliases, body);

    [Fact]
    public void Le_frontmatter_aspas_aliases_e_descarta_lixo_de_escrita()
    {
        var file = ClaudeExport.Parse("areas/x.md", "---\r\nname: \"x\"\r\ndescription: \"Um \\\"teste\\\" — com detalhe\"\r\naliases: [A, 'B c']\r\n---\r\n\r\n- linha 1\r\nFINAL WRITE\r\n- linha 2\r\n");

        Assert.Equal("x", file.Name);
        Assert.Equal("Um \"teste\" — com detalhe", file.Description);
        Assert.Equal(["A", "B c"], file.Aliases);
        Assert.Equal("- linha 1\n- linha 2", file.Body);
    }

    [Fact]
    public void Memoria_do_claude_code_feedback_vai_para_regras()
    {
        var file = ClaudeExport.Parse("projects/P/feedback_x.md", "---\nname: x\ndescription: d\nmetadata:\n  node_type: memory\n  type: feedback\n---\n- regra");
        var other = ClaudeExport.Parse("projects/P/project_y.md", "---\nname: y\nmetadata:\n  type: project\n---\n- estado");

        var plan = ImportPlanner.Plan([file, other], ImportMap.Parse("projects/P => w/p"), null);

        Assert.Equal("feedback", file.Type);
        Assert.Contains("w/projetos/p/_rules/feedback_x.md", plan.Items.Select(i => i.Destination));
        Assert.Contains("w/projetos/p/concepts/project_y.md", plan.Items.Select(i => i.Destination));
    }

    [Fact]
    public void Arquivo_sem_frontmatter_vira_corpo_inteiro()
    {
        var file = ClaudeExport.Parse("topics/y.md", "- só texto\n");

        Assert.Null(file.Description);
        Assert.Equal("- só texto", file.Body);
    }

    [Fact]
    public void Mapa_usa_o_prefixo_mais_longo_e_ignora_comentarios()
    {
        var map = ImportMap.Parse("""
            # comentário
            projects/FIRC CRM => forte/firc
            projects/FIRC CRM/areas => forte/outro
            topics => global
            areas/dup.md => ignorar
            """);

        Assert.Equal("forte/projetos/firc", map.Resolve("projects/FIRC CRM/overview.md")!.ToString());
        Assert.Equal("forte/projetos/outro", map.Resolve("projects/FIRC CRM/areas/a.md")!.ToString());
        Assert.True(map.Resolve("topics/x.md")!.IsGlobal);
        Assert.True(map.Resolve("areas/dup.md")!.Ignore);
        Assert.Null(map.Resolve("projects/FIRC CRM2/a.md")); // prefixo só vale em fronteira de pasta
        Assert.Null(map.Resolve("areas/outra.md"));
    }

    [Theory]
    [InlineData("sem seta")]
    [InlineData("a => so-um-nivel")]
    [InlineData("a => x/y/z")]
    public void Mapa_invalido_diz_a_linha(string text) =>
        Assert.Contains("linha 1", Assert.Throws<MemoryApiException>(() => ImportMap.Parse(text)).Message);

    [Fact]
    public void Plano_separa_global_projeto_secoes_e_titulos()
    {
        var map = ImportMap.Parse("profile.md => global\npreferences.md => global\ntopics => global\nprojects/P => w/p\nareas/a.md => w/p");
        var plan = ImportPlanner.Plan(
            [
                File("profile.md"),
                File("preferences.md"),
                File("topics/music.md"),
                File("areas/a.md", "Área de exemplo — resto da descrição"),
                File("projects/P/overview.md"),
                File("projects/P/ways-of-working.md"),
                File("projects/P/decisions-and-learnings.md"),
            ],
            map, "2026-12-20");

        Assert.Empty(plan.Unmapped);
        Assert.Empty(plan.Conflicts);
        var paths = plan.Items.Select(i => i.Destination).ToArray();
        Assert.Contains("global/profile/perfil.md", paths);
        Assert.Contains("global/profile/preferencias.md", paths);
        Assert.Contains("global/profile/music.md", paths);
        Assert.Contains("w/projetos/p/concepts/a.md", paths);
        Assert.Contains("w/projetos/p/concepts/overview.md", paths);
        Assert.Contains("w/projetos/p/_rules/ways-of-working.md", paths);
        Assert.Contains("w/projetos/p/decisions/decisions-and-learnings.md", paths);

        var area = plan.Items.Single(i => i.Source == "areas/a.md");
        Assert.Equal("Área de exemplo", area.Title);
        Assert.Contains("_Área de exemplo — resto da descrição_", area.Body);
        Assert.EndsWith("> Fonte: export de memórias do Claude (2026-12-20), `areas/a.md`", area.Body);
        Assert.Contains(ImportPlanner.ImportTag, area.Tags);
    }

    [Fact]
    public void Arquivo_sem_regra_fica_sem_destino_e_colisao_e_apontada()
    {
        var map = ImportMap.Parse("areas => w/p\nprojects/X/areas => w/p");
        var plan = ImportPlanner.Plan([File("areas/t.md"), File("projects/X/areas/t.md"), File("topics/z.md")], map, null);

        Assert.Equal(["topics/z.md"], plan.Unmapped);
        Assert.Single(plan.Conflicts);
        Assert.Single(plan.Items);
    }

    [Fact]
    public void Caminhos_planejados_sao_aceitos_pela_wiki()
    {
        var plan = ImportPlanner.Plan([File("projects/P/notion-conventions.md"), File("topics/a-b_c.md")], ImportMap.Parse("projects/P => w/p\ntopics => global"), null);

        foreach (var item in plan.Items)
            Assert.True(Memorarias.Domain.Pages.PagePath.TryParse(item.Path, out _, out var error), error);
    }

    [Fact]
    public void Titulo_longo_e_cortado_em_palavra()
    {
        var title = ImportPlanner.TitleOf(File("areas/l.md", string.Join(' ', Enumerable.Repeat("palavra", 30))));

        Assert.True(title.Length <= 92);
        Assert.EndsWith("…", title);
    }

    [Fact]
    public void Le_zip_com_pasta_do_export_e_data_no_nome()
    {
        var zip = _dir.Combine("e.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            Add(archive, "claude-memory-2026-12-20/profile.md", "---\ndescription: p\n---\n- x");
            Add(archive, "claude-memory-2026-12-20/topics/a.md", "- y");
        }

        var (files, date, skipped) = ClaudeExport.Read(zip);

        Assert.Equal("2026-12-20", date);
        Assert.Equal(["profile.md", "topics/a.md"], files.Select(f => f.RelativePath));
        Assert.Empty(skipped);
    }

    [Fact]
    public void Zip_com_caminho_fora_da_pasta_e_recusado()
    {
        var zip = _dir.Combine("mau.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) Add(archive, "../fora.md", "- x");

        Assert.Contains("fora da pasta", Assert.Throws<MemoryApiException>(() => ClaudeExport.Read(zip)).Message);
    }

    private static void Add(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(content);
    }
}
