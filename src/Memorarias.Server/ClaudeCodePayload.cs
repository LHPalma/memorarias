using System.Text.Json;
using Memorarias.Application.Sessions;
using Memorarias.Domain.Sessions;

namespace Memorarias.Server;

/// <summary>Traduz o JSON que o Claude Code entrega aos hooks para o <see cref="HookEvent"/> neutro.</summary>
public static class ClaudeCodePayload
{
    public static HookEvent? Map(string? eventName, string agent, JsonElement root, string idempotencyKey)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;

        var name = !string.IsNullOrWhiteSpace(eventName) ? eventName : Text(root, "hook_event_name");
        var sessionId = Text(root, "session_id");
        if (string.IsNullOrWhiteSpace(name) || !SessionId.TryParse(sessionId, out _)) return null;

        var cwd = Text(root, "cwd");
        var tool = Text(root, "tool_name");
        return new HookEvent(
            name.Trim(),
            agent,
            sessionId!,
            cwd,
            idempotencyKey,
            Prompt: Text(root, "prompt"),
            ToolName: tool,
            ToolTarget: tool is null ? null : Target(tool, root, cwd),
            At: Text(root, "timestamp") is { } stamp
                && DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : null,
            Response: Text(root, "last_assistant_message"));
    }

    private static string? Target(string tool, JsonElement root, string? cwd)
    {
        if (!root.TryGetProperty("tool_input", out var input) || input.ValueKind != JsonValueKind.Object) return null;

        if (CapturePolicy.IsCommandTool(tool))
            return Text(input, "command");

        var path = Text(input, "file_path") ?? Text(input, "notebook_path") ?? Text(input, "path");
        return path is null ? null : Relative(path, cwd);
    }

    /// <summary>Caminho relativo à pasta de trabalho: mais legível e não expõe a estrutura de diretórios do usuário.</summary>
    private static string Relative(string path, string? cwd)
    {
        if (string.IsNullOrEmpty(cwd) || !Path.IsPathRooted(path)) return path;
        var relative = Path.GetRelativePath(cwd, path).Replace('\\', '/');
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
