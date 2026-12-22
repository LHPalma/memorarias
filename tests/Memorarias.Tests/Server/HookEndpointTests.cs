using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Memorarias.Application.Abstractions;

namespace Memorarias.Tests.Server;

public sealed class HookEndpointTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private readonly string _project;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _token = null!;

    public HookEndpointTests()
    {
        _project = _dir.Combine("repos", "firc");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_project, ".memorarias.toml"), "workspace = \"forte\"\nproject = \"firc\"\n");
    }

    public async Task InitializeAsync()
    {
        var paths = new MemorariasPaths(_dir.Combine("home"));
        _app = ServerHost.Build(paths, configure: b => b.WebHost.UseTestServer());
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _token = _app.Services.GetRequiredService<AuthToken>().Value;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _dir.Dispose();
    }

    private HttpRequestMessage Post(string url, string json, string? token = "default")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        token = token == "default" ? _token : token;
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private string Payload(string session, string? prompt = null, string? tool = null, object? input = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session_id"] = session,
            ["cwd"] = _project,
            ["prompt"] = prompt,
            ["tool_name"] = tool,
            ["tool_input"] = input,
        });

    private async Task<JsonElement> Send(string eventName, string payload)
    {
        var response = await _client.SendAsync(Post($"/hook?event={eventName}&agent=claude-code", payload));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    [Fact]
    public async Task Resposta_final_e_comando_powershell_chegam_a_pagina_sem_segredos()
    {
        await Send("UserPromptSubmit", Payload("s1", prompt: "rode os testes"));
        await Send("PostToolUse", Payload("s1", tool: "PowerShell", input: new { command = "dotnet test" }));
        await Send("Stop", JsonSerializer.Serialize(new
        {
            session_id = "s1",
            cwd = _project,
            last_assistant_message = "Tudo passou.\n\n## Resumo\nchave sk-abcdefghijklmnopqrstuvwxyz123456",
        }));
        await Send("SessionEnd", Payload("s1"));

        var index = _app.Services.GetRequiredService<IMemoryIndex>();
        var page = await index.GetAsync(Scope.ForProject("forte", "firc"), PagePath.Parse("sessions/s1.md"), default);
        Assert.Contains("`dotnet test`", page!.Body);
        Assert.Contains("- Tudo passou. ## Resumo", page.Body);
        Assert.DoesNotContain("abcdefghijklmnop", page.Body);
        var next = await Send("SessionStart", Payload("s2"));
        Assert.Contains("Última resposta do agente (pode estar incompleta ou errada): Tudo passou.", next.GetProperty("additionalContext").GetString());
    }

    [Fact]
    public async Task Healthz_e_publico()
    {
        var response = await _client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("errado")]
    [InlineData("")]
    public async Task Sem_token_valido_a_resposta_e_401_e_nada_e_gravado(string? token)
    {
        var response = await _client.SendAsync(Post("/hook?event=SessionStart&agent=claude-code", Payload("s1"), token));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var store = _app.Services.GetRequiredService<ISessionStore>();
        Assert.Null(await store.GetSessionAsync(Memorarias.Domain.Sessions.SessionId.Parse("s1"), default));
    }

    [Fact]
    public async Task Fluxo_completo_de_uma_sessao_pelo_http()
    {
        await Send("SessionStart", Payload("s1"));
        await Send("UserPromptSubmit", Payload("s1", prompt: "criar o endpoint"));
        await Send("PostToolUse", Payload("s1", tool: "Edit", input: new { file_path = Path.Combine(_project, "src", "Hook.cs") }));
        await Send("PostToolUse", Payload("s1", tool: "Read", input: new { file_path = "segredo.txt" }));
        var end = await Send("SessionEnd", Payload("s1"));

        Assert.Equal("stored", end.GetProperty("outcome").GetString());
        var index = _app.Services.GetRequiredService<IMemoryIndex>();
        var page = await index.GetAsync(Scope.ForProject("forte", "firc"), PagePath.Parse("sessions/s1.md"), default);
        Assert.NotNull(page);
        Assert.Contains("criar o endpoint", page.Body);
        Assert.Contains("`src/Hook.cs`", page.Body); // caminho relativo ao projeto
        Assert.DoesNotContain("segredo.txt", page.Body);
    }

    [Fact]
    public async Task Session_start_devolve_o_handoff_da_sessao_anterior()
    {
        await Send("SessionStart", Payload("s1"));
        await Send("UserPromptSubmit", Payload("s1", prompt: "migrar para sqlite"));
        await Send("SessionEnd", Payload("s1"));

        var next = await Send("SessionStart", Payload("s2"));

        Assert.Contains("migrar para sqlite", next.GetProperty("additionalContext").GetString());
    }

    [Fact]
    public async Task Reenvio_identico_e_duplicado()
    {
        await Send("SessionStart", Payload("s1"));
        var payload = Payload("s1", prompt: "olá");

        var first = await Send("UserPromptSubmit", payload);
        var second = await Send("UserPromptSubmit", payload);

        Assert.Equal("stored", first.GetProperty("outcome").GetString());
        Assert.Equal("duplicate", second.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Evento_pode_vir_no_proprio_payload()
    {
        var json = JsonSerializer.Serialize(new { hook_event_name = "SessionStart", session_id = "s1", cwd = _project });
        var response = await _client.SendAsync(Post("/hook?agent=claude-code", json));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("não é json")]
    [InlineData("[1,2]")]
    [InlineData("{\"cwd\":\"/x\"}")]
    [InlineData("{\"session_id\":\"../etc\",\"cwd\":\"/x\"}")]
    public async Task Entrada_invalida_e_400(string body)
    {
        var response = await _client.SendAsync(Post("/hook?event=SessionStart&agent=claude-code", body));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Corpo_acima_do_limite_e_413()
    {
        var huge = "{\"session_id\":\"s1\",\"prompt\":\"" + new string('x', (int)HookEndpoints.MaxBodyBytes + 10) + "\"}";
        var response = await _client.SendAsync(Post("/hook?event=UserPromptSubmit&agent=claude-code", huge));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Lote_processa_cada_item_e_isola_os_erros()
    {
        var batch = JsonSerializer.Serialize(new object[]
        {
            new { @event = "SessionStart", agent = "claude-code", key = "a", payload = new { session_id = "s1", cwd = _project } },
            new { @event = "UserPromptSubmit", agent = "claude-code", key = "b", payload = new { session_id = "s1", cwd = _project, prompt = "oi" } },
            new { @event = "UserPromptSubmit", agent = "claude-code", key = "c", payload = new { session_id = "../ruim" } },
            new { @event = "UserPromptSubmit", agent = "claude-code", key = "b", payload = new { session_id = "s1", cwd = _project, prompt = "oi" } },
        });

        var response = await _client.SendAsync(Post("/hook/batch", batch));
        var items = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Select(i => i.GetProperty("outcome").GetString()!).ToArray();

        Assert.Equal(["stored", "stored", "rejected", "duplicate"], items);
    }

    [Fact]
    public async Task Lote_grande_demais_e_recusado()
    {
        var many = JsonSerializer.Serialize(Enumerable.Range(0, HookEndpoints.MaxBatchItems + 1).Select(i => new { payload = new { session_id = "s" } }));
        var response = await _client.SendAsync(Post("/hook/batch", many));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

public class AuthTokenTests
{
    [Fact]
    public void Cria_uma_vez_e_reutiliza()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("sub", "auth-token");

        var first = AuthToken.LoadOrCreate(path);
        var second = AuthToken.LoadOrCreate(path);

        Assert.Equal(first.Value, second.Value);
        Assert.True(first.Value.Length >= 32);
        Assert.True(first.Matches(first.Value));
        Assert.False(first.Matches(first.Value + "x"));
        Assert.False(first.Matches(null));
    }

    [Fact]
    public void No_linux_o_arquivo_do_token_e_so_do_dono()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        var path = dir.Combine("auth-token");

        AuthToken.LoadOrCreate(path);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }
}

public class MemorariasPathsTests
{
    [Fact]
    public void Variavel_de_ambiente_vence_o_padrao()
    {
        using var dir = new TempDirectory();
        var paths = MemorariasPaths.Resolve(name => name == "MEMORARIAS_HOME" ? dir.Path : null);
        Assert.Equal(dir.Path, paths.Home);
        Assert.StartsWith(dir.Path, paths.Database);
    }

    [Fact]
    public void Padrao_fica_na_pasta_do_usuario() =>
        Assert.EndsWith(".memorarias", MemorariasPaths.Resolve(_ => null).Home);

    [Theory]
    [InlineData("8080", 8080)]
    [InlineData("0", MemorariasPaths.DefaultPort)]
    [InlineData("99999", MemorariasPaths.DefaultPort)]
    [InlineData("abc", MemorariasPaths.DefaultPort)]
    [InlineData(null, MemorariasPaths.DefaultPort)]
    public void Porta_invalida_cai_no_padrao(string? raw, int expected) =>
        Assert.Equal(expected, MemorariasPaths.ResolvePort(_ => raw));
}
