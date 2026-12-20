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

/// <summary><c>Fixable</c>: o motivo é de forma (caminho, título, tamanho) e o modelo pode corrigir numa segunda tentativa.</summary>
public sealed record RejectedPage(string Path, string Reason, bool Fixable = false);

/// <summary>
/// <c>Repairs</c> lista os caminhos que o sistema corrigiu sozinho ("gotcha/x.md" → "gotchas/x.md").
/// <c>FixableItems</c> guarda o JSON original das páginas recusadas por erro de forma, para a segunda tentativa.
/// </summary>
public sealed record PlanResult(
    IReadOnlyList<PlannedPage> Accepted,
    IReadOnlyList<RejectedPage> Rejected,
    IReadOnlyList<string>? Repairs = null,
    IReadOnlyList<string>? FixableItems = null);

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
        var repairs = new List<string>();
        var fixable = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in pages.EnumerateArray())
        {
            var originalPath = Text(item, "path");
            var path = originalPath;
            if (item.ValueKind != JsonValueKind.Object) { rejected.Add(new("?", "item não é um objeto")); continue; }

            var scope = Text(item, "scope").ToLowerInvariant() switch
            {
                "" or "project" => PlannedScope.Project,
                "global" => PlannedScope.Global,
                _ => (PlannedScope?)null,
            };
            if (scope is null) { rejected.Add(new(path, "scope inválido")); continue; }

            var pattern = scope == PlannedScope.Global ? GlobalPath() : ProjectPath();
            if (!pattern.IsMatch(path))
            {
                var fixedPath = RepairPath(path, scope.Value);
                if (fixedPath is not null && pattern.IsMatch(fixedPath))
                {
                    repairs.Add($"{path} → {fixedPath}");
                    path = fixedPath;
                }
            }
            if (!pattern.IsMatch(path) || !PagePath.TryParse(path, out var pagePath, out _))
            {
                rejected.Add(new(originalPath, scope == PlannedScope.Global
                    ? "no escopo global só vale profile/nome-simples.md"
                    : "caminho fora de concepts/, decisions/, gotchas/ ou procedures/ (ou nome fora do padrão)", Fixable(item, fixable)));
                continue;
            }
            if (!seen.Add($"{scope}:{path}")) { rejected.Add(new(path, "caminho repetido na resposta")); continue; }

            var title = Text(item, "title").ReplaceLineEndings(" ").Trim();
            var body = Text(item, "body").Trim();
            if (title.Length == 0) { rejected.Add(new(path, "sem título", Fixable(item, fixable))); continue; }
            if (body.Length < MinBodyLength) { rejected.Add(new(path, "conteúdo curto demais")); continue; }
            if (body.Length > MaxBodyLength) { rejected.Add(new(path, $"conteúdo maior que {MaxBodyLength} caracteres", Fixable(item, fixable))); continue; }

            var limit = scope == PlannedScope.Global ? MaxGlobalPages : MaxProjectPages;
            if (accepted.Count(a => a.Scope == scope) >= limit) { rejected.Add(new(path, $"mais de {limit} páginas {(scope == PlannedScope.Global ? "globais" : "de projeto")} na mesma rodada")); continue; }

            var tags = item.TryGetProperty("tags", out var tagArray) && tagArray.ValueKind == JsonValueKind.Array
                ? tagArray.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).Take(6).ToList()
                : [];
            accepted.Add(new PlannedPage(scope.Value, pagePath, title, body, tags));
        }

        return new PlanResult(accepted, rejected, repairs, fixable);
    }

    private static readonly Dictionary<string, string> SectionAliases = new(StringComparer.Ordinal)
    {
        ["gotcha"] = "gotchas",
        ["armadilha"] = "gotchas",
        ["armadilhas"] = "gotchas",
        ["decision"] = "decisions",
        ["decisao"] = "decisions",
        ["decisoes"] = "decisions",
        ["procedure"] = "procedures",
        ["procedimento"] = "procedures",
        ["procedimentos"] = "procedures",
        ["concept"] = "concepts",
        ["conceito"] = "concepts",
        ["conceitos"] = "concepts",
        ["perfil"] = "profile",
    };

    private static readonly HashSet<string> Wrappers = new(StringComparer.Ordinal) { "project", "projeto", "global", "wiki" };

    /// <summary>
    /// Conserta só o que é erro de forma evidente: caixa, acento, seção no singular ou em português, "_" ou espaço no nome,
    /// falta de ".md", "./" na frente. Devolve null se o caminho não tem a forma seção/nome. Nunca troca de seção por palpite.
    /// </summary>
    public static string? RepairPath(string path, PlannedScope scope)
    {
        var text = path.Trim().Replace('\\', '/').Normalize(System.Text.NormalizationForm.FormD);
        text = new string(text.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray())
            .ToLowerInvariant();

        var parts = text.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(part => part != ".").ToList();
        if (parts.Count == 3 && Wrappers.Contains(parts[0])) parts.RemoveAt(0);
        if (parts.Count != 2) return null;

        var section = SectionAliases.GetValueOrDefault(parts[0], parts[0]);
        var name = parts[1].EndsWith(".md", StringComparison.Ordinal) ? parts[1][..^3] : parts[1];
        name = NameSeparators().Replace(name, "-").Trim('-');
        name = RepeatedDashes().Replace(name, "-");
        if (name.Length == 0) return null;

        var expected = scope == PlannedScope.Global ? "profile" : null;
        if (expected is not null ? section != expected : section is not ("concepts" or "decisions" or "gotchas" or "procedures")) return null;
        return $"{section}/{name}.md";
    }

    /// <summary>Guarda o item para a segunda tentativa e diz se ele entra nela (itens enormes não entram).</summary>
    private static bool Fixable(JsonElement item, List<string> fixable)
    {
        var raw = item.GetRawText();
        if (raw.Length > MaxBodyLength * 2) return false;
        fixable.Add(raw);
        return true;
    }

    [GeneratedRegex(@"[^a-z0-9-]+")]
    private static partial Regex NameSeparators();

    [GeneratedRegex(@"-{2,}")]
    private static partial Regex RepeatedDashes();

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    [GeneratedRegex(@"^(concepts|decisions|gotchas|procedures)/[a-z0-9]+(-[a-z0-9]+)*\.md$")]
    private static partial Regex ProjectPath();

    [GeneratedRegex(@"^profile/[a-z0-9]+(-[a-z0-9]+)*\.md$")]
    private static partial Regex GlobalPath();
}
