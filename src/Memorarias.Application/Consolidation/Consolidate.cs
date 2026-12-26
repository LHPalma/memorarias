using Memorarias.Application.Abstractions;
using Memorarias.Application.Pages;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Sessions;

namespace Memorarias.Application.Consolidation;

public sealed record ConsolidatedPage(string Scope, string Path, string Title, string Body, string Action, int? Version);

public sealed record ScopeReport(
    string Scope,
    int Sessions,
    IReadOnlyList<ConsolidatedPage> Pages,
    IReadOnlyList<RejectedPage> Rejected,
    string? Error,
    IReadOnlyList<string>? Notes = null);

public sealed record ConsolidationReport(string Provider, bool DryRun, int Pending, int EmptySessions, IReadOnlyList<ScopeReport> Scopes);

/// <summary>Já existe uma consolidação em andamento (só uma por vez, para não duplicar chamadas ao LLM).</summary>
public sealed class ConsolidationBusyException() : Exception("já existe uma consolidação em andamento");

/// <summary>
/// Lê sessões encerradas ainda não consolidadas e pede ao LLM o conhecimento durável delas (decisões, armadilhas,
/// procedimentos, conceitos). Falha do LLM ou resposta inválida não grava nada e deixa as sessões pendentes.
/// </summary>
public sealed class Consolidate(ISessionStore sessions, IMemoryIndex index, WritePage pages, ILlmClient llm, TimeProvider clock, IWikiStore? wiki = null)
{
    public const int DefaultLimit = 10;
    public const int MaxLimit = 50;
    public const int SessionsCharBudget = 40_000;
    public const int ExistingPagesCharBudget = 20_000;
    public const int ProfileCharBudget = 6_000;
    public const int MaxFullPageChars = 4_000;
    public const int CatalogLimit = 200;

    private readonly SemaphoreSlim Running = new(1, 1);

    public async Task<ConsolidationReport> ExecuteAsync(int limit = DefaultLimit, bool dryRun = false, CancellationToken ct = default)
    {
        if (!await Running.WaitAsync(0, ct)) throw new ConsolidationBusyException();
        try
        {
            var pending = await sessions.GetPendingConsolidationAsync(Math.Clamp(limit, 1, MaxLimit), ct);
            var reports = new List<ScopeReport>();
            var empty = 0;

            foreach (var group in pending.GroupBy(s => s.Scope))
            {
                var report = await ConsolidateScopeAsync(group.Key, group.ToList(), dryRun, ct);
                empty += report.Empty;
                if (report.Report is not null) reports.Add(report.Report);
            }
            return new ConsolidationReport(llm.Name, dryRun, pending.Count, empty, reports);
        }
        finally
        {
            Running.Release();
        }
    }

    /// <summary>Uma linha no <c>_log.md</c> do escopo quando a consolidação mudou alguma página.</summary>
    private async Task LogAsync(Scope scope, int sessionCount, IReadOnlyList<ConsolidatedPage> written, CancellationToken ct)
    {
        var changed = written.Where(w => w.Action is "criada" or "atualizada").ToList();
        if (wiki is null || changed.Count == 0) return;

        var when = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
        var pagesText = string.Join(", ", changed.Take(5).Select(w => $"`{w.Path}`")) + (changed.Count > 5 ? $" e mais {changed.Count - 5}" : "");
        await wiki.AppendLogAsync(scope, $"{when} — consolidação de {sessionCount} sessão(ões): {changed.Count} página(s) ({pagesText})", ct);
        await wiki.CheckpointAsync("log: consolidação", ct);
    }

