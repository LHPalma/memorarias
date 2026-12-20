using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Security;

namespace Memorarias.Infrastructure.Llm;

/// <summary>Chama a API de mensagens da Anthropic (<c>POST /v1/messages</c>) com uma chave própria.</summary>
public sealed class AnthropicApiClient(HttpClient http, string apiKey, string model, TimeSpan? retryDelay = null) : ILlmClient
{
    public const string DefaultModel = "claude-sonnet-5-5";
    public const string Endpoint = "https://api.anthropic.com/v1/messages";
    private const string Version = "2023-06-01";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Name => "anthropic-api";

    public async Task<string> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        var body = new
        {
            model,
            max_tokens = request.MaxOutputTokens,
            system = request.System,
            messages = new[] { new { role = "user", content = request.User } },
        };

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(body, options: Json) };
                message.Headers.Add("x-api-key", apiKey);
                message.Headers.Add("anthropic-version", Version);
                using var response = await http.SendAsync(message, ct);

                if (response.IsSuccessStatusCode) return await ReadTextAsync(response, ct);

                // Sobrecarga e limite de uso costumam passar sozinhos: uma segunda tentativa curta.
                var transient = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or (HttpStatusCode)529;
                if (transient && attempt == 0)
                {
                    await Task.Delay(retryDelay ?? TimeSpan.FromSeconds(3), ct);
                    continue;
                }
                throw new LlmException(await DescribeErrorAsync(response, ct));
            }
            catch (HttpRequestException ex)
            {
                throw new LlmException("não consegui falar com a API da Anthropic (rede ou DNS).", ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new LlmException("a API da Anthropic demorou demais para responder.", ex);
            }
        }
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var doc = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        if (!doc.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            throw new LlmException("resposta inesperada da API da Anthropic (sem content).");

        var text = new StringBuilder();
        foreach (var block in content.EnumerateArray())
            if (block.TryGetProperty("type", out var type) && type.GetString() == "text" && block.TryGetProperty("text", out var t))
                text.Append(t.GetString());
        if (text.Length == 0) throw new LlmException("a API da Anthropic respondeu sem texto.");
        return text.ToString();
    }

    private static async Task<string> DescribeErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var detail = string.Empty;
        try
        {
            var doc = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
            if (doc.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message))
                detail = Sanitizer.Clean(message.GetString(), 300).ReplaceLineEndings(" ");
        }
        catch (JsonException)
        {
            // corpo que não é JSON: fica só o status
        }

        var hint = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => " Confira a ANTHROPIC_API_KEY.",
            HttpStatusCode.NotFound => " Confira o modelo em MEMORARIAS_LLM_MODEL.",
            _ => string.Empty,
        };
        return $"a API da Anthropic respondeu {(int)response.StatusCode}{(detail.Length > 0 ? $": {detail}" : string.Empty)}.{hint}";
    }
}
