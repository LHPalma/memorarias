using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Memorarias.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Memorarias.Tests.Server;

public sealed class MemoryApiTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private readonly string _project;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public MemoryApiTests()
    {
        _project = _dir.Combine("repos", "firc");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_project, ".memorarias.toml"), "workspace = \"forte\"\nproject = \"firc\"\n");
    }

    public async Task InitializeAsync()
    {
        _app = ServerHost.Build(new MemorariasPaths(_dir.Combine("home")), configure: b => b.WebHost.UseTestServer());
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _app.Services.GetRequiredService<AuthToken>().Value);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _dir.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Call(string route, object body)
    {
        var response = await _client.PostAsJsonAsync(route, body);
        var json = response.Content.Headers.ContentLength is 0 ? default : await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, json);
    }

    [Fact]
    public async Task Sem_token_todas_as_rotas_respondem_401()
    {
        using var anonymous = _app.GetTestClient();
        foreach (var route in new[] { "/api/search", "/api/read", "/api/write", "/api/list" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(route, new { query = "x", path = "a.md" })).StatusCode);
    }

    [Fact]
    public async Task Escreve_no_projeto_do_cwd_le_busca_e_lista()
    {
        var write = await Call("/api/write", new { path = "decisions/ef.md", title = "Usar EF Core", body = "Migrations no CRM", tags = new[] { "arq" }, cwd = _project });
        Assert.Equal(HttpStatusCode.OK, write.Status);
        Assert.Equal("forte/projetos/firc", write.Body.GetProperty("scope").GetString());
        Assert.Equal(1, write.Body.GetProperty("version").GetInt32());

        var read = await Call("/api/read", new { path = "decisions/ef.md", cwd = _project });
        Assert.Equal("Usar EF Core", read.Body.GetProperty("title").GetString());

        var search = await Call("/api/search", new { query = "migrations", cwd = _project });
        Assert.Equal("decisions/ef.md", search.Body.GetProperty("project")[0].GetProperty("path").GetString());

        var list = await Call("/api/list", new { prefix = "decisions/", cwd = _project });
        Assert.Single(list.Body.GetProperty("pages").EnumerateArray());
    }

    [Fact]
    public async Task Projeto_vem_do_cwd_e_nao_vaza_para_outro_projeto()
    {
        await Call("/api/write", new { path = "a.md", title = "Segredo do FIRC", body = "conteudo", cwd = _project });
        var other = _dir.Combine("repos", "tcc");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, ".memorarias.toml"), "workspace = \"fatec\"\nproject = \"tcc\"\n");

        var search = await Call("/api/search", new { query = "segredo", cwd = other });
        var read = await Call("/api/read", new { path = "a.md", cwd = other });

        Assert.Empty(search.Body.GetProperty("project").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, read.Status);
    }

    [Fact]
    public async Task Escopo_global_so_aceita_profile_e_aparece_na_busca_de_qualquer_projeto()
    {
        var rejected = await Call("/api/write", new { path = "decisions/x.md", title = "T", body = "b", scope = "global" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.Status);

        var ok = await Call("/api/write", new { path = "profile/dotnet.md", title = "Prefiro C#", body = "sempre dotnet", scope = "global" });
        Assert.Equal(HttpStatusCode.OK, ok.Status);

        var search = await Call("/api/search", new { query = "dotnet", cwd = _project });
        Assert.Equal("profile/dotnet.md", search.Body.GetProperty("global")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task Agente_nao_pode_forjar_historico_de_sessoes()
    {
        var result = await Call("/api/write", new { path = "sessions/falsa.md", title = "T", body = "b", cwd = _project });
        Assert.Equal(HttpStatusCode.BadRequest, result.Status);
        Assert.False(File.Exists(_dir.Combine("home", "wiki", "forte", "projetos", "firc", "sessions", "falsa.md")));
    }

    [Theory]
    [InlineData("../../fora.md")]
    [InlineData("/etc/passwd.md")]
    [InlineData("a\\b.md")]
    [InlineData(".git/x.md")]
    public async Task Caminhos_perigosos_sao_400_em_leitura_e_escrita(string path)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Call("/api/write", new { path, title = "T", body = "b", cwd = _project })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Call("/api/read", new { path, cwd = _project })).Status);
    }

    [Fact]
    public async Task Escopo_invalido_e_consulta_vazia_sao_400()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Call("/api/read", new { path = "a.md", scope = "tudo" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Call("/api/search", new { query = "  " })).Status);
    }

    [Fact]
    public async Task Segredos_sao_removidos_na_escrita_pela_api()
    {
        await Call("/api/write", new { path = "a.md", title = "T", body = "chave sk-abcdefghijklmnopqrstuvwxyz123456", cwd = _project });
        var read = await Call("/api/read", new { path = "a.md", cwd = _project });
        Assert.DoesNotContain("abcdefghijklmnop", read.Body.GetProperty("body").GetString());
    }
}
