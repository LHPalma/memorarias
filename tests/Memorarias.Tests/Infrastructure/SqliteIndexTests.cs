using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Sqlite;

namespace Memorarias.Tests.Infrastructure;

public class SqliteIndexTests : IDisposable
{
    private static readonly Scope Firc = Scope.ForProject("forte", "firc");
    private static readonly Scope Tcc = Scope.ForProject("fatec", "tcc");
    private readonly TempDirectory _dir = new();
    private readonly SqliteDatabase _db;
    private readonly SqliteMemoryIndex _index;

    public SqliteIndexTests()
    {
        _db = new SqliteDatabase(_dir.Combine("db", "memory.sqlite"));
        _index = new SqliteMemoryIndex(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _dir.Dispose();
    }

    private static Page Make(Scope scope, string path, string title, string body, int version = 1) => new()
    {
        Scope = scope,
        Path = PagePath.Parse(path),
        Title = title,
        Body = body,
        Version = version,
        UpdatedAt = new DateTimeOffset(2026, 12, 20, 12, 0, version, TimeSpan.Zero),
    };

    [Fact]
    public async Task Grava_e_le_uma_pagina()
    {
        await _index.UpsertAsync(Make(Firc, "a.md", "Titulo", "corpo"), default);

        var page = await _index.GetAsync(Firc, PagePath.Parse("a.md"), default);

        Assert.NotNull(page);
        Assert.Equal("Titulo", page.Title);
        Assert.Null(await _index.GetAsync(Tcc, PagePath.Parse("a.md"), default));
    }

    [Fact]
    public async Task Nova_versao_substitui_a_atual_e_guarda_historico()
    {
        var path = PagePath.Parse("a.md");
        await _index.UpsertAsync(Make(Firc, "a.md", "T", "primeiro", 1), default);
        await _index.UpsertAsync(Make(Firc, "a.md", "T", "segundo", 2), default);

        var current = await _index.GetAsync(Firc, path, default);
        var history = await _index.HistoryAsync(Firc, path, default);

        Assert.Equal("segundo", current!.Body);
        Assert.Equal([1, 2], history.Select(h => h.Version).ToArray());
    }

    [Fact]
    public async Task Busca_acha_so_o_conteudo_atual_e_ignora_acentos()
    {
        await _index.UpsertAsync(Make(Firc, "a.md", "Peticao", "resultado do processo", 1), default);
        await _index.UpsertAsync(Make(Firc, "a.md", "Peticao", "automação de petições", 2), default);

        Assert.Empty(await _index.SearchAsync(new SearchQuery("resultado", Firc), default));
        var hits = await _index.SearchAsync(new SearchQuery("automacao peticoes", Firc), default);

        Assert.Single(hits);
        Assert.Equal("a.md", hits[0].Path.Value);
    }

    [Fact]
    public async Task Busca_respeita_o_escopo()
    {
        await _index.UpsertAsync(Make(Firc, "a.md", "Arquitetura", "sqlite"), default);
        await _index.UpsertAsync(Make(Tcc, "b.md", "Arquitetura", "sqlite"), default);
        await _index.UpsertAsync(Make(Scope.Global, "profile/c.md", "Preferência", "sqlite"), default);

        var firc = await _index.SearchAsync(new SearchQuery("sqlite", Firc), default);
        var global = await _index.SearchAsync(new SearchQuery("sqlite", Scope.Global), default);

        Assert.Equal(["a.md"], firc.Select(h => h.Path.Value).ToArray());
        Assert.Equal(["profile/c.md"], global.Select(h => h.Path.Value).ToArray());
    }

    [Fact]
    public async Task Titulo_pesa_mais_que_corpo()
    {
        await _index.UpsertAsync(Make(Firc, "corpo.md", "Outra coisa", "fala de cache aqui"), default);
        await _index.UpsertAsync(Make(Firc, "titulo.md", "Cache", "texto qualquer"), default);

        var hits = await _index.SearchAsync(new SearchQuery("cache", Firc), default);

        Assert.Equal("titulo.md", hits[0].Path.Value);
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("a OR NOT (b")]
    [InlineData("*")]
    [InlineData("title:x NEAR/2 y")]
    [InlineData("")]
    public async Task Consulta_maliciosa_nao_quebra_nem_injeta_operadores(string text)
    {
        await _index.UpsertAsync(Make(Firc, "a.md", "T", "corpo"), default);
        var hits = await _index.SearchAsync(new SearchQuery(text, Firc), default);
        Assert.NotNull(hits);
    }

    [Fact]
    public async Task Reset_limpa_paginas_historico_e_busca()
    {
        await _index.UpsertAsync(Make(Firc, "a.md", "T", "corpo"), default);

        await _index.ResetAsync(default);

        Assert.Null(await _index.GetAsync(Firc, PagePath.Parse("a.md"), default));
        Assert.Empty(await _index.SearchAsync(new SearchQuery("corpo", Firc), default));
        Assert.Empty(await _index.HistoryAsync(Firc, PagePath.Parse("a.md"), default));
    }

    [Fact]
    public async Task Escritas_concorrentes_sao_todas_aplicadas()
    {
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            _index.UpsertAsync(Make(Firc, $"p{i}.md", $"Pagina {i}", "concorrente"), default)));

        var hits = await _index.SearchAsync(new SearchQuery("concorrente", Firc, 100), default);

        Assert.Equal(50, hits.Count);
    }

    [Fact]
    public void Banco_mais_novo_que_o_programa_e_recusado()
    {
        Directory.CreateDirectory(_dir.Combine("novo"));
        var path = _dir.Combine("novo", "x.sqlite");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 999;";
            command.ExecuteNonQuery();
        }

        Assert.ThrowsAny<Exception>(() => new SqliteDatabase(path));
    }
}
