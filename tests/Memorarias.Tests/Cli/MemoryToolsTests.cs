using System.Net;
using Memorarias.Cli.Mcp;
using Memorarias.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using ModelContextProtocol;

namespace Memorarias.Tests.Cli;

public sealed class MemoryToolsTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private readonly MemorariasPaths _paths;
    private readonly string _project;
    private WebApplication _app = null!;
    private MemoryTools _tools = null!;

    public MemoryToolsTests()
    {
        _paths = new MemorariasPaths(_dir.Combine("home"));
        _project = _dir.Combine("repos", "firc");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_project, ".memorarias.toml"), "workspace = \"forte\"\nproject = \"firc\"\n");
    }

    public async Task InitializeAsync()
    {
        _app = ServerHost.Build(_paths, configure: b => b.WebHost.UseTestServer());
        await _app.StartAsync();
        _tools = new MemoryTools(new HttpMemoryApi(_app.GetTestClient(), _paths, _project));
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _dir.Dispose();
    }

    [Fact]
    public async Task Escrever_buscar_ler_e_listar_pelo_agente()
    {
        var saved = await _tools.WritePage("decisions/sqlite.md", "Usar SQLite", "O índice é derivado da wiki.", ["arq"]);
        Assert.Contains("Salvo: decisions/sqlite.md (versão 1) em forte/projetos/firc", saved);

        var search = await _tools.Search("índice derivado");
        Assert.Contains("Projeto forte/projetos/firc: 1 resultado(s)", search);
        Assert.Contains("decisions/sqlite.md", search);

        var page = await _tools.ReadPage("decisions/sqlite.md");
        Assert.Contains("# Usar SQLite", page);
        Assert.Contains("O índice é derivado da wiki.", page);
        Assert.Contains("tags: arq", page);

        Assert.Contains("- decisions/sqlite.md: Usar SQLite", await _tools.ListPages("decisions/"));
    }

    [Fact]
    public async Task Reescrever_igual_avisa_que_nao_mudou()
    {
        await _tools.WritePage("a.md", "T", "corpo");
        Assert.Contains("Sem mudanças", await _tools.WritePage("a.md", "T", "corpo"));
    }

    [Fact]
    public async Task Pagina_inexistente_orienta_o_agente_em_vez_de_dar_erro()
    {
        Assert.Contains("Página não encontrada", await _tools.ReadPage("nao/existe.md"));
    }

    [Fact]
    public async Task Pagina_enorme_e_truncada_para_nao_estourar_o_contexto()
    {
        await _tools.WritePage("grande.md", "Grande", new string('x', MemoryTools.MaxPageChars + 5_000));

        var page = await _tools.ReadPage("grande.md");

        Assert.EndsWith("[truncado]", page);
        Assert.True(page.Length < MemoryTools.MaxPageChars + 300);
    }

    [Fact]
    public async Task Erros_do_servidor_viram_McpException_com_mensagem_util()
    {
        var forged = await Assert.ThrowsAsync<McpException>(() => _tools.WritePage("sessions/x.md", "T", "b"));
        Assert.Contains("sessions/", forged.Message);

        var global = await Assert.ThrowsAsync<McpException>(() => _tools.WritePage("decisions/x.md", "T", "b", global: true));
        Assert.Contains("profile/", global.Message);

        var traversal = await Assert.ThrowsAsync<McpException>(() => _tools.ReadPage("../../x.md"));
        Assert.NotEmpty(traversal.Message);
    }

    [Fact]
    public async Task Perfil_global_so_por_pedido_explicito_e_visivel_em_qualquer_busca()
    {
        await _tools.WritePage("profile/dotnet.md", "Prefiro C#", "sempre dotnet", global: true);

        var search = await _tools.Search("dotnet");

        Assert.Contains("Perfil global: 1 resultado(s)", search);
        Assert.Contains("profile/dotnet.md", search);
    }

    [Fact]
    public async Task Sem_servidor_a_mensagem_diz_como_resolver()
    {
        var offline = new MemoryTools(new HttpMemoryApi(new HttpClient(new Down()) { BaseAddress = new Uri("http://127.0.0.1:1") }, _paths, _project));

        var error = await Assert.ThrowsAsync<McpException>(() => offline.Search("x"));

        Assert.Contains("memorarias serve", error.Message);
    }

    [Fact]
    public async Task Sem_init_a_mensagem_diz_como_resolver()
    {
        var fresh = new MemorariasPaths(_dir.Combine("vazio"));
        var tools = new MemoryTools(new HttpMemoryApi(_app.GetTestClient(), fresh, _project));

        var error = await Assert.ThrowsAsync<McpException>(() => tools.Search("x"));

        Assert.Contains("memorarias init", error.Message);
    }

    [Fact]
    public async Task Token_errado_orienta_a_reiniciar()
    {
        Directory.CreateDirectory(_dir.Combine("outro"));
        var other = new MemorariasPaths(_dir.Combine("outro"));
        AuthToken.LoadOrCreate(other.AuthTokenFile); // token diferente do do servidor
        var tools = new MemoryTools(new HttpMemoryApi(_app.GetTestClient(), other, _project));

        var error = await Assert.ThrowsAsync<McpException>(() => tools.Search("x"));

        Assert.Contains("recusou o token", error.Message);
    }

    private sealed class Down : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("recusada");
    }
}
