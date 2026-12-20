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

    public static string CleanPrompt(string? prompt) => Sanitizer.Clean(prompt, PromptMaxLength).Trim();

    public static string CleanTarget(string? target) =>
        Sanitizer.Clean(target, TargetMaxLength).Replace('\n', ' ').Trim();
}
