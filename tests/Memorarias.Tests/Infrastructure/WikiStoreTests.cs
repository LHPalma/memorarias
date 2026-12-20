using LibGit2Sharp;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Wiki;

namespace Memorarias.Tests.Infrastructure;

public class WikiStoreTests
{
    private static readonly Scope Project = Scope.ForProject("forte", "firc");

    [Fact]
    public async Task Escreve_e_le_na_estrutura_workspace_projeto()
    {
        using var dir = new TempDirectory();
        var store = new MarkdownWikiStore(new WikiOptions(dir.Path));

        await store.WriteAsync(Project, PagePath.Parse("concepts/a.md"), "conteudo", default);

        Assert.True(File.Exists(dir.Combine("forte", "firc", "concepts", "a.md")));
        Assert.Equal("conteudo", await store.ReadAsync(Project, PagePath.Parse("concepts/a.md"), default));
        Assert.Null(await store.ReadAsync(Project, PagePath.Parse("concepts/b.md"), default));
    }

    [Fact]
    public async Task Sobrescrever_nao_deixa_arquivo_temporario()
    {
        using var dir = new TempDirectory();
        var store = new MarkdownWikiStore(new WikiOptions(dir.Path));
        var path = PagePath.Parse("a.md");

        await store.WriteAsync(Project, path, "v1", default);
        await store.WriteAsync(Project, path, "v2", default);

        Assert.Equal("v2", await store.ReadAsync(Project, path, default));
        Assert.Empty(Directory.EnumerateFiles(dir.Path, ".tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Enumera_todos_os_escopos_e_ignora_o_resto()
    {
        using var dir = new TempDirectory();
        var store = new MarkdownWikiStore(new WikiOptions(dir.Path));
        await store.WriteAsync(Project, PagePath.Parse("a.md"), "1", default);
        await store.WriteAsync(Scope.Global, PagePath.Parse("profile/b.md"), "2", default);
        Directory.CreateDirectory(dir.Combine("lixo com espaco", "x"));
        File.WriteAllText(dir.Combine("lixo com espaco", "x", "c.md"), "3");

        var files = new List<WikiFile>();
        await foreach (var file in store.EnumerateAsync(default)) files.Add(file);

        Assert.Equal(["_global/profile/profile/b.md", "forte/firc/a.md"],
            files.Select(f => $"{f.Scope}/{f.Path}").Order().ToArray());
    }

    [Fact]
    public async Task Checkpoint_cria_commit_e_e_idempotente_sem_mudancas()
    {
        using var dir = new TempDirectory();
        var store = new MarkdownWikiStore(new WikiOptions(dir.Path));
        await store.WriteAsync(Project, PagePath.Parse("a.md"), "1", default);

        var first = await store.CheckpointAsync("add a", default);
        var second = await store.CheckpointAsync("nada", default);

        Assert.NotNull(first);
        Assert.Null(second);
        using var repo = new Repository(dir.Path);
        Assert.Single(repo.Commits);
        Assert.Equal("add a", repo.Commits.First().MessageShort);
        Assert.DoesNotContain(repo.Head.Tip.Tree, e => e.Name.StartsWith(".tmp-"));
    }

    [Fact]
    public async Task Recusa_escrever_atraves_de_link_simbolico()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        using var outside = new TempDirectory();
        var store = new MarkdownWikiStore(new WikiOptions(dir.Path));
        Directory.CreateDirectory(dir.Combine("forte"));
        Directory.CreateSymbolicLink(dir.Combine("forte", "firc"), outside.Path);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.WriteAsync(Project, PagePath.Parse("a.md"), "x", default));
        Assert.Empty(Directory.EnumerateFiles(outside.Path));
    }
}
