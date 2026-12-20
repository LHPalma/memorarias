namespace Memorarias.Cli.Import;

public static class ImportPrinter
{
    public static void PrintPlan(ImportPlan plan, IReadOnlyList<string> skipped, TextWriter output)
    {
        foreach (var group in plan.Items.GroupBy(i => i.Workspace is null ? "global" : $"{i.Workspace}/{i.Kind}/{i.Project}"))
        {
            output.WriteLine($"{group.Key} ({group.Count()})");
            foreach (var item in group) output.WriteLine($"  {item.Path}  <-  {item.Source}");
        }

        Section(output, "Sem destino no mapa", plan.Unmapped);
        Section(output, "Conflitos", plan.Conflicts);
        Section(output, "Ignorados pelo mapa", plan.Ignored);
        Section(output, "Ignorados na leitura", skipped);
        output.WriteLine($"{plan.Items.Count} página(s) planejada(s).");
    }

    private static void Section(TextWriter output, string title, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return;
        output.WriteLine($"{title}:");
        foreach (var line in lines) output.WriteLine($"  {line}");
    }
}
