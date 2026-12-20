using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Memorarias.Application.Abstractions;
using Memorarias.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Memorarias.Tests.Server;

public sealed class ImportEndpointTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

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

    [Fact]
    public async Task Sem_token_responde_401()
    {
        using var anonymous = _app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/import", new { path = "profile/a.md", title = "A", body = "x" })).StatusCode);
    }

    [Fact]
    public async Task Grava_no_projeto_informado_e_a_segunda_vez_nao_muda()
    {
        var request = new { workspace = "forte", project = "firc", path = "concepts/a.md", title = "A", body = "conteúdo", tags = new[] { "importado-claude" } };

        var first = await (await _client.PostAsJsonAsync("/api/import", request)).Content.ReadFromJsonAsync<JsonElement>();
        var second = await (await _client.PostAsJsonAsync("/api/import", request)).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("forte/projetos/firc", first.GetProperty("scope").GetString());
        Assert.True(first.GetProperty("changed").GetBoolean());
        Assert.False(second.GetProperty("changed").GetBoolean());
    }

    [Fact]
    public async Task Tipo_areas_grava_na_pasta_de_areas_e_tipo_invalido_e_recusado()
    {
        var area = await (await _client.PostAsJsonAsync("/api/import", new { workspace = "pessoal", project = "musica", kind = "areas", path = "concepts/a.md", title = "A", body = "x" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var invalid = await _client.PostAsJsonAsync("/api/import", new { workspace = "pessoal", project = "musica", kind = "nada", path = "concepts/a.md", title = "A", body = "x" });

        Assert.Equal("pessoal/areas/musica", area.GetProperty("scope").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Fim_da_importacao_gera_o_mapa_e_registra_no_log_e_arquivo_gerado_e_recusado()
    {
        await _client.PostAsJsonAsync("/api/import", new { workspace = "pessoal", project = "musica", kind = "areas", path = "concepts/a.md", title = "A", body = "texto" });

        var indexes = await _client.PostAsJsonAsync("/api/indexes", new { note = "importação de teste", scopes = new[] { new { workspace = "pessoal", project = "musica", kind = "areas" } } });
        var bad = await _client.PostAsJsonAsync("/api/indexes", new { scopes = new[] { new { workspace = "pessoal", project = "musica", kind = "nada" } } });
        var forged = await _client.PostAsJsonAsync("/api/import", new { workspace = "pessoal", project = "musica", kind = "areas", path = "_index.md", title = "x", body = "y" });

        Assert.Equal(HttpStatusCode.OK, indexes.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var wiki = _dir.Combine("home", "wiki", "pessoal", "areas", "musica");
        Assert.Contains("[A](concepts/a.md)", await File.ReadAllTextAsync(Path.Combine(wiki, "_index.md")));
        Assert.Contains("importação de teste", await File.ReadAllTextAsync(Path.Combine(wiki, "_log.md")));
    }

    [Fact]
    public async Task Sem_workspace_vai_para_o_perfil_global()
    {
        var response = await _client.PostAsJsonAsync("/api/import", new { path = "profile/perfil.md", title = "Perfil", body = "x" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(null, null, "concepts/a.md")]         // global só aceita profile/
    [InlineData("forte", "firc", "sessions/x.md")]    // histórico é do sistema
    [InlineData("_global", "profile", "profile/a.md")] // workspace reservado
    [InlineData("Forte Ltda", "firc", "concepts/a.md")] // slug inválido
    [InlineData("forte", null, "concepts/a.md")]       // projeto ausente
    public async Task Recusa_destinos_proibidos(string? workspace, string? project, string path)
    {
        var response = await _client.PostAsJsonAsync("/api/import", new { workspace, project, path, title = "A", body = "x" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
