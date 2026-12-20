using LibGit2Sharp;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Wiki;

namespace Memorarias.Tests.Infrastructure;

public class LayoutMigrationTests
{
    private static void Page(TempDirectory dir, params string[] parts)
    {
        var file = dir.Combine(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "conteudo");
    }

    private static readonly IReadOnlyDictionary<string, ScopeCategory> NoMap = new Dictionary<string, ScopeCategory>();

    [Fact]
    public void Planeja_pelo_mapa_ignora_o_que_ja_esta_no_layout_novo_e_pastas_sem_paginas()
    {
        using var dir = new TempDirectory();
        Page(dir, "forte", "firc", "concepts", "a.md");
        Page(dir, "pessoal", "musica", "b.md");
        Page(dir, "pessoal", "projetos", "app", "c.md"); // já migrado
        Page(dir, "_global", "profile", "profile", "d.md");
        Directory.CreateDirectory(dir.Combine("pessoal", "vazia"));

        var plan = LayoutMigration.Plan(dir.Path, LayoutMigration.ParseMap("# áreas\npessoal/musica => areas\n"));

        Assert.Empty(plan.Problems);
        Assert.Equal(["forte/firc -> forte/projetos/firc", "pessoal/musica -> pessoal/areas/musica"], plan.Moves.Select(m => $"{m.From} -> {m.To}"));
    }

    [Fact]
    public void Problemas_impedem_a_migracao_inteira()
    {
        using var dir = new TempDirectory();
        Page(dir, "forte", "firc", "a.md");
        Page(dir, "forte", "projetos", "firc", "b.md");   // destino já existe
        Page(dir, "forte", "pasta com espaco", "c.md");   // nome inválido

        var plan = LayoutMigration.Plan(dir.Path, LayoutMigration.ParseMap("forte/naoexiste => areas"));

        Assert.Equal(3, plan.Problems.Count);
        Assert.Empty(plan.Moves);
        Assert.Throws<InvalidOperationException>(() => LayoutMigration.Apply(dir.Path, plan));
        Assert.True(File.Exists(dir.Combine("forte", "firc", "a.md")));
    }

    [Theory]
    [InlineData("sem seta")]
    [InlineData("a => qualquer")]
    [InlineData("so-um-nivel => areas")]
    public void Mapa_invalido_diz_a_linha(string text) =>
        Assert.Contains("linha 1", Assert.Throws<ArgumentException>(() => LayoutMigration.ParseMap(text)).Message);

    [Fact]
    public async Task Aplicar_move_as_pastas_e_a_wiki_enxerga_os_escopos_novos_com_renomeacoes_no_git()
    {
        using var dir = new TempDirectory();
        var store = new MarkdownWikiStore(new WikiOptions(dir.Path));
        Page(dir, "forte", "firc", "concepts", "a.md");
        Page(dir, "pessoal", "musica", "b.md");
        await store.CheckpointAsync("antes", default);
        Assert.Equal(2, store.LegacyDirectories().Count);

        var plan = LayoutMigration.Plan(dir.Path, LayoutMigration.ParseMap("pessoal/musica => areas"));
        LayoutMigration.Apply(dir.Path, plan);
        await store.CheckpointAsync("depois", default);

        Assert.Empty(store.LegacyDirectories());
        var files = new List<WikiFile>();
        await foreach (var file in store.EnumerateAsync(default)) files.Add(file);
        Assert.Equal(["forte/projetos/firc/concepts/a.md", "pessoal/areas/musica/b.md"], files.Select(f => $"{f.Scope}/{f.Path}").Order());

        using var repo = new Repository(dir.Path);
        var changes = repo.Diff.Compare<TreeChanges>(repo.Head.Commits.Skip(1).First().Tree, repo.Head.Tip.Tree, new CompareOptions { Similarity = SimilarityOptions.Renames });
        Assert.Equal(2, changes.Renamed.Count());
        Assert.Empty(changes.Added);
        Assert.Empty(changes.Deleted);
    }

    [Fact]
    public void Rodar_de_novo_com_o_mesmo_mapa_nao_e_problema_e_nao_tem_o_que_mover()
    {
        using var dir = new TempDirectory();
        Page(dir, "pessoal", "musica", "b.md");
        var map = LayoutMigration.ParseMap("pessoal/musica => areas");
        LayoutMigration.Apply(dir.Path, LayoutMigration.Plan(dir.Path, map));

        var again = LayoutMigration.Plan(dir.Path, map);

        Assert.Empty(again.Problems);
        Assert.Empty(again.Moves);
    }
}
