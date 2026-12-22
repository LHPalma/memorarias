using System.Text;

namespace Memorarias.Domain.Sessions;

/// <summary>Resumo de uma sessão montado por regras (sem LLM): o que foi pedido, o que foi tocado e o que foi executado.</summary>
public static class SessionDigest
{
    /// <summary>Quantas observações de uma sessão se leem para resumi-la (o teto do store).</summary>
    public const int MaxObservations = 10_000;

    // Numa sessão longa o começo diz a que ela veio e o fim diz onde parou: os pedidos do meio são os que saem.
    private const int FirstPrompts = 3;
    private const int LastPrompts = 12;
    private const int MaxFiles = 25;
    private const int MaxCommands = 10;

    public static string Title(Session session) =>
        $"Sessão {session.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm} ({session.Agent})";

    public static string BuildPageBody(Session session, IReadOnlyList<Observation> observations)
    {
        var prompts = Prompts(observations);
        var tools = observations.Where(o => o.Kind == ObservationKind.ToolUse).ToList();
        var files = Files(observations);
        var commands = tools.Where(o => o.Title.Equals("Bash", StringComparison.OrdinalIgnoreCase)).Select(o => o.Body)
            .Where(b => b.Length > 0).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Sessão `{session.Id}` do agente {session.Agent} em `{session.Scope}`.");
        sb.AppendLine($"Início: {session.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm}Z. Observações registradas: {observations.Count}.");

        Section(sb, "O que foi pedido", Ends(prompts.Select(p => FirstLine(p, 240)).ToList(), FirstPrompts, LastPrompts), 0);
        Section(sb, "Arquivos alterados", files.TakeLast(MaxFiles).Select(f => $"`{f}`"), files.Count - MaxFiles);
        Section(sb, "Comandos executados", commands.TakeLast(MaxCommands).Select(c => $"`{c}`"), commands.Count - MaxCommands);
        return sb.ToString().TrimEnd();
    }

    /// <summary>Texto curto do handoff. Sempre se apresenta como histórico a ser confirmado, nunca como instrução.</summary>
    public static string BuildHandoff(Session session, IReadOnlyList<Observation> observations)
    {
        var prompts = Prompts(observations).Select(p => FirstLine(p, 200)).ToList();
        var files = Files(observations);

        var sb = new StringBuilder();
        sb.AppendLine($"Sessão anterior ({session.Agent}, {session.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm}Z), página `sessions/{session.Id}.md`.");
        if (prompts.Count > 0)
        {
            sb.AppendLine("Último pedido: " + prompts[^1]);
            if (prompts.Count > 1) sb.AppendLine("Primeiro pedido: " + prompts[0]);
        }
        if (files.Count > 0)
            sb.AppendLine("Arquivos alterados: " + string.Join(", ", files.TakeLast(8).Select(f => $"`{f}`")));
        return sb.ToString().TrimEnd();
    }

    /// <summary>Os arquivos alterados, sem repetir, do mexido há mais tempo ao mexido por último.</summary>
    public static List<string> Files(IReadOnlyList<Observation> observations) =>
        observations.Where(o => o.Kind == ObservationKind.ToolUse && CapturePolicy.IsFileTool(o.Title) && o.Body.Length > 0)
            .Select(o => o.Body).Reverse().Distinct(StringComparer.Ordinal).Reverse().ToList();

    /// <summary>Os primeiros e os últimos itens, com a contagem do que saiu do meio.</summary>
    public static IReadOnlyList<string> Ends(IReadOnlyList<string> items, int first, int last) =>
        items.Count <= first + last
            ? items
            : [.. items.Take(first), $"… {items.Count - first - last} no meio", .. items.TakeLast(last)];

    // Sessões gravadas antes da captura tirar os blocos do agente ainda os têm no banco.
    private static List<string> Prompts(IReadOnlyList<Observation> observations) =>
        observations.Where(o => o.Kind == ObservationKind.UserPrompt)
            .Select(o => CapturePolicy.StripInjected(o.Body)).Where(p => p.Length > 0).ToList();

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
