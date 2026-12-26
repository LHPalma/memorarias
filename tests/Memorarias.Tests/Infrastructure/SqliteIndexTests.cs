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
    public async Task Sem_escopo_busca_em_todos_e_a_lista_de_escopos_conta_as_paginas()
    {
        var rugby = Scope.ForProject("pessoal", "rugby", ScopeCategory.Areas);
        await _index.UpsertAsync(Make(Firc, "a.md", "A", "sqlite"), default);
        await _index.UpsertAsync(Make(Firc, "b.md", "B", "outro"), default);
        await _index.UpsertAsync(Make(rugby, "c.md", "C", "sqlite"), default);
        await _index.UpsertAsync(Make(Scope.Global, "profile/d.md", "D", "sqlite"), default);

        var hits = await _index.SearchAsync(new SearchQuery("sqlite", Scope: null), default);
        var scopes = await _index.ListScopesAsync(default);

        Assert.Equal(new HashSet<Scope> { Firc, rugby, Scope.Global }, hits.Select(h => h.Scope).ToHashSet());
        Assert.Equal([new ScopeSummary(Scope.Global, 1), new ScopeSummary(Firc, 2), new ScopeSummary(rugby, 1)], scopes);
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

    [Fact]
    public async Task Mesmo_nome_em_tipos_diferentes_nao_se_mistura()
    {
        var projeto = Scope.ForProject("pessoal", "rugby");
        var area = Scope.ForProject("pessoal", "rugby", ScopeCategory.Areas);
        await _index.UpsertAsync(Make(projeto, "concepts/a.md", "Do projeto", "treino de velocidade"), default);
        await _index.UpsertAsync(Make(area, "concepts/a.md", "Da area", "treino de velocidade"), default);

        Assert.Equal("Do projeto", (await _index.GetAsync(projeto, PagePath.Parse("concepts/a.md"), default))!.Title);
        Assert.Equal("Da area", (await _index.GetAsync(area, PagePath.Parse("concepts/a.md"), default))!.Title);
        Assert.Equal(["Da area"], (await _index.SearchAsync(new SearchQuery("velocidade", area), default)).Select(h => h.Title));
        Assert.Single(await _index.ListAsync(projeto, "concepts/", 10, default));
    }

    [Fact]
    public async Task Migration_v4_preserva_paginas_historico_e_busca_de_um_banco_v3()
    {
        var path = _dir.Combine("antigo", "memory.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            raw.Open();
            for (var v = 0; v < 3; v++) Run(raw, Schema.Migrations[v]);
            Run(raw, "PRAGMA user_version = 3;");
            Run(raw, "INSERT INTO pages (id, workspace, project, path, title, body, tags, content_hash, version, updated_at) VALUES (7, 'forte', 'firc', 'concepts/a.md', 'Antiga', 'texto sobre reindexacao', 'x', 'h1', 2, '2026-12-20T12:00:00.0000000Z');");
            Run(raw, "INSERT INTO page_versions (page_id, version, title, body, content_hash, created_at) VALUES (7, 1, 'Antiga', 'v1', 'h0', '2026-12-19T12:00:00.0000000Z'), (7, 2, 'Antiga', 'v2', 'h1', '2026-12-20T12:00:00.0000000Z');");
            Run(raw, "INSERT INTO sessions (id, agent, workspace, project, started_at, last_activity_at) VALUES ('s1', 'ClaudeCode', 'forte', 'firc', '2026-12-20T12:00:00.0000000Z', '2026-12-20T12:00:00.0000000Z');");
        }

        using var db = new SqliteDatabase(path);
        var index = new SqliteMemoryIndex(db);

        var page = await index.GetAsync(Firc, PagePath.Parse("concepts/a.md"), default);
        Assert.Equal(("Antiga", 2), (page!.Title, page.Version));
        Assert.Equal(2, (await index.HistoryAsync(Firc, PagePath.Parse("concepts/a.md"), default)).Count);
        Assert.Single(await index.SearchAsync(new SearchQuery("reindexacao", Firc), default));

        // Os gatilhos do FTS foram recriados: uma edição nova tem que aparecer na busca e a velha sair.
        await index.UpsertAsync(Make(Firc, "concepts/a.md", "Antiga", "agora fala de checkpoint", version: 3), default);
        Assert.Single(await index.SearchAsync(new SearchQuery("checkpoint", Firc), default));
        Assert.Empty(await index.SearchAsync(new SearchQuery("reindexacao", Firc), default));

        using var read = db.OpenReader();
        using var command = read.CreateCommand();
        command.CommandText = "SELECT category FROM sessions WHERE id = 's1'";
        Assert.Equal("projetos", command.ExecuteScalar());
    }

    private static void Run(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
