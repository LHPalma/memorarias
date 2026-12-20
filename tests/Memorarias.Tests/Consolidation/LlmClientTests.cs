using System.Net;
using System.Text;
using System.Text.Json;
using Memorarias.Application.Abstractions;
using Memorarias.Infrastructure.Llm;

namespace Memorarias.Tests.Consolidation;

public sealed class LlmClientTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    // ---- API da Anthropic ----

    private sealed class Handler(params Func<HttpRequestMessage, HttpResponseMessage>[] replies) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request, request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return replies[Math.Min(Calls.Count, replies.Length) - 1](request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static AnthropicApiClient Api(Handler handler) =>
        new(new HttpClient(handler), "chave-secreta-123", "claude-teste", retryDelay: TimeSpan.Zero);

    [Fact]
    public async Task Api_envia_modelo_system_e_usuario_com_os_cabecalhos_certos_e_junta_os_blocos_de_texto()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, """{"content":[{"type":"text","text":"{\"pages\""},{"type":"thinking","text":"x"},{"type":"text","text":":[]}"}]}"""));

        var text = await Api(handler).CompleteAsync(new LlmRequest("regras", "pedido", 1234), default);

        Assert.Equal("{\"pages\":[]}", text);
        var (request, body) = Assert.Single(handler.Calls);
        Assert.Equal(AnthropicApiClient.Endpoint, request.RequestUri!.ToString());
        Assert.Equal("chave-secreta-123", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("claude-teste", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(1234, doc.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("regras", doc.RootElement.GetProperty("system").GetString());
        Assert.Equal("pedido", doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Api_tenta_de_novo_uma_vez_quando_sobrecarregada()
    {
        var handler = new Handler(
            _ => Json((HttpStatusCode)529, """{"error":{"message":"Overloaded"}}"""),
            _ => Json(HttpStatusCode.OK, """{"content":[{"type":"text","text":"ok"}]}"""));

        Assert.Equal("ok", await Api(handler).CompleteAsync(new LlmRequest("s", "u"), default));
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task Api_erro_de_autenticacao_vira_mensagem_sem_vazar_a_chave_e_sem_retry()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.Unauthorized, """{"error":{"message":"invalid x-api-key chave-secreta-123 sk-abcdefghijklmnopqrstuvwxyz123456"}}"""));

        var error = await Assert.ThrowsAsync<LlmException>(() => Api(handler).CompleteAsync(new LlmRequest("s", "u"), default));

        Assert.Contains("401", error.Message);
        Assert.Contains("ANTHROPIC_API_KEY", error.Message);
        Assert.DoesNotContain("sk-abcdefgh", error.Message);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Api_rede_fora_do_ar_vira_LlmException()
    {
        var client = new AnthropicApiClient(new HttpClient(new Down()), "k", "m");

        await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(new LlmRequest("s", "u"), default));
    }

    [Fact]
    public async Task Api_resposta_sem_texto_e_erro()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, """{"content":[]}"""));

        await Assert.ThrowsAsync<LlmException>(() => Api(handler).CompleteAsync(new LlmRequest("s", "u"), default));
    }

    private sealed class Down : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("sem rede");
    }

    // ---- CLI do Claude Code (um script no lugar do claude de verdade) ----

    private string FakeClaude(string script)
    {
        var path = _dir.Combine("bin", "claude");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\n" + script);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task Cli_passa_pedido_por_stdin_desliga_ferramentas_e_hooks_e_devolve_o_texto()
    {
        if (OperatingSystem.IsWindows()) return; // o script de mentira é sh
        var log = _dir.Combine("log.txt");
        var exe = FakeClaude($$"""
            echo "$@" > "{{log}}"
            echo "hooks=$MEMORARIAS_DISABLE_HOOKS" >> "{{log}}"
            echo "cwd=$(pwd)" >> "{{log}}"
            cat "$(echo "$@" | sed -E 's/.*--system-prompt-file ([^ ]+).*/\1/')" >> "{{log}}"
            echo "---STDIN---" >> "{{log}}"
            cat >> "{{log}}"
            echo '{"pages":[]}'
            """);

        var text = await new ClaudeCliClient(exe, model: "meu-modelo").CompleteAsync(new LlmRequest("REGRAS DO SISTEMA", "PEDIDO DO USUARIO"), default);

        Assert.Equal("{\"pages\":[]}", text);
        var log1 = await File.ReadAllTextAsync(log);
        Assert.Contains("-p", log1);
        Assert.Contains("--tools", log1);
        Assert.Contains("--no-session-persistence", log1);
        Assert.Contains("--strict-mcp-config", log1);
        Assert.Contains("--model meu-modelo", log1);
        Assert.Contains("hooks=1", log1);
        Assert.Contains("REGRAS DO SISTEMA", log1);
        Assert.EndsWith("PEDIDO DO USUARIO", log1.Split("---STDIN---\n")[1].Trim());
        var cwd = log1.Split('\n').Single(l => l.StartsWith("cwd=")).Substring(4);
        Assert.Contains("memorarias-llm", cwd);
        Assert.False(Directory.Exists(cwd)); // a pasta temporária é apagada
    }

    [Fact]
    public async Task Cli_codigo_de_saida_diferente_de_zero_vira_erro_com_o_stderr_sem_segredos()
    {
        if (OperatingSystem.IsWindows()) return;
        var exe = FakeClaude("echo 'Authentication error sk-abcdefghijklmnopqrstuvwxyz123456' >&2\nexit 1");

        var error = await Assert.ThrowsAsync<LlmException>(() => new ClaudeCliClient(exe).CompleteAsync(new LlmRequest("s", "u"), default));

        Assert.Contains("código 1", error.Message);
        Assert.Contains("Authentication error", error.Message);
        Assert.DoesNotContain("sk-abcdefgh", error.Message);
    }

    [Fact]
    public async Task Cli_com_erro_de_autenticacao_sugere_status_e_setup_token()
    {
        if (OperatingSystem.IsWindows()) return;
        // O claude real escreve este erro no stdout, não no stderr.
        var exe = FakeClaude("echo 'Failed to authenticate. API Error: 401 OAuth access token is invalid.'\nexit 1");

        var error = await Assert.ThrowsAsync<LlmException>(() => new ClaudeCliClient(exe).CompleteAsync(new LlmRequest("s", "u"), default));

        Assert.Contains("401", error.Message);
        Assert.Contains("claude auth status", error.Message);
        Assert.Contains("setup-token", error.Message);
        Assert.Contains("CLAUDE_CODE_OAUTH_TOKEN", error.Message);
    }

    [Fact]
    public async Task Cli_com_outro_erro_nao_leva_a_dica_de_login()
    {
        if (OperatingSystem.IsWindows()) return;
        var exe = FakeClaude("echo 'modelo desconhecido' >&2\nexit 2");

        var error = await Assert.ThrowsAsync<LlmException>(() => new ClaudeCliClient(exe).CompleteAsync(new LlmRequest("s", "u"), default));

        Assert.DoesNotContain("setup-token", error.Message);
    }

    [Fact]
    public async Task Cli_que_trava_e_interrompido_pelo_tempo_limite()
    {
        if (OperatingSystem.IsWindows()) return;
        var exe = FakeClaude("sleep 30");

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            new ClaudeCliClient(exe, timeout: TimeSpan.FromMilliseconds(400)).CompleteAsync(new LlmRequest("s", "u"), default));

        Assert.Contains("demorou", error.Message);
    }

    [Fact]
    public async Task Cli_inexistente_vira_LlmUnavailable_com_instrucao()
    {
        var error = await Assert.ThrowsAsync<LlmUnavailableException>(() =>
            new ClaudeCliClient(_dir.Combine("nao-existe", "claude")).CompleteAsync(new LlmRequest("s", "u"), default));

        Assert.Contains("ANTHROPIC_API_KEY", error.Message);
    }

    // ---- escolha do cliente ----

    private static Func<string, string?> Env(params (string Key, string Value)[] values) =>
        key => values.Where(v => v.Key == key).Select(v => v.Value).FirstOrDefault();

    [Fact]
    public void Fabrica_sem_nada_configurado_explica_o_que_fazer()
    {
        var client = LlmClientFactory.Create(Env(), _ => null);

        Assert.Equal("nenhum", client.Name);
        var error = Assert.Throws<LlmUnavailableException>(() => client.CompleteAsync(new LlmRequest("s", "u"), default).GetAwaiter().GetResult());
        Assert.Contains("ANTHROPIC_API_KEY", error.Message);
    }

    [Fact]
    public void Fabrica_prefere_o_claude_do_path_e_cai_para_a_api()
    {
        Assert.Equal("claude-cli", LlmClientFactory.Create(Env(("ANTHROPIC_API_KEY", "k")), _ => "/usr/bin/claude").Name);
        Assert.Equal("anthropic-api", LlmClientFactory.Create(Env(("ANTHROPIC_API_KEY", "k")), _ => null).Name);
    }

    [Fact]
    public void Fabrica_respeita_a_escolha_explicita_e_avisa_quando_falta_algo()
    {
        Assert.Equal("anthropic-api", LlmClientFactory.Create(Env(("MEMORARIAS_LLM", "anthropic"), ("ANTHROPIC_API_KEY", "k")), _ => "/usr/bin/claude").Name);
        Assert.Equal("nenhum", LlmClientFactory.Create(Env(("MEMORARIAS_LLM", "anthropic")), _ => "/usr/bin/claude").Name);
        Assert.Equal("nenhum", LlmClientFactory.Create(Env(("MEMORARIAS_LLM", "claude-cli")), _ => null).Name);
        Assert.Equal("nenhum", LlmClientFactory.Create(Env(("MEMORARIAS_LLM", "none")), _ => "/usr/bin/claude").Name);
        Assert.Equal("nenhum", LlmClientFactory.Create(Env(("MEMORARIAS_LLM", "gpt")), _ => "/usr/bin/claude").Name);
    }
}
