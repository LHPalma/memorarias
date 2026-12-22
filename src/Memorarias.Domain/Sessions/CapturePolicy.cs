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
    public const int ResponseMaxLength = 1_000;

    private static readonly HashSet<string> FileTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Edit", "Write", "MultiEdit", "NotebookEdit",
    };

    public static bool ShouldCaptureTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName)
        && (FileTools.Contains(toolName) || IsCommandTool(toolName));

    public static bool IsFileTool(string toolName) => FileTools.Contains(toolName);

    /// <summary>Ferramentas que rodam comandos: no Windows o Claude Code também tem a PowerShell.</summary>
    public static bool IsCommandTool(string toolName) =>
        toolName.Equals("Bash", StringComparison.OrdinalIgnoreCase) || toolName.Equals("PowerShell", StringComparison.OrdinalIgnoreCase);

    /// <summary>Resposta final do agente num turno, curta e numa linha só (não pode abrir títulos nem listas na página).</summary>
    public static string CleanResponse(string? response) =>
        string.Join(' ', Sanitizer.Clean(response, ResponseMaxLength).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string CleanPrompt(string? prompt) => Sanitizer.Clean(prompt, PromptMaxLength).Trim();

    public static string CleanTarget(string? target) =>
        Sanitizer.Clean(target, TargetMaxLength).Replace('\n', ' ').Trim();
}
