using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Memorarias.Server;

namespace Memorarias.Cli;

/// <summary>Falha esperada ao falar com o servidor local; a mensagem é segura para mostrar ao usuário ou ao agente.</summary>
public sealed class MemoryApiException(string message) : Exception(message);

/// <summary>Cliente HTTP do servidor local: anexa o token do arquivo e traduz falhas conhecidas em mensagens que dizem o que fazer.</summary>
public sealed class ServerClient(HttpClient http, MemorariasPaths paths, TimeSpan timeout)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<T?> PostAsync<T>(string route, object body, CancellationToken ct, bool notFoundIsNull = false)
    {
        var token = AuthToken.TryLoad(paths.AuthTokenFile)
            ?? throw new MemoryApiException("A memória ainda não foi inicializada. Rode `memorarias init` e `memorarias serve`.");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(body, options: Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
            using var response = await http.SendAsync(request, limit.Token);

            if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsNull) return default;
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<T>(Json, limit.Token);

            throw new MemoryApiException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "O servidor recusou o token. Rode `memorarias init` de novo e reinicie `memorarias serve`.",
                HttpStatusCode.TooManyRequests => "O servidor está ocupado. Tente novamente em instantes.",
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict
                    or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable => await ErrorText(response, limit.Token),
                _ => $"O servidor respondeu {(int)response.StatusCode}.",
            });
        }
        catch (HttpRequestException)
        {
            throw new MemoryApiException("O servidor da memória não está rodando. Inicie com `memorarias serve`.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MemoryApiException("O servidor da memória demorou demais para responder.");
        }
    }

    private static async Task<string> ErrorText(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return error.TryGetProperty("error", out var text) && text.GetString() is { Length: > 0 } message ? message : "Pedido inválido.";
        }
        catch (JsonException)
        {
            return "Pedido inválido.";
        }
    }
}