    private async Task<(ScopeReport? Report, int Empty)> ConsolidateScopeAsync(Scope scope, List<Session> candidates, bool dryRun, CancellationToken ct)
    {
        var blocks = new List<string>();
        var included = new List<Session>();
        var empty = new List<SessionId>();
        var used = 0;

        foreach (var session in candidates)
        {
            var observations = await sessions.GetObservationsAsync(session.Id, SessionDigest.MaxObservations, ct);
            // Sessão sem trabalho real não tem o que consolidar: só marcamos como vista.
            if (!observations.Any(o => o.Kind is ObservationKind.UserPrompt or ObservationKind.ToolUse)) { empty.Add(session.Id); continue; }

            var block = ConsolidationPrompt.SessionBlock(session, observations);
            if (included.Count > 0 && used + block.Length > SessionsCharBudget) break; // o resto fica para a próxima rodada
            blocks.Add(block);
            included.Add(session);
            used += block.Length;
        }

        if (!dryRun && empty.Count > 0) await sessions.MarkConsolidatedAsync(empty, clock.GetUtcNow(), ct);
        if (included.Count == 0) return (null, empty.Count);

        try
        {
            var projectShown = await ShowExistingAsync(scope, ExistingPagesCharBudget, ct);
            var profileShown = await ShowExistingAsync(Scope.Global, ProfileCharBudget, ct);

            var raw = await llm.CompleteAsync(new LlmRequest(
                ConsolidationPrompt.System,
                ConsolidationPrompt.BuildUser(scope.ToString(), projectShown, profileShown, blocks)), ct);
            var plan = ConsolidationPlanParser.Parse(raw);
            var notes = (plan.Repairs ?? []).Select(r => $"caminho corrigido: {r}").ToList();
            plan = await RetryFixableAsync(plan, notes, ct);

            var rejected = plan.Rejected.ToList();
            var written = new List<ConsolidatedPage>();
            var sources = included.Select(s => s.Id).ToList();

            foreach (var page in plan.Accepted)
            {
                var target = page.Scope == PlannedScope.Global ? Scope.Global : scope;
                var shown = page.Scope == PlannedScope.Global ? profileShown : projectShown;

                var current = await index.GetAsync(target, page.Path, ct);
                if (current is not null && !shown.Any(s => s.Full && s.Path.Equals(current.Path.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    // Reescrever uma página que o modelo não viu por inteiro apagaria conhecimento.
                    rejected.Add(new RejectedPage(page.Path.Value, "a página já existe e não foi mostrada por completo ao modelo"));
                    continue;
                }

                var previous = current is null ? [] : Strip(current.Body);
                var body = SourceFooter.Append(page.Body, previous, sources);
                var tags = page.Tags.Append("consolidado").ToList();

                if (dryRun)
                {
                    written.Add(new ConsolidatedPage(target.ToString(), page.Path.Value, page.Title, body, current is null ? "criar" : "atualizar", null));
                    continue;
                }

                var result = await pages.ExecuteAsync(new WritePageCommand(target, page.Path.Value, page.Title, body, tags), ct);
                written.Add(new ConsolidatedPage(target.ToString(), result.Path.Value, page.Title, body,
                    !result.Changed ? "sem mudança" : current is null ? "criada" : "atualizada", result.Version));
            }

            if (!dryRun)
            {
                await sessions.MarkConsolidatedAsync(sources, clock.GetUtcNow(), ct);
                await LogAsync(scope, sources.Count, written, ct);
            }

            return (new ScopeReport(scope.ToString(), included.Count, written, rejected, null, notes), empty.Count);
        }
        catch (LlmUnavailableException)
        {
            throw; // sem LLM configurado não adianta tentar os outros projetos
        }
        catch (Exception ex) when (ex is LlmException or ConsolidationFormatException or IOException)
        {
            return (new ScopeReport(scope.ToString(), included.Count, [], [], ex.Message), empty.Count);
        }

        static IReadOnlyList<string> Strip(string body)
        {
            SourceFooter.Strip(body, out var found);
            return found;
        }
    }

    /// <summary>
    /// Página recusada por erro de forma não some em silêncio: o modelo recebe os motivos e uma chance de corrigir.
    /// Falha nessa segunda chamada não derruba a rodada; as páginas boas da primeira ainda são gravadas.
    /// </summary>
    private async Task<PlanResult> RetryFixableAsync(PlanResult plan, List<string> notes, CancellationToken ct)
    {
        var items = plan.FixableItems ?? [];
        if (items.Count == 0) return plan;

        PlanResult second;
        try
        {
            var raw = await llm.CompleteAsync(new LlmRequest(ConsolidationPrompt.System, ConsolidationPrompt.BuildRetryUser(plan.Rejected, items)), ct);
            second = ConsolidationPlanParser.Parse(raw);
        }
        catch (Exception ex) when (ex is LlmException or ConsolidationFormatException)
        {
            notes.Add($"{items.Count} página(s) recusada(s) por erro de forma; a segunda tentativa falhou: {ex.Message}");
            return plan;
        }

        var accepted = plan.Accepted.ToList();
        var rejected = plan.Rejected.Where(r => !r.Fixable).ToList();
        var taken = new HashSet<string>(accepted.Select(a => $"{a.Scope}:{a.Path.Value}"), StringComparer.OrdinalIgnoreCase);
        var recovered = 0;

        foreach (var page in second.Accepted)
        {
            var limit = page.Scope == PlannedScope.Global ? ConsolidationPlanParser.MaxGlobalPages : ConsolidationPlanParser.MaxProjectPages;
            if (accepted.Count(a => a.Scope == page.Scope) >= limit) { rejected.Add(new RejectedPage(page.Path.Value, "limite de páginas da rodada")); continue; }
            if (!taken.Add($"{page.Scope}:{page.Path.Value}")) continue; // o modelo repetiu uma página que já tinha passado
            accepted.Add(page);
            recovered++;
        }
        rejected.AddRange(second.Rejected);

        notes.AddRange((second.Repairs ?? []).Select(r => $"caminho corrigido: {r}"));
        notes.Add($"{items.Count} página(s) recusada(s) por erro de forma; o modelo devolveu {recovered} corrigida(s) na segunda tentativa");
        return new PlanResult(accepted, rejected, plan.Repairs);
    }

    private async Task<IReadOnlyList<ShownPage>> ShowExistingAsync(Scope scope, int budget, CancellationToken ct)
    {
        var listed = await index.ListAsync(scope, string.Empty, CatalogLimit, ct);
        var result = new List<ShownPage>();
        var used = 0;

        foreach (var summary in listed.Where(p => !p.Path.Value.StartsWith("sessions/", StringComparison.OrdinalIgnoreCase)).OrderByDescending(p => p.UpdatedAt))
        {
            var page = await index.GetAsync(scope, summary.Path, ct);
            if (page is null) continue;

            var body = SourceFooter.Strip(page.Body, out _);
            var full = body.Length <= MaxFullPageChars && used + body.Length <= budget;
            if (full) used += body.Length;
            result.Add(new ShownPage(page.Path.Value, page.Title, full ? body : string.Empty, full));
        }
        return result;
    }
}
