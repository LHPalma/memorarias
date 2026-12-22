using System.Text;

namespace Memorarias.Domain.Sessions;

/// <summary>Resumo de uma sessão montado por regras (sem LLM): o que foi pedido, o que foi tocado e o que foi executado.</summary>
public static class SessionDigest
{
    private const int MaxPrompts = 6;
    private const int MaxFiles = 25;
    private const int MaxCommands = 10;

    public static string Title(Session session) =>
        $"Sessão {session.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm} ({session.Agent})";

    public static string BuildPageBody(Session session, IReadOnlyList<Observation> observations)
    {
        var prompts = observations.Where(o => o.Kind == ObservationKind.UserPrompt).Select(o => o.Body).ToList();
        var tools = observations.Where(o => o.Kind == ObservationKind.ToolUse).ToList();
        var files = tools.Where(o => CapturePolicy.IsFileTool(o.Title)).Select(o => o.Body)
            .Where(b => b.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var commands = tools.Where(o => CapturePolicy.IsCommandTool(o.Title)).Select(o => o.Body)
            .Where(b => b.Length > 0).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Sessão `{session.Id}` do agente {session.Agent} em `{session.Scope}`.");
        sb.AppendLine($"Início: {session.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm}Z. Observações registradas: {observations.Count}.");

        Section(sb, "O que foi pedido", prompts.Take(MaxPrompts).Select(p => FirstLine(p, 240)), prompts.Count - MaxPrompts);
        Section(sb, "Arquivos alterados", files.Take(MaxFiles).Select(f => $"`{f}`"), files.Count - MaxFiles);
        Section(sb, "Comandos executados", commands.TakeLast(MaxCommands).Select(c => $"`{c}`"), commands.Count - MaxCommands);
        if (LastResponse(observations) is { } response) Section(sb, "Última resposta do agente", [response], 0);
        return sb.ToString().TrimEnd();
    }

    /// <summary>Texto curto do handoff. Sempre se apresenta como histórico a ser confirmado, nunca como instrução.</summary>
    public static string BuildHandoff(Session session, IReadOnlyList<Observation> observations)
    {
        var prompts = observations.Where(o => o.Kind == ObservationKind.UserPrompt).Select(o => FirstLine(o.Body, 200)).ToList();
        var files = observations.Where(o => o.Kind == ObservationKind.ToolUse && CapturePolicy.IsFileTool(o.Title))
            .Select(o => o.Body).Where(b => b.Length > 0).Distinct(StringComparer.Ordinal).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Sessão anterior ({session.Agent}, {session.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm}Z), página `sessions/{session.Id}.md`.");
        if (prompts.Count > 0)
        {
            sb.AppendLine("Último pedido: " + prompts[^1]);
            if (prompts.Count > 1) sb.AppendLine("Primeiro pedido: " + prompts[0]);
        }
        if (files.Count > 0)
            sb.AppendLine("Arquivos alterados: " + string.Join(", ", files.TakeLast(8).Select(f => $"`{f}`")));
        if (LastResponse(observations) is { } response)
            sb.AppendLine("Última resposta do agente (pode estar incompleta ou errada): " + FirstLine(response, 400));
        return sb.ToString().TrimEnd();
    }

    private static string? LastResponse(IReadOnlyList<Observation> observations) =>
        observations.LastOrDefault(o => o.Kind == ObservationKind.AssistantStop && o.Body.Length > 0)?.Body;

    private static void Section(StringBuilder sb, string heading, IEnumerable<string> items, int omitted)
    {
        var list = items.ToList();
        if (list.Count == 0) return;
        sb.AppendLine().AppendLine($"## {heading}").AppendLine();
        foreach (var item in list) sb.AppendLine($"- {item}");
        if (omitted > 0) sb.AppendLine($"- … e mais {omitted}");
    }

    private static string FirstLine(string text, int max)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length <= max ? line : line[..max].TrimEnd() + "…";
    }
}
