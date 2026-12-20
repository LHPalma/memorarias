using Memorarias.Application.Indexing;
using Memorarias.Application.Pages;
using Memorarias.Application.Search;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Sqlite;
using Memorarias.Infrastructure.Wiki;
using LibGit2Sharp;
using Microsoft.Extensions.Time.Testing;

namespace Memorarias.Tests.Application;

public class UseCaseTests : IDisposable
{
    private static readonly Scope Firc = Scope.ForProject("forte", "firc");
    private readonly TempDirectory _dir = new();
    private readonly SqliteDatabase _db;
    private readonly MarkdownWikiStore _wiki;
    private readonly SqliteMemoryIndex _index;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 20, 16, 0, 0, TimeSpan.Zero));

    public UseCaseTests()
    {
        _wiki = new MarkdownWikiStore(new WikiOptions(_dir.Combine("wiki")));
        _db = new SqliteDatabase(_dir.Combine("db", "memory.sqlite"));
        _index = new SqliteMemoryIndex(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _dir.Dispose();
    }

    private WritePage Writer => new(_wiki, _index, _clock);

    [Fact]
    public async Task Escrever_cria_arquivo_indice_e_commit()
    {
        var result = await Writer.ExecuteAsync(new WritePageCommand(Firc, "decisions/sqlite.md", "Usar SQLite", "Índice derivado.", ["arq"]));

        Assert.Equal(1, result.Version);
        Assert.True(result.Changed);
        var onDisk = await File.ReadAllTextAsync(_dir.Combine("wiki", "forte", "projetos", "firc", "decisions", "sqlite.md"));
        Assert.Contains("version: 1", onDisk);
        Assert.Contains("Índice derivado.", onDisk);
        using var repo = new Repository(_dir.Combine("wiki"));
        Assert.Single(repo.Commits);
        Assert.NotNull(await _index.GetAsync(Firc, PagePath.Parse("decisions/sqlite.md"), default));
    }

    [Fact]
    public async Task Conteudo_identico_nao_gera_versao_nem_commit()
    {
        var command = new WritePageCommand(Firc, "a.md", "T", "corpo");
        await Writer.ExecuteAsync(command);

        _clock.Advance(TimeSpan.FromMinutes(5));
        var again = await Writer.ExecuteAsync(command);

        Assert.False(again.Changed);
        Assert.Equal(1, again.Version);
        using var repo = new Repository(_dir.Combine("wiki"));
        Assert.Single(repo.Commits);
    }

    [Fact]
    public async Task Mudar_conteudo_cria_nova_versao_com_supersession()
    {
        await Writer.ExecuteAsync(new WritePageCommand(Firc, "a.md", "T", "um"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = await Writer.ExecuteAsync(new WritePageCommand(Firc, "a.md", "T", "dois"));

        Assert.Equal(2, second.Version);
        var history = await _index.HistoryAsync(Firc, PagePath.Parse("a.md"), default);
        Assert.Equal([1, 2], history.Select(h => h.Version).ToArray());
        using var repo = new Repository(_dir.Combine("wiki"));
        Assert.Equal(2, repo.Commits.Count());
    }

    [Fact]
    public async Task Segredos_sao_removidos_antes_de_chegar_ao_disco()
    {
        await Writer.ExecuteAsync(new WritePageCommand(Firc, "a.md", "T", "usei sk-abcdefghijklmnopqrstuvwxyz123456 no teste"));

        var onDisk = await File.ReadAllTextAsync(_dir.Combine("wiki", "forte", "projetos", "firc", "a.md"));

        Assert.DoesNotContain("abcdefghijklmnop", onDisk);
        Assert.Contains("[REDACTED]", onDisk);
    }

    [Fact]
    public async Task Caminho_malicioso_e_recusado_sem_escrever_nada()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Writer.ExecuteAsync(new WritePageCommand(Firc, "../../fora.md", "T", "x")));
        Assert.False(File.Exists(_dir.Combine("fora.md")));
    }

    [Fact]
    public async Task Busca_separa_projeto_e_perfil_global()
    {
        await Writer.ExecuteAsync(new WritePageCommand(Firc, "decisions/ef.md", "Entity Framework", "Usar EF Core no CRM"));
        await Writer.ExecuteAsync(new WritePageCommand(Scope.Global, "profile/dotnet.md", "Preferência .NET", "Prefiro EF Core com migrations"));
        await Writer.ExecuteAsync(new WritePageCommand(Scope.ForProject("fatec", "tcc"), "x.md", "Outro", "EF Core no TCC"));

        var result = await new SearchMemory(_index).ExecuteAsync("EF Core", Firc);

        Assert.Equal(["decisions/ef.md"], result.ProjectHits.Select(h => h.Path.Value).ToArray());
        Assert.Equal(["profile/dotnet.md"], result.GlobalHits.Select(h => h.Path.Value).ToArray());
    }

    [Fact]
    public async Task Sem_projeto_busca_so_no_global()
    {
        await Writer.ExecuteAsync(new WritePageCommand(Scope.Global, "profile/a.md", "Preferência", "responder direto"));

        var result = await new SearchMemory(_index).ExecuteAsync("direto", project: null);

        Assert.Empty(result.ProjectHits);
        Assert.Single(result.GlobalHits);
    }

    [Fact]
    public async Task Reindex_reconstroi_o_indice_a_partir_da_wiki()
    {
        await Writer.ExecuteAsync(new WritePageCommand(Firc, "a.md", "Alfa", "conteudo importante"));
        await Writer.ExecuteAsync(new WritePageCommand(Scope.Global, "profile/b.md", "Beta", "preferencia pessoal"));
        await File.WriteAllTextAsync(_dir.Combine("wiki", "forte", "projetos", "firc", "editada.md"), "nota feita à mão no Obsidian");
        await _index.ResetAsync(default); // simula perder o SQLite

        var result = await new Reindex(_wiki, _index).ExecuteAsync();

        Assert.Equal(3, result.Pages);
        var search = new SearchMemory(_index);
        Assert.Single((await search.ExecuteAsync("importante", Firc)).ProjectHits);
        Assert.Single((await search.ExecuteAsync("preferencia", Firc)).GlobalHits);
        Assert.Single((await search.ExecuteAsync("Obsidian", Firc)).ProjectHits);
    }
}

