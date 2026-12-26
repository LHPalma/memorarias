using Memorarias.Domain.Security;

namespace Memorarias.Domain.Sessions;

/// <summary>
/// Decide o que vale guardar. Leituras e buscas são ruído (e podem vazar conteúdo de arquivos),
/// então só edições e comandos entram, sempre sanitizados e curtos.
/// </summary>
public static class CapturePolicy
{
    public const int PromptMaxLength = 2_000;
    public const int TargetMaxLength = 300;

    private static readonly HashSet<string> FileTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Edit", "Write", "MultiEdit", "NotebookEdit",
    };

    public static bool ShouldCaptureTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName)
        && (FileTools.Contains(toolName) || toolName.Equals("Bash", StringComparison.OrdinalIgnoreCase));

    public static bool IsFileTool(string toolName) => FileTools.Contains(toolName);

    /// <summary>Blocos que o agente põe na frente do pedido (lembretes e avisos de tarefa): não são o que a pessoa escreveu.</summary>
    private static readonly string[] InjectedTags = ["system-reminder", "task-notification"];

    /// <summary>
    /// Tira os blocos do agente do começo do pedido; no meio do texto a tag é da pessoa e fica. Um bloco sem fechamento
    /// (pedido já gravado e cortado) leva o resto junto. Vazio quer dizer que não houve pedido de ninguém.
    /// </summary>
    public static string StripInjected(string? prompt)
    {
        var text = (prompt ?? string.Empty).Trim();
        while (InjectedTags.FirstOrDefault(t => text.StartsWith($"<{t}>", StringComparison.OrdinalIgnoreCase)) is { } tag)
        {
            var close = $"</{tag}>";
            var end = text.IndexOf(close, StringComparison.OrdinalIgnoreCase);
            if (end < 0) return string.Empty;
            text = text[(end + close.Length)..].TrimStart();
        }

        return text;
    }

    // Os blocos saem antes do corte: um lembrete longo gastaria o limite e o pedido se perderia.
    public static string CleanPrompt(string? prompt) => Sanitizer.Clean(StripInjected(prompt), PromptMaxLength).Trim();

    public static string CleanTarget(string? target) =>
        Sanitizer.Clean(target, TargetMaxLength).Replace('\n', ' ').Trim();
}
