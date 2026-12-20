using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Memorarias.Application.Abstractions;
using Memorarias.Application.Sessions;
using Memorarias.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Memorarias.Tests.Server;

public sealed class ConsolidateEndpointTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private readonly string _project;
    private readonly FakeLlm _llm = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public ConsolidateEndpointTests()
    {
        _project = _dir.Combine("repos", "firc");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_project, ".memorarias.toml"), "workspace = \"forte\"\nproject = \"firc\"\n");
    }

    public async Task InitializeAsync()
    {
        _app = ServerHost.Build(new MemorariasPaths(_dir.Combine("home")), configure: b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton<ILlmClient>(_llm);
        });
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

    private async Task Session(string id)
    {
        var ingest = _app.Services.GetRequiredService<IngestHookEvent>();
        await ingest.ExecuteAsync(new HookEvent("SessionStart", "claude-code", id, _project, $"a{id}"));
        await ingest.ExecuteAsync(new HookEvent("UserPromptSubmit", "claude-code", id, _project, $"b{id}", Prompt: "usar sqlite como índice"));
        await ingest.ExecuteAsync(new HookEvent("SessionEnd", "claude-code", id, _project, $"c{id}"));
    }

    [Fact]
    public async Task Sem_token_responde_401()
    {
        using var anonymous = _app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/consolidate", new { })).StatusCode);
    }

    [Fact]
    public async Task Consolida_e_devolve_o_relatorio()
    {
        await Session("s1");
        _llm.Handler = _ => """{"pages":[{"path":"decisions/usar-sqlite.md","title":"Usar SQLite","body":"Decisão: SQLite como índice derivado."}]}""";

        var response = await _client.PostAsJsonAsync("/api/consolidate", new { dryRun = false, limit = 5 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("fake", json.GetProperty("provider").GetString());
        var scope = json.GetProperty("scopes")[0];
        Assert.Equal("forte/projetos/firc", scope.GetProperty("scope").GetString());
        Assert.Equal("criada", scope.GetProperty("pages")[0].GetProperty("action").GetString());
    }

    [Fact]
    public async Task Sem_llm_responde_503_com_a_instrucao()
    {
        await Session("s1");
        _llm.Handler = _ => throw new LlmUnavailableException("defina ANTHROPIC_API_KEY");

        var response = await _client.PostAsJsonAsync("/api/consolidate", new { });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("ANTHROPIC_API_KEY", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Consolidacao_nao_aparece_como_ferramenta_do_agente_mas_a_rota_nao_aceita_get()
    {
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _client.GetAsync("/api/consolidate")).StatusCode);
    }
}
