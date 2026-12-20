using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memorarias.Application.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Memorarias.Server;

public static class HookEndpoints
{
    public const long MaxBodyBytes = 1_000_000;
    public const int MaxBatchItems = 100;
    public const string RateLimitPolicy = "hooks";

    public static IEndpointRouteBuilder MapHookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));

        var hooks = app.MapGroup("/hook")
            .RequireRateLimiting(RateLimitPolicy)
            .RequireToken();

        hooks.MapPost("/", HandleOne);
        hooks.MapPost("/batch", HandleBatch);
        return app;
    }

    /// <summary>Exige <c>Authorization: Bearer &lt;token&gt;</c> em todas as rotas do grupo.</summary>
    public static RouteGroupBuilder RequireToken(this RouteGroupBuilder group) =>
        group.AddEndpointFilter(async (context, next) =>
        {
            var token = context.HttpContext.RequestServices.GetRequiredService<AuthToken>();
            var header = context.HttpContext.Request.Headers.Authorization.ToString();
            var presented = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
            return token.Matches(presented) ? await next(context) : Results.Unauthorized();
        });

    private static async Task<IResult> HandleOne(HttpContext http, IngestHookEvent ingest, CancellationToken ct)
    {
        var body = await ReadBody(http.Request, ct);
        if (body is null) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var eventName = http.Request.Query["event"].ToString();
        var agent = http.Request.Query["agent"].ToString();
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(key)) key = DeriveKey(eventName, body);

        JsonElement root;
        try
        {
            root = JsonDocument.Parse(body).RootElement;
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "JSON inválido" });
        }

        var hook = ClaudeCodePayload.Map(eventName, agent, root, key);
        if (hook is null) return Results.BadRequest(new { error = "payload sem evento ou session_id válidos" });

        try
        {
            return Results.Json(Describe(await ingest.ExecuteAsync(hook, ct)));
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> HandleBatch(HttpContext http, IngestHookEvent ingest, CancellationToken ct)
    {
        var body = await ReadBody(http.Request, ct);
        if (body is null) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        JsonElement items;
        try
        {
            items = JsonDocument.Parse(body).RootElement;
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "JSON inválido" });
        }

        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > MaxBatchItems)
            return Results.BadRequest(new { error = $"esperado um array com até {MaxBatchItems} eventos" });

        var results = new List<object>();
        var index = 0;
        foreach (var item in items.EnumerateArray())
        {
            results.Add(await Process(item, index++, ingest, ct));
        }
        return Results.Json(results);
    }

    private static async Task<object> Process(JsonElement item, int index, IngestHookEvent ingest, CancellationToken ct)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("payload", out var payload))
            return new { index, outcome = "rejected", error = "item sem payload" };

        var eventName = Str(item, "event");
        var agent = Str(item, "agent") ?? string.Empty;
        var key = Str(item, "key");
        if (string.IsNullOrWhiteSpace(key)) key = DeriveKey(eventName, Encoding.UTF8.GetBytes(payload.GetRawText()));

        var hook = ClaudeCodePayload.Map(eventName, agent, payload, key);
        if (hook is null) return new { index, outcome = "rejected", error = "payload sem evento ou session_id válidos" };

        try
        {
            var result = await ingest.ExecuteAsync(hook, ct);
            return new { index, outcome = result.Outcome.ToString().ToLowerInvariant(), additionalContext = result.AdditionalContext };
        }
        catch (ArgumentException ex)
        {
            return new { index, outcome = "rejected", error = ex.Message };
        }
    }

    private static object Describe(IngestResult result) => new
    {
        outcome = result.Outcome.ToString().ToLowerInvariant(),
        additionalContext = result.AdditionalContext,
    };

    /// <summary>Lê o corpo respeitando o limite, sem confiar no Content-Length. Devolve null se estourar.</summary>
    private static async Task<byte[]?> ReadBody(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > MaxBodyBytes) return null;

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string DeriveKey(string? eventName, byte[] body)
    {
        var prefix = Encoding.UTF8.GetBytes((eventName ?? string.Empty) + "\n");
        return Convert.ToHexString(SHA256.HashData([.. prefix, .. body])).ToLowerInvariant();
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
