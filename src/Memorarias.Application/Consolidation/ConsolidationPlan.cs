using System.Text.Json;
using System.Text.RegularExpressions;
using Memorarias.Domain.Pages;

namespace Memorarias.Application.Consolidation;

public enum PlannedScope
{
    Project,
    Global,
}

public sealed record PlannedPage(PlannedScope Scope, PagePath Path, string Title, string Body, IReadOnlyList<string> Tags);

public sealed record RejectedPage(string Path, string Reason);

public sealed record PlanResult(IReadOnlyList<PlannedPage> Accepted, IReadOnlyList<RejectedPage> Rejected);

/// <summary>A resposta do modelo não é o JSON esperado. Nada foi gravado e as sessões continuam pendentes.</summary>
public sealed class ConsolidationFormatException(string message) : Exception(message);

/// <summary>
/// Lê e valida a resposta do LLM. O texto do modelo é entrada não confiável (pode refletir instruções plantadas
/// nas sessões): só passam páginas nas seções permitidas, com nome simples e tamanho limitado.
/// </summary>
public static partial class ConsolidationPlanParser
{
    public const int MaxProjectPages = 8;
    public const int MaxGlobalPages = 2;
    public const int MaxBodyLength = 8_000;
    public const int MinBodyLength = 20;

    public static PlanResult Parse(string raw)
    {
        JsonElement pages;
        try
        {
            // Tolera texto antes/depois e cercas ```json: pega do primeiro '{' ao último '}'.
            var start = raw.IndexOf('{');
            var end = raw.LastIndexOf('}');
            if (start < 0 || end <= start) throw new ConsolidationFormatException("a resposta do modelo não contém JSON");

            using var doc = JsonDocument.Parse(raw[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("pages", out var found) || found.ValueKind != JsonValueKind.Array)
                throw new ConsolidationFormatException("o JSON do modelo não tem a lista \"pages\"");
            pages = found.Clone();
        }
        catch (JsonException ex)
        {
            throw new ConsolidationFormatException($"JSON inválido na resposta do modelo: {ex.Message}");
        }

        var accepted = new List<PlannedPage>();
        var rejected = new List<RejectedPage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in pages.EnumerateArray())
        {
            var path = Text(item, "path");
            if (item.ValueKind != JsonValueKind.Object) { rejected.Add(new("?", "item não é um objeto")); continue; }

            var scope = Text(item, "scope").ToLowerInvariant() switch
            {
                "" or "project" => PlannedScope.Project,
                "global" => PlannedScope.Global,
                _ => (PlannedScope?)null,
            };
            if (scope is null) { rejected.Add(new(path, "scope inválido")); continue; }

            var pattern = scope == PlannedScope.Global ? GlobalPath() : ProjectPath();
            if (!pattern.IsMatch(path) || !PagePath.TryParse(path, out var pagePath, out _))
            {
                rejected.Add(new(path, scope == PlannedScope.Global
                    ? "no escopo global só vale profile/nome-simples.md"
                    : "caminho fora de concepts/, decisions/, gotchas/ ou procedures/ (ou nome fora do padrão)"));
                continue;
            }
            if (!seen.Add($"{scope}:{path}")) { rejected.Add(new(path, "caminho repetido na resposta")); continue; }

            var title = Text(item, "title").ReplaceLineEndings(" ").Trim();
            var body = Text(item, "body").Trim();
            if (title.Length == 0) { rejected.Add(new(path, "sem título")); continue; }
            if (body.Length < MinBodyLength) { rejected.Add(new(path, "conteúdo curto demais")); continue; }
            if (body.Length > MaxBodyLength) { rejected.Add(new(path, $"conteúdo maior que {MaxBodyLength} caracteres")); continue; }

            var limit = scope == PlannedScope.Global ? MaxGlobalPages : MaxProjectPages;
            if (accepted.Count(a => a.Scope == scope) >= limit) { rejected.Add(new(path, $"mais de {limit} páginas {(scope == PlannedScope.Global ? "globais" : "de projeto")} na mesma rodada")); continue; }

            var tags = item.TryGetProperty("tags", out var tagArray) && tagArray.ValueKind == JsonValueKind.Array
                ? tagArray.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).Take(6).ToList()
                : [];
            accepted.Add(new PlannedPage(scope.Value, pagePath, title, body, tags));
        }

        return new PlanResult(accepted, rejected);
    }

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    [GeneratedRegex(@"^(concepts|decisions|gotchas|procedures)/[a-z0-9]+(-[a-z0-9]+)*\.md$")]
    private static partial Regex ProjectPath();

    [GeneratedRegex(@"^profile/[a-z0-9]+(-[a-z0-9]+)*\.md$")]
    private static partial Regex GlobalPath();
}
