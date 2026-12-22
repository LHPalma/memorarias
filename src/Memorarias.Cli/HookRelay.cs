using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Memorarias.Domain.Security;
using Memorarias.Server;

namespace Memorarias.Cli;

/// <summary>
/// O que roda a cada evento do agente. Regras de ouro: nunca atrasar nem derrubar o agente (sempre termina,
/// com tempo curto e sem lançar), e nunca perder evento por causa de um servidor fora do ar (vai para o spool).
/// </summary>
public sealed class HookRelay(MemorariasPaths paths, HttpClient http)
{
    public const int MaxSpoolFiles = 500;
    public const int DrainBatch = 50;
    public static readonly TimeSpan SpoolMaxAge = TimeSpan.FromDays(7);
    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(2.5);

    /// <summary>Devolve o texto para o stdout do hook (só o SessionStart tem), ou null.</summary>
    public async Task<string?> RunAsync(string eventName, string agent, string stdinJson, CancellationToken ct = default)
    {
        try
        {
            var token = AuthToken.TryLoad(paths.AuthTokenFile);
            if (token is null || string.IsNullOrWhiteSpace(eventName)) return null; // ainda não foi feito o `init`

            var key = Key(eventName, stdinJson);
            var drainable = eventName is "SessionStart" or "SessionEnd";
            if (drainable) await DrainSpoolAsync(token, ct);

            var outcome = await SendAsync(token, eventName, agent, stdinJson, key, ct);
            if (outcome.Retry) Spool(eventName, agent, stdinJson, key);
            // Sessão longa sem SessionEnd (app desktop): o fim do turno também entrega o spool, mas só com o servidor já respondendo.
            else if (eventName == "Stop") await DrainSpoolAsync(token, ct);

            return eventName == "SessionStart" && outcome.AdditionalContext is { Length: > 0 } context
                ? SessionStartOutput(context)
                : null;
        }
        catch (Exception)
        {
            return null; // o agente nunca pode quebrar por causa da memória
        }
    }

    private async Task<SendOutcome> SendAsync(AuthToken token, string eventName, string agent, string body, string key, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SendTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"/hook?event={Uri.EscapeDataString(eventName)}&agent={Uri.EscapeDataString(agent)}")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new("Bearer", token.Value);
            request.Headers.Add("Idempotency-Key", key);

            using var response = await http.SendAsync(request, timeout.Token);
            if (response.IsSuccessStatusCode)
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                var context = json.RootElement.TryGetProperty("additionalContext", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                return new SendOutcome(false, context);
            }

            // 429 e 5xx valem uma nova tentativa depois; 400/401/413 são definitivos e reenviar não adianta.
            var retry = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            return new SendOutcome(retry, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
        {
            return new SendOutcome(true, null);
        }
    }

    private async Task DrainSpoolAsync(AuthToken token, CancellationToken ct)
    {
        if (!Directory.Exists(paths.SpoolDirectory)) return;
        PruneSpool();

        var files = Directory.EnumerateFiles(paths.SpoolDirectory, "*.json").Order(StringComparer.Ordinal).Take(DrainBatch).ToList();
        if (files.Count == 0) return;

        var items = new JsonArray();
        var sent = new List<string>();
        foreach (var file in files)
        {
            try
            {
                items.Add(JsonNode.Parse(await File.ReadAllTextAsync(file, ct)));
                sent.Add(file);
            }
            catch (JsonException)
            {
                File.Delete(file); // arquivo corrompido: não adianta insistir
            }
        }
        if (items.Count == 0) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SendTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/hook/batch")
            {
                Content = new StringContent(items.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new("Bearer", token.Value);
            using var response = await http.SendAsync(request, timeout.Token);
            if (response.IsSuccessStatusCode)
                foreach (var file in sent) File.Delete(file); // aceito, duplicado ou rejeitado: em todos os casos acabou
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            // servidor ainda fora do ar: os arquivos ficam para a próxima vez
        }
    }

    private void Spool(string eventName, string agent, string body, string key)
    {
        Directory.CreateDirectory(paths.SpoolDirectory);
        PruneSpool();

        // O nome começa pela hora (ordem de entrega) e termina com a chave: o mesmo evento não entra duas vezes.
        var suffix = $"-{key[..16]}.json";
        if (Directory.EnumerateFiles(paths.SpoolDirectory, "*" + suffix).Any()) return;

        var item = new JsonObject
        {
            ["event"] = eventName,
            ["agent"] = agent,
            ["key"] = key,
            ["payload"] = RedactedPayload(body),
        };

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var name = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}{suffix}";
        try
        {
            using var stream = new FileStream(Path.Combine(paths.SpoolDirectory, name), options);
            stream.Write(Encoding.UTF8.GetBytes(item.ToJsonString()));
        }
        catch (IOException)
        {
            // mesmo evento já está no spool
        }
    }

    /// <summary>
    /// O spool fica em disco, então segredos saem antes de gravar. Se a limpeza quebrar o JSON, guarda só o esqueleto
    /// (evento, sessão e pasta): perde detalhe, nunca vaza.
    /// </summary>
    private static JsonNode RedactedPayload(string body)
    {
        try
        {
            return JsonNode.Parse(Sanitizer.RedactSecrets(body))!;
        }
        catch (JsonException)
        {
            var skeleton = new JsonObject();
            try
            {
                var original = JsonNode.Parse(body)?.AsObject();
                foreach (var name in new[] { "hook_event_name", "session_id", "cwd" })
                    if (original?[name] is JsonValue value && value.TryGetValue<string>(out var text))
                        skeleton[name] = text;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
            return skeleton;
        }
    }

    private void PruneSpool()
    {
        if (!Directory.Exists(paths.SpoolDirectory)) return;
        var files = Directory.EnumerateFiles(paths.SpoolDirectory, "*.json").Order(StringComparer.Ordinal).ToList();
        var cutoff = DateTime.UtcNow - SpoolMaxAge;
        foreach (var old in files.Where(f => File.GetLastWriteTimeUtc(f) < cutoff).ToList())
        {
            File.Delete(old);
            files.Remove(old);
        }
        foreach (var excess in files.Take(Math.Max(0, files.Count - (MaxSpoolFiles - 1))))
            File.Delete(excess);
    }

    public static string Key(string eventName, string body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(eventName + "\n" + body))).ToLowerInvariant();

    /// <summary>Formato que o Claude Code entende para injetar texto no contexto da sessão.</summary>
    public static string SessionStartOutput(string context) =>
        new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "SessionStart",
                ["additionalContext"] = context,
            },
        }.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private sealed record SendOutcome(bool Retry, string? AdditionalContext);
}
