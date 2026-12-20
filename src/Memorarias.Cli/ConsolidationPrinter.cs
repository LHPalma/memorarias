using Memorarias.Application.Consolidation;

namespace Memorarias.Cli;

internal static class ConsolidationPrinter
{
    /// <summary>Escreve o relatório e devolve o código de saída (1 se algum projeto falhou).</summary>
    public static int Print(ConsolidationReport report, TextWriter output)
    {
        if (report.Pending == 0)
        {
            output.WriteLine("Nada a consolidar: nenhuma sessão encerrada pendente.");
            return 0;
        }

        output.WriteLine($"LLM: {report.Provider}. Sessões pendentes lidas: {report.Pending}" +
                         (report.EmptySessions > 0 ? $" ({report.EmptySessions} sem conteúdo, só marcadas)." : "."));

        var failed = false;
        foreach (var scope in report.Scopes)
        {
            output.WriteLine();
            output.WriteLine($"[{scope.Scope}] {scope.Sessions} sessão(ões)");
            if (scope.Error is not null)
            {
                failed = true;
                output.WriteLine($"  FALHOU: {scope.Error}");
                output.WriteLine("  As sessões continuam pendentes; rode de novo depois.");
                continue;
            }
            if (scope.Pages.Count == 0) output.WriteLine("  Nada durável encontrado.");
            foreach (var page in scope.Pages)
            {
                output.WriteLine($"  {page.Action}: {page.Scope}/{page.Path} — {page.Title}");
                if (report.DryRun)
                    foreach (var line in page.Body.Split('\n')) output.WriteLine($"      {line}");
            }
            foreach (var note in scope.Notes ?? []) output.WriteLine($"  nota: {note}");
            foreach (var rejected in scope.Rejected)
                output.WriteLine($"  ignorada: {rejected.Path} ({rejected.Reason})");
            var lost = scope.Rejected.Count(r => r.Fixable);
            if (lost > 0)
            {
                failed = true;
                output.WriteLine($"  ATENÇÃO: {lost} página(s) com erro de forma não puderam ser gravadas nem depois da correção; o conteúdo delas foi descartado.");
            }
        }

        if (report.DryRun) output.WriteLine();
        if (report.DryRun) output.WriteLine("Simulação: nada foi gravado e as sessões continuam pendentes.");
        return failed ? 1 : 0;
    }
}
