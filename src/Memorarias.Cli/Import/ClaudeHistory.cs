using System.Text.Json;
using System.Text.Json.Nodes;
using Memorarias.Domain.Sessions;

namespace Memorarias.Cli.Import;

/// <summary>Um evento já no formato que o servidor espera em <c>/hook/batch</c>.</summary>
public sealed record HistoryEvent(string Event, string Key, JsonObject Payload);

/// <summary>Uma conversa do Claude Code (um arquivo .jsonl) traduzida para os mesmos eventos que os hooks mandam ao vivo.</summary>
public sealed record HistorySession(
    string SessionId,
    string? Cwd,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    int Prompts,
    int Tools,
    IReadOnlyList<HistoryEvent> Events);

/// <summary>
/// Lê <c>~/.claude/projects/&lt;pasta&gt;/&lt;sessão&gt;.jsonl</c>. Só vira evento o que os hooks também capturam:
/// pedidos do usuário e ferramentas que alteram arquivos ou rodam comandos. Respostas, raciocínio e saídas de ferramenta ficam de fora.
/// Subagentes (pastas <c>subagents/</c> e linhas <c>isSidechain</c>) não contam: são trabalho de uma sessão que já está no arquivo principal.
/// </summary>
public static class ClaudeHistory
{
    public const string Agent = "claude-code";
    public const int PromptLimit = 4_000;
    public const int CommandLimit = 1_000;

    /// <summary>Só os arquivos de sessão de primeiro nível: uma pasta por projeto, um .jsonl por sessão.</summary>
    public static IEnumerable<string> FindSessionFiles(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var projectDir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
            foreach (var file in Directory.EnumerateFiles(projectDir, "*.jsonl").Order(StringComparer.Ordinal))
                yield return file;
    }

    public static HistorySession? Read(string file)
    {
        var sessionId = Path.GetFileNameWithoutExtension(file);
        if (!SessionId.TryParse(sessionId, out _)) return null;

        var events = new List<HistoryEvent>();
        string? cwd = null;
        DateTimeOffset? first = null, last = null;
        var prompts = 0;
        var tools = 0;

        using var reader = new StreamReader(file);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (Bool(root, "isSidechain") || Bool(root, "isMeta")) continue;

                var type = Str(root, "type");
                if (type is not ("user" or "assistant")) continue;
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) continue;

                var stamp = Str(root, "timestamp");
                var at = stamp is not null && DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
                cwd ??= Str(root, "cwd");
                var uuid = Str(root, "uuid") ?? $"l{events.Count}";

                if (type == "user")
                {
                    var text = UserPrompt(message);
                    if (text is null) continue;
                    prompts++;
                    Track(at, ref first, ref last);
                    events.Add(new HistoryEvent("UserPromptSubmit", Key(sessionId, uuid),
                        Payload("UserPromptSubmit", sessionId, cwd, at, ("prompt", Cut(text, PromptLimit)))));
                }
                else if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    var n = 0;
                    foreach (var block in content.EnumerateArray())
                    {
                        if (Str(block, "type") != "tool_use" || Str(block, "name") is not { } name || !CapturePolicy.ShouldCaptureTool(name)) continue;
                        if (!block.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object) continue;

                        var toolInput = new JsonObject();
                        foreach (var field in new[] { "file_path", "notebook_path", "path" })
                            if (Str(input, field) is { } p) toolInput[field] = p;
                        if (Str(input, "command") is { } command) toolInput["command"] = Cut(command, CommandLimit);

                        tools++;
                        Track(at, ref first, ref last);
                        var payload = Payload("PostToolUse", sessionId, cwd, at);
                        payload["tool_name"] = name;
                        payload["tool_input"] = toolInput;
                        events.Add(new HistoryEvent("PostToolUse", Key(sessionId, $"{uuid}.{n++}"), payload));
                    }
                }
            }
        }

        if (prompts == 0 && tools == 0) return null;

        events.Insert(0, new HistoryEvent("SessionStart", Key(sessionId, "start"), Payload("SessionStart", sessionId, cwd, first)));
        events.Add(new HistoryEvent("SessionEnd", Key(sessionId, "end"), Payload("SessionEnd", sessionId, cwd, last)));
        return new HistorySession(sessionId, cwd, first, last, prompts, tools, events);
    }

    /// <summary>Texto de um pedido de verdade: ignora resultados de ferramenta, comandos de barra e avisos do sistema.</summary>
    private static string? UserPrompt(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;

        string text;
        if (content.ValueKind == JsonValueKind.String)
        {
            text = content.GetString() ?? string.Empty;
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var block in content.EnumerateArray())
            {
                var kind = Str(block, "type");
                if (kind == "tool_result") return null;
                if (kind == "text" && Str(block, "text") is { } t) parts.Add(t);
            }
            text = string.Join("\n", parts);
        }
        else
        {
            return null;
        }

        text = text.Trim();
        if (text.Length == 0) return null;
        if (text.StartsWith('<') || text.StartsWith("[Request interrupted", StringComparison.Ordinal)
            || text.StartsWith("Caveat:", StringComparison.Ordinal))
            return null;
        return text;
    }

    private static JsonObject Payload(string eventName, string sessionId, string? cwd, DateTimeOffset? at, params (string Name, string Value)[] extra)
    {
        var payload = new JsonObject { ["hook_event_name"] = eventName, ["session_id"] = sessionId };
        if (cwd is not null) payload["cwd"] = cwd;
        if (at is { } stamp) payload["timestamp"] = stamp.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (name, value) in extra) payload[name] = value;
        return payload;
    }

    private static string Key(string sessionId, string part) => $"hist:{sessionId}:{part}";

    private static void Track(DateTimeOffset? at, ref DateTimeOffset? first, ref DateTimeOffset? last)
    {
        if (at is not { } value) return;
        if (first is null || value < first) first = value;
        if (last is null || value > last) last = value;
    }

    private static string Cut(string text, int limit) => text.Length <= limit ? text : text[..limit];

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
