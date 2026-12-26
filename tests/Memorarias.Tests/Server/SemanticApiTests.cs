using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Memorarias.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Memorarias.Tests.Server;

public sealed class SemanticApiTests : IAsyncLifetime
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
    public async Task Por_padrao_o_status_diz_que_esta_desligada()
    {
        var response = await _client.PostAsJsonAsync("/api/semantic/status", new { });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(response.IsSuccessStatusCode);
        Assert.False(body.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, body.GetProperty("chunks").GetInt32());
    }

    [Fact]
    public async Task Sincronizar_desligada_responde_sem_calcular_nada()
    {
        var response = await _client.PostAsJsonAsync("/api/semantic/sync", new { });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(response.IsSuccessStatusCode);
        Assert.False(body.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, body.GetProperty("pagesEmbedded").GetInt32());
    }

    [Fact]
    public async Task As_rotas_semanticas_exigem_token()
    {
        using var anonymous = _app.GetTestClient();

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/semantic/status", new { })).StatusCode);
    }

    [Fact]
    public async Task A_busca_da_api_traz_a_lista_de_avisos_vazia_quando_esta_tudo_certo()
    {
        var response = await _client.PostAsJsonAsync("/api/search", new { query = "qualquer coisa" });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(0, body.GetProperty("notes").GetArrayLength());
    }
}
