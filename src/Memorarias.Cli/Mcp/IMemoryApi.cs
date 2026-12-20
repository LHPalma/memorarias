using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Memorarias.Server;

namespace Memorarias.Cli.Mcp;

public sealed record ApiHit(string Path, string Title, string Snippet);

public sealed record ApiPage(string Path, string Title);

public sealed record SearchResponse(string Scope, IReadOnlyList<ApiHit> Project, IReadOnlyList<ApiHit> Global);

public sealed record PageResponse(string Scope, string Path, string Title, string Body, IReadOnlyList<string> Tags, int Version);

public sealed record WriteResponse(string Scope, string Path, int Version, bool Changed);

public sealed record ListResponse(string Scope, IReadOnlyList<ApiPage> Pages);

/// <summary>Falha esperada ao falar com o servidor local; a mensagem é segura para mostrar ao agente.</summary>
public sealed class MemoryApiException(string message) : Exception(message);

/// <summary>O que o servidor MCP precisa do servidor local. A implementação HTTP mora no mesmo arquivo (única).</summary>
public interface IMemoryApi
{
    Task<SearchResponse> SearchAsync(string query, int? limit, CancellationToken ct);

    Task<PageResponse?> ReadAsync(string path, bool global, CancellationToken ct);

    Task<WriteResponse> WriteAsync(string path, string title, string body, string[]? tags, bool global, CancellationToken ct);

    Task<ListResponse> ListAsync(string? prefix, bool global, CancellationToken ct);
}

/// <summary>Chama a API do servidor local anexando o token e a pasta de trabalho do agente (que define o projeto).</summary>
public sealed class HttpMemoryApi(HttpClient http, MemorariasPaths paths, string workingDirectory) : IMemoryApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<SearchResponse> SearchAsync(string query, int? limit, CancellationToken ct) =>
        PostAsync<SearchResponse>("/api/search", new { query, cwd = workingDirectory, limit }, ct)!;

    public async Task<PageResponse?> ReadAsync(string path, bool global, CancellationToken ct) =>
        await PostAsync<PageResponse>("/api/read", new { path, scope = Scope(global), cwd = workingDirectory }, ct, notFoundIsNull: true);

    public Task<WriteResponse> WriteAsync(string path, string title, string body, string[]? tags, bool global, CancellationToken ct) =>
        PostAsync<WriteResponse>("/api/write", new { path, title, body, tags, scope = Scope(global), cwd = workingDirectory }, ct)!;

    public Task<ListResponse> ListAsync(string? prefix, bool global, CancellationToken ct) =>
        PostAsync<ListResponse>("/api/list", new { prefix, scope = Scope(global), cwd = workingDirectory }, ct)!;

    private static string Scope(bool global) => global ? MemoryApi.GlobalScope : MemoryApi.ProjectScope;

    private async Task<T?> PostAsync<T>(string route, object body, CancellationToken ct, bool notFoundIsNull = false)
    {
        var token = AuthToken.TryLoad(paths.AuthTokenFile)
            ?? throw new MemoryApiException("A memória ainda não foi inicializada. Rode `memorarias init` e `memorarias serve`.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(body, options: Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
            using var response = await http.SendAsync(request, timeout.Token);

            if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsNull) return default;
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<T>(Json, timeout.Token);

            throw new MemoryApiException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "O servidor recusou o token. Rode `memorarias init` de novo e reinicie `memorarias serve`.",
                HttpStatusCode.TooManyRequests => "O servidor está ocupado. Tente novamente em instantes.",
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound => await ErrorText(response, timeout.Token),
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
