using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memorarias.Application.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Server;
using Memorarias.Server.Remote;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Memorarias.Tests.Server;

public sealed class RemoteMcpTests : IAsyncLifetime
{
    private const string Url = "https://memoria.exemplo.com";
    private const string Callback = "https://claude.ai/api/mcp/auth_callback";
    private const string Verifier = "um-verificador-pkce-com-mais-de-quarenta-e-tres-caracteres";
    private static readonly string Challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly MemorariasPaths _paths;
    private readonly RemoteAuthStore _store;
    private readonly List<WebApplication> _remotes = [];
    private WebApplication _local = null!;
    private HttpClient _http = null!;

    public RemoteMcpTests()
    {
        _paths = new MemorariasPaths(_dir.Combine("home"));
        _store = new RemoteAuthStore(_paths.RemoteAuthFile, _clock);
    }

    public async Task InitializeAsync()
    {
        _local = ServerHost.Build(_paths, configure: b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton<TimeProvider>(_clock);
        });
        await _local.StartAsync();
        _http = await StartRemote(allowWrite: false);

        var write = _local.Services.GetRequiredService<WritePage>();
        await write.ExecuteAsync(new WritePageCommand(Scope.ForProject("forte", "firc"), "decisions/ef.md", "Usar EF Core", "Migrations no CRM", ["arq"]));
        await write.ExecuteAsync(new WritePageCommand(Scope.ForProject("pessoal", "rugby"), "concepts/app.md", "App de treino", "cronometro do treino"));
        await write.ExecuteAsync(new WritePageCommand(Scope.ForProject("pessoal", "rugby", ScopeCategory.Areas), "concepts/passe.md", "Passe", "treino de passe"));
        await write.ExecuteAsync(new WritePageCommand(Scope.Global, "profile/dotnet.md", "Prefiro C#", "sempre dotnet"));
    }

    public async Task DisposeAsync()
    {
        foreach (var remote in _remotes) await remote.DisposeAsync();
        await _local.DisposeAsync();
        _dir.Dispose();
    }

    private async Task<HttpClient> StartRemote(bool allowWrite)
    {
        var remote = RemoteHost.Build(new RemoteSettings(Url, 1, allowWrite), _paths, _local.Services, b => b.WebHost.UseTestServer());
        _remotes.Add(remote);
        await remote.StartAsync();
        return new HttpClient(remote.GetTestServer().CreateHandler()) { BaseAddress = new Uri(Url) }; // sem seguir redirecionamentos
    }

    private static Dictionary<string, string> AuthorizeFields(string redirect = Callback) => new()
    {
        ["client_id"] = OAuthEndpoints.ClientId,
        ["redirect_uri"] = redirect,
        ["response_type"] = "code",
        ["code_challenge"] = Challenge,
        ["code_challenge_method"] = "S256",
        ["state"] = "est\"ado&1",
        ["resource"] = Url + "/mcp",
    };

    private Task<HttpResponseMessage> Login(string code, Dictionary<string, string>? fields = null) =>
        _http.PostAsync("/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>(fields ?? AuthorizeFields()) { ["access_code"] = code }));

    private async Task<string> AuthorizationCode()
    {
        var response = await Login(_store.NewAccessCode());
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return QueryHelpers.ParseQuery(response.Headers.Location!.Query)["code"].ToString();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Token(params (string Name, string Value)[] fields)
    {
        var response = await _http.PostAsync("/oauth/token", new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value))));
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> Exchange(string code, string verifier = Verifier, string redirect = Callback) =>
        Token(("grant_type", "authorization_code"), ("client_id", OAuthEndpoints.ClientId), ("code", code), ("redirect_uri", redirect), ("code_verifier", verifier));

    private Task<(HttpStatusCode Status, JsonElement Body)> Refresh(string token) => Token(("grant_type", "refresh_token"), ("refresh_token", token));

    private async Task<HttpStatusCode> CallMcp(string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" }) };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (await _http.SendAsync(request)).StatusCode;
    }

    private async Task<McpClient> Connect(HttpClient? http = null)
    {
        http ??= _http;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _store.Open().AccessToken);
        return await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(Url + "/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, http));
    }

    private static async Task<(string Text, bool Error)> Call(McpClient client, string tool, params (string Name, object? Value)[] args)
    {
        var result = await client.CallToolAsync(tool, args.ToDictionary(a => a.Name, a => a.Value));
        return (string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)), result.IsError == true);
    }

    // --- exposição ---

    [Fact]
    public async Task Sem_token_o_mcp_responde_401_e_aponta_os_metadados()
    {
        var response = await _http.PostAsJsonAsync("/mcp", new { });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal($"Bearer resource_metadata=\"{Url}/.well-known/oauth-protected-resource/mcp\"", response.Headers.WwwAuthenticate.ToString());

        var resource = await _http.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource/mcp");
        Assert.Equal(Url + "/mcp", resource.GetProperty("resource").GetString());
        Assert.Equal(Url, resource.GetProperty("authorization_servers")[0].GetString());

        var server = await _http.GetFromJsonAsync<JsonElement>("/.well-known/oauth-authorization-server");
        Assert.Equal(Url, server.GetProperty("issuer").GetString());
        Assert.Equal("S256", server.GetProperty("code_challenge_methods_supported")[0].GetString());
    }

    [Theory]
    [InlineData("/hook")]
    [InlineData("/hook/batch")]
    [InlineData("/api/search")]
    [InlineData("/api/write")]
    [InlineData("/healthz")]
    public async Task O_que_e_local_nao_existe_no_remoto_nem_com_o_token_local(string path)
    {
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _local.Services.GetRequiredService<AuthToken>().Value);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsJsonAsync(path, new { query = "x" })).StatusCode);
    }

    [Fact]
    public async Task Token_local_e_token_inventado_nao_abrem_o_mcp()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await CallMcp(_local.Services.GetRequiredService<AuthToken>().Value));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallMcp("inventado"));
    }

    // --- login ---

    [Fact]
    public async Task Registro_aceita_so_o_retorno_do_claude()
    {
        var ok = await _http.PostAsJsonAsync("/oauth/register", new { client_name = "Claude", redirect_uris = new[] { Callback, "https://ataque.exemplo/cb" } });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var body = await ok.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OAuthEndpoints.ClientId, body.GetProperty("client_id").GetString());
        Assert.Equal(Callback, Assert.Single(body.GetProperty("redirect_uris").EnumerateArray()).GetString());

        var bad = await _http.PostAsJsonAsync("/oauth/register", new { redirect_uris = new[] { "https://ataque.exemplo/cb" } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("invalid_redirect_uri", (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Login_completo_devolve_tokens_que_abrem_o_mcp()
    {
        var page = await _http.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", AuthorizeFields().ToDictionary(f => f.Key, f => (string?)f.Value)));
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("claude.ai", html);
        Assert.DoesNotContain("est\"ado", html); // escapado
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());

        var response = await Login(_store.NewAccessCode().ToLowerInvariant().Replace("-", " "));
        Assert.StartsWith(Callback + "?", response.Headers.Location!.ToString());
        var query = QueryHelpers.ParseQuery(response.Headers.Location.Query);
        Assert.Equal("est\"ado&1", query["state"]);
        Assert.Equal(Url, query["iss"]);

        var (status, tokens) = await Exchange(query["code"].ToString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(3600, tokens.GetProperty("expires_in").GetInt32());
        Assert.Equal(HttpStatusCode.OK, await CallMcp(tokens.GetProperty("access_token").GetString()));
    }

    [Fact]
    public async Task Codigo_de_acesso_errado_antigo_ou_inexistente_nao_entra()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login("")).StatusCode); // ainda não há código
        var old = _store.NewAccessCode();
        _store.NewAccessCode();

        foreach (var code in new[] { "", "errado", old })
        {
            var response = await Login(code);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }
    }

    [Fact]
    public async Task Muitas_tentativas_de_login_sao_barradas()
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++) statuses.Add((await Login("errado")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }

    [Theory]
    [InlineData("redirect_uri", "https://ataque.exemplo/cb")]
    [InlineData("redirect_uri", "https://claude.ai/api/mcp/auth_callback/../x")]
    [InlineData("client_id", "outro")]
    public async Task Cliente_ou_retorno_desconhecido_nunca_redireciona(string field, string value)
    {
        var fields = AuthorizeFields();
        fields[field] = value;
        var response = await Login(_store.NewAccessCode(), fields);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Theory]
    [InlineData("code_challenge", "", "invalid_request")]
    [InlineData("code_challenge_method", "plain", "invalid_request")]
    [InlineData("resource", "https://outro.exemplo/mcp", "invalid_target")]
    [InlineData("response_type", "token", "unsupported_response_type")]
    public async Task Pedido_sem_pkce_ou_de_outro_recurso_volta_com_erro_e_sem_codigo(string field, string value, string error)
    {
        var fields = AuthorizeFields();
        fields[field] = value;
        var query = QueryHelpers.ParseQuery((await Login(_store.NewAccessCode(), fields)).Headers.Location!.Query);
        Assert.Equal(error, query["error"]);
        Assert.False(query.ContainsKey("code"));
    }

    [Fact]
    public async Task Codigo_de_autorizacao_vale_uma_vez_por_pouco_tempo_e_so_com_o_pkce_certo()
    {
        var used = await AuthorizationCode();
        Assert.Equal(HttpStatusCode.OK, (await Exchange(used)).Status);
        Assert.Equal("invalid_grant", (await Exchange(used)).Body.GetProperty("error").GetString());

        var stolen = await AuthorizationCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(stolen, verifier: "outro")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(stolen)).Status); // a tentativa errada já o consumiu

        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(await AuthorizationCode(), redirect: "https://claude.com/api/mcp/auth_callback")).Status);

        var late = await AuthorizationCode();
        _clock.Advance(AuthorizationCodes.Lifetime);
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(late)).Status);
    }

    // --- tokens ---

    [Fact]
    public async Task Token_vence_em_uma_hora_e_o_refresh_renova()
    {
        var first = _store.Open();
        _clock.Advance(RemoteAuthStore.AccessLifetime);
        Assert.Equal(HttpStatusCode.Unauthorized, await CallMcp(first.AccessToken));

        var (status, renewed) = await Refresh(first.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotEqual(first.RefreshToken, renewed.GetProperty("refresh_token").GetString());
        Assert.Equal(HttpStatusCode.OK, await CallMcp(renewed.GetProperty("access_token").GetString()));
    }

    [Fact]
    public async Task Refresh_antigo_tem_tolerancia_curta_e_depois_derruba_a_conexao()
    {
        var first = _store.Open();
        await Refresh(first.RefreshToken);
        var (status, retried) = await Refresh(first.RefreshToken); // a resposta anterior se perdeu
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh("inventado")).Status);
        Assert.Equal(HttpStatusCode.OK, status);

        var current = retried.GetProperty("refresh_token").GetString()!;
        var (_, next) = await Refresh(current);
        _clock.Advance(RemoteAuthStore.RotationGrace + TimeSpan.FromSeconds(1));

        Assert.Equal("invalid_grant", (await Refresh(current)).Body.GetProperty("error").GetString()); // cópia
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(next.GetProperty("refresh_token").GetString()!)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await CallMcp(next.GetProperty("access_token").GetString()));
    }

    [Fact]
    public async Task Conexao_parada_vence_e_revogar_vale_na_hora_com_o_servidor_no_ar()
    {
        var idle = _store.Open();
        _clock.Advance(RemoteAuthStore.RefreshLifetime);
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(idle.RefreshToken)).Status);

        var tokens = _store.Open();
        Assert.Equal(HttpStatusCode.OK, await CallMcp(tokens.AccessToken));
        Assert.Equal(1, new RemoteAuthStore(_paths.RemoteAuthFile, _clock).RevokeAll()); // outra instância, como a CLI
        Assert.Equal(HttpStatusCode.Unauthorized, await CallMcp(tokens.AccessToken));
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(tokens.RefreshToken)).Status);
    }

    [Fact]
    public void Arquivo_guarda_so_hashes_e_no_linux_so_o_dono_le()
    {
        var code = _store.NewAccessCode();
        var tokens = _store.Open();
        var text = File.ReadAllText(_paths.RemoteAuthFile);

        Assert.DoesNotContain(code.Replace("-", ""), text);
        Assert.DoesNotContain(tokens.AccessToken, text);
        Assert.DoesNotContain(tokens.RefreshToken, text);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_paths.RemoteAuthFile));
    }

    [Fact]
    public void Abrir_conexoes_em_paralelo_nao_perde_nenhuma_e_respeita_o_limite()
    {
        Parallel.For(0, 8, _ => new RemoteAuthStore(_paths.RemoteAuthFile, _clock).Open());
        Assert.Equal(8, _store.Status().Connections.Count);
        for (var i = 0; i < 5; i++) _store.Open();
        Assert.Equal(RemoteAuthStore.MaxConnections, _store.Status().Connections.Count);
    }

    // --- ferramentas ---

    [Fact]
    public async Task Por_padrao_so_ha_ferramentas_de_leitura()
    {
        await using var client = await Connect();
        var tools = await client.ListToolsAsync();
        Assert.Equal(["memory_list_pages", "memory_list_scopes", "memory_read_page", "memory_search"], tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
    }

    [Fact]
    public async Task Lista_escopos_busca_em_todos_ou_em_um_e_le_a_pagina()
    {
        await using var client = await Connect();

        var scopes = (await Call(client, "memory_list_scopes")).Text;
        Assert.Contains("- forte/projetos/firc: 1 página(s)", scopes);
        Assert.Contains("- pessoal/areas/rugby: 1 página(s)", scopes);
        Assert.Contains("- global: 1 página(s)", scopes);

        var everywhere = (await Call(client, "memory_search", ("query", "treino dotnet"))).Text;
        Assert.Contains("[pessoal/areas/rugby] concepts/passe.md", everywhere);
        Assert.Contains("[pessoal/projetos/rugby] concepts/app.md", everywhere);
        Assert.Contains("[global] profile/dotnet.md", everywhere);

        var one = (await Call(client, "memory_search", ("query", "treino migrations"), ("scope", "firc"))).Text;
        Assert.Contains("[forte/projetos/firc] decisions/ef.md", one);
        Assert.DoesNotContain("rugby", one);

        Assert.Contains("Migrations no CRM", (await Call(client, "memory_read_page", ("scope", "forte/projetos/firc"), ("path", "decisions/ef.md"))).Text);
        Assert.Contains("sempre dotnet", (await Call(client, "memory_read_page", ("scope", "global"), ("path", "profile/dotnet.md"))).Text);
        Assert.Contains("- decisions/ef.md: Usar EF Core", (await Call(client, "memory_list_pages", ("scope", "firc"), ("prefix", "decisions/"))).Text);
    }

    [Fact]
    public async Task Escopo_ambiguo_desconhecido_e_caminho_perigoso_viram_erro_claro()
    {
        await using var client = await Connect();

        var ambiguous = await Call(client, "memory_list_pages", ("scope", "rugby"));
        Assert.True(ambiguous.Error);
        Assert.Contains("pessoal/areas/rugby", ambiguous.Text);
        Assert.Contains("pessoal/projetos/rugby", ambiguous.Text);

        var unknown = await Call(client, "memory_search", ("query", "x1"), ("scope", "nada"));
        Assert.True(unknown.Error);
        Assert.Contains("memory_list_scopes", unknown.Text);

        Assert.True((await Call(client, "memory_read_page", ("scope", "firc"), ("path", "../../fora.md"))).Error);
        Assert.True((await Call(client, "memory_read_page", ("scope", "firc"), ("path", "nada.md"))).Error);
    }

    [Fact]
    public async Task Escrita_ligada_grava_so_em_escopo_existente_e_com_as_travas_locais()
    {
        await using var client = await Connect(await StartRemote(allowWrite: true));

        var saved = await Call(client, "memory_write_page", ("scope", "firc"), ("path", "gotchas/x.md"), ("title", "T"), ("body", "chave sk-abcdefghijklmnopqrstuvwxyz123456"));
        Assert.Contains("Salvo: gotchas/x.md (versão 1) em forte/projetos/firc", saved.Text);
        Assert.DoesNotContain("abcdefghijklmnop", await File.ReadAllTextAsync(_dir.Combine("home", "wiki", "forte", "projetos", "firc", "gotchas", "x.md")));

        foreach (var (scope, path) in new[] { ("novo", "gotchas/x.md"), ("firc", "sessions/falsa.md"), ("firc", "_log.md"), ("global", "decisions/x.md") })
            Assert.True((await Call(client, "memory_write_page", ("scope", scope), ("path", path), ("title", "T"), ("body", "b"))).Error, $"{scope} {path}");
    }

    // --- configuração ---

    [Fact]
    public void Sem_endereco_publico_nao_ha_remoto() => Assert.Null(RemoteSettings.Read(_ => null));

    [Theory]
    [InlineData("http://memoria.exemplo.com")]
    [InlineData("https://memoria.exemplo.com/mcp")]
    [InlineData("https://memoria.exemplo.com:8443")]
    [InlineData("memoria.exemplo.com")]
    public void Endereco_que_o_claude_nao_alcanca_e_recusado(string url) =>
        Assert.Throws<FormatException>(() => RemoteSettings.Read(name => name == RemoteSettings.PublicUrlVariable ? url : null));

    [Fact]
    public void Le_endereco_porta_e_escrita()
    {
        var values = new Dictionary<string, string> { [RemoteSettings.PublicUrlVariable] = "https://Memoria.exemplo.com/", [RemoteSettings.WriteVariable] = "on" };
        Assert.Equal(new RemoteSettings("https://memoria.exemplo.com", RemoteSettings.DefaultPort, true), RemoteSettings.Read(values.GetValueOrDefault));
    }
}
