using System.Net;
using System.Text.Json;
using Memorarias.Application.Abstractions;
using Memorarias.Cli;
using Memorarias.Domain.Sessions;
using Memorarias.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Memorarias.Tests.Cli;

public sealed class HookRelayTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private readonly MemorariasPaths _paths;
    private readonly string _project;
    private WebApplication _app = null!;

    public HookRelayTests()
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
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _dir.Dispose();
    }

    private HookRelay Online() => new(_paths, _app.GetTestClient());
    private HookRelay Offline(HttpStatusCode? status = null) => new(_paths, new HttpClient(new FakeHandler(status)) { BaseAddress = new Uri("http://127.0.0.1:1") });

    private string Payload(string session, string? prompt = null, string? tool = null, string? command = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session_id"] = session,
            ["cwd"] = _project,
            ["prompt"] = prompt,
            ["tool_name"] = tool,
            ["tool_input"] = command is null ? null : new { command },
        });

    private string[] SpoolFiles() =>
        Directory.Exists(_paths.SpoolDirectory) ? Directory.GetFiles(_paths.SpoolDirectory, "*.json") : [];

    private async Task<IReadOnlyList<Observation>> Observations(string session) =>
        await _app.Services.GetRequiredService<ISessionStore>().GetObservationsAsync(SessionId.Parse(session), 100, default);

    [Fact]
    public async Task Sem_token_nao_faz_nada_e_nao_quebra()
    {
        File.Delete(_paths.AuthTokenFile);

        var output = await Online().RunAsync("SessionStart", "claude-code", Payload("s1"));

        Assert.Null(output);
        Assert.Empty(SpoolFiles());
    }

    [Fact]
    public async Task Session_start_devolve_o_json_de_contexto_do_claude_code()
    {
        var relay = Online();
        await relay.RunAsync("SessionStart", "claude-code", Payload("s1"));
        await relay.RunAsync("UserPromptSubmit", "claude-code", Payload("s1", prompt: "migrar para sqlite"));
        await relay.RunAsync("SessionEnd", "claude-code", Payload("s1"));

        var output = await relay.RunAsync("SessionStart", "claude-code", Payload("s2"));

        Assert.NotNull(output);
        var root = JsonDocument.Parse(output).RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("SessionStart", root.GetProperty("hookEventName").GetString());
        Assert.Contains("migrar para sqlite", root.GetProperty("additionalContext").GetString());
    }

    [Fact]
    public async Task Outros_eventos_nao_imprimem_nada()
    {
        var relay = Online();
        await relay.RunAsync("SessionStart", "claude-code", Payload("s1"));

        Assert.Null(await relay.RunAsync("UserPromptSubmit", "claude-code", Payload("s1", prompt: "oi")));
    }

    [Fact]
    public async Task Servidor_fora_do_ar_guarda_no_spool_sem_segredos_e_sem_falhar()
    {
        _app.Services.GetRequiredService<AuthToken>(); // garante o arquivo do token
        var secret = "sk-abcdefghijklmnopqrstuvwxyz123456";

        var output = await Offline().RunAsync("UserPromptSubmit", "claude-code", Payload("s1", prompt: $"use {secret}"));

        Assert.Null(output);
        var file = Assert.Single(SpoolFiles());
        var text = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain("abcdefghijklmnop", text);
        Assert.Contains("[REDACTED]", text);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task Spool_e_entregue_no_proximo_session_start_sem_duplicar()
    {
        await Offline().RunAsync("UserPromptSubmit", "claude-code", Payload("s1", prompt: "pedido offline"));
        await Offline().RunAsync("UserPromptSubmit", "claude-code", Payload("s1", prompt: "pedido offline")); // mesmo evento repetido
        Assert.Single(SpoolFiles());

        await Online().RunAsync("SessionStart", "claude-code", Payload("s1"));

        Assert.Empty(SpoolFiles());
        var prompts = (await Observations("s1")).Where(o => o.Kind == ObservationKind.UserPrompt).ToList();
        Assert.Single(prompts);
        Assert.Equal("pedido offline", prompts[0].Body);
    }

    [Fact]
    public async Task Erro_de_servidor_vai_para_o_spool_mas_erro_do_cliente_nao()
    {
        await Offline(HttpStatusCode.InternalServerError).RunAsync("Stop", "claude-code", Payload("s1"));
        Assert.Single(SpoolFiles());

        foreach (var file in SpoolFiles()) File.Delete(file);
        await Offline(HttpStatusCode.BadRequest).RunAsync("Stop", "claude-code", Payload("s1"));
        await Offline(HttpStatusCode.Unauthorized).RunAsync("Stop", "claude-code", Payload("s2"));
        Assert.Empty(SpoolFiles());
    }

    [Fact]
    public async Task Fim_do_turno_tambem_entrega_o_spool()
    {
        await Offline().RunAsync("UserPromptSubmit", "claude-code", Payload("s1", prompt: "pedido com o servidor fora"));
        Assert.Single(SpoolFiles());

        await Online().RunAsync("Stop", "claude-code", Payload("s1"));

        Assert.Empty(SpoolFiles());
        Assert.Contains(await Observations("s1"), o => o.Body == "pedido com o servidor fora");
    }

    [Fact]
    public async Task Spool_tem_limite_de_arquivos()
    {
        for (var i = 0; i < HookRelay.MaxSpoolFiles + 20; i++)
            await Offline().RunAsync("UserPromptSubmit", "claude-code", Payload("s1", prompt: $"pedido {i}"));

        Assert.True(SpoolFiles().Length <= HookRelay.MaxSpoolFiles);
    }

    [Fact]
    public async Task Spool_antigo_e_descartado()
    {
        Directory.CreateDirectory(_paths.SpoolDirectory);
        var old = Path.Combine(_paths.SpoolDirectory, "19990101000000000-velho.json");
        await File.WriteAllTextAsync(old, "{}");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - HookRelay.SpoolMaxAge - TimeSpan.FromDays(1));

        await Offline().RunAsync("Stop", "claude-code", Payload("s1"));

        Assert.False(File.Exists(old));
    }

    [Fact]
    public async Task Chave_e_estavel_para_o_mesmo_evento_e_diferente_para_outro()
    {
        Assert.Equal(HookRelay.Key("Stop", "{}"), HookRelay.Key("Stop", "{}"));
        Assert.NotEqual(HookRelay.Key("Stop", "{}"), HookRelay.Key("SessionEnd", "{}"));
        await Task.CompletedTask;
    }

    private sealed class FakeHandler(HttpStatusCode? status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            status is { } s
                ? Task.FromResult(new HttpResponseMessage(s))
                : throw new HttpRequestException("conexão recusada");
    }
}

public class ArgsTests
{
    [Fact]
    public void Le_posicionais_e_opcoes_nos_dois_formatos()
    {
        var args = new Args(["texto", "outro", "--cwd", "/x", "--port=9"]);

        Assert.Equal(["texto", "outro"], args.Positional);
        Assert.Equal("/x", args.Option("cwd"));
        Assert.Equal("9", args.Option("PORT"));
        Assert.Null(args.Option("nada"));
        Assert.False(args.Flag("dry-run"));
    }

    [Fact]
    public void Flag_nao_engole_o_argumento_seguinte()
    {
        var args = new Args(["--dry-run", "--limit", "5", "texto"]);
        var tail = new Args(["texto", "--dry-run"]);

        Assert.True(args.Flag("dry-run"));
        Assert.Equal("5", args.Option("limit"));
        Assert.Equal(["texto"], args.Positional);
        Assert.True(tail.Flag("dry-run"));
        Assert.False(new Args(["--dry-run=false"]).Flag("dry-run"));
    }
}