public class ConsistenciaTests : IDisposable
{
    private static readonly Scope Firc = Scope.ForProject("forte", "firc");
    private readonly TempDirectory _dir = new();
    private readonly SqliteDatabase _db;
    private readonly MarkdownWikiStore _wiki;
    private readonly SqliteMemoryIndex _index;

    public ConsistenciaTests()
    {
        _wiki = new MarkdownWikiStore(new WikiOptions(_dir.Combine("wiki")));
        _db = new SqliteDatabase(_dir.Combine("db", "memory.sqlite"));
        _index = new SqliteMemoryIndex(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task Reescrever_o_mesmo_conteudo_depois_do_reindex_nao_cria_versao()
    {
        var writer = new WritePage(_wiki, _index, TimeProvider.System);
        var command = new WritePageCommand(Firc, "a.md", "T", "linha\r\ncom fim de linha\n\n");
        await writer.ExecuteAsync(command);
        await new Reindex(_wiki, _index).ExecuteAsync();

        var again = await writer.ExecuteAsync(command);

        Assert.False(again.Changed);
        Assert.Equal(1, again.Version);
    }
}

public class CaixaDoCaminhoTests : IDisposable
{
    private static readonly Scope Firc = Scope.ForProject("forte", "firc");
    private readonly TempDirectory _dir = new();
    private readonly SqliteDatabase _db;
    private readonly MarkdownWikiStore _wiki;
    private readonly SqliteMemoryIndex _index;

    public CaixaDoCaminhoTests()
    {
        _wiki = new MarkdownWikiStore(new WikiOptions(_dir.Combine("wiki")));
        _db = new SqliteDatabase(_dir.Combine("db", "memory.sqlite"));
        _index = new SqliteMemoryIndex(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task Mesma_pagina_com_caixa_diferente_vira_uma_so_versao_em_qualquer_sistema()
    {
        var writer = new WritePage(_wiki, _index, TimeProvider.System);
        await writer.ExecuteAsync(new WritePageCommand(Firc, "concepts/Cache.md", "Cache", "um"));

        var second = await writer.ExecuteAsync(new WritePageCommand(Firc, "concepts/cache.md", "Cache", "dois"));

        Assert.Equal(2, second.Version);
        Assert.Equal("concepts/Cache.md", second.Path.Value); // mantém a grafia original
        var files = Directory.EnumerateFiles(_dir.Combine("wiki", "forte", "projetos", "firc"), "*.md", SearchOption.AllDirectories).ToList();
        Assert.Single(files);
    }

    [Fact]
    public async Task Wiki_grava_gitattributes_para_fim_de_linha_estavel()
    {
        await Task.CompletedTask;
        Assert.Equal("*.md text eol=lf\n", await File.ReadAllTextAsync(_dir.Combine("wiki", ".gitattributes")));
    }
}
