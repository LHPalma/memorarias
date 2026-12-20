using System.Globalization;
using System.Text;
using System.Text.Json;
using Memorarias.Domain.Scopes;

namespace Memorarias.Domain.Pages;

/// <summary>
/// Formato em disco de uma página: frontmatter simples (<c>chave: valor</c>) seguido do corpo markdown.
/// Propositalmente pequeno, sem YAML completo: só o que a wiki precisa e legível no Obsidian.
/// </summary>
public static class PageDocument
{
    private const string Fence = "---";

    // Acentos e símbolos ficam legíveis no arquivo (e no Obsidian) em vez de virarem \u00E3.
    private static readonly JsonSerializerOptions ReadableJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Render(Page page)
    {
        var sb = new StringBuilder();
        sb.Append(Fence).Append('\n');
        sb.Append("title: ").Append(Quote(page.Title)).Append('\n');
        sb.Append("version: ").Append(page.Version.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("updated: ").Append(page.UpdatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append('\n');
        if (page.Tags.Count > 0)
            sb.Append("tags: [").Append(string.Join(", ", page.Tags)).Append("]\n");
        sb.Append(Fence).Append('\n').Append('\n');
        sb.Append(page.Body.Replace("\r\n", "\n").TrimEnd('\n')).Append('\n');
        return sb.ToString();
    }

    /// <summary>Lê uma página. Arquivos sem frontmatter (editados à mão no Obsidian) continuam válidos.</summary>
    public static Page Parse(Scope scope, PagePath path, string content, DateTimeOffset fallbackUpdatedAt)
    {
        var text = content.Replace("\r\n", "\n");
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var body = text;

        if (text.StartsWith(Fence + "\n", StringComparison.Ordinal))
        {
            var end = text.IndexOf("\n" + Fence, Fence.Length, StringComparison.Ordinal);
            if (end >= 0)
            {
                foreach (var line in text[(Fence.Length + 1)..end].Split('\n'))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    meta[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }

                var afterFence = end + 1 + Fence.Length;
                body = afterFence < text.Length ? text[afterFence..].TrimStart('\n') : string.Empty;
            }
        }

        var title = meta.TryGetValue("title", out var t) ? Unquote(t) : TitleFromPath(path);
        var version = meta.TryGetValue("version", out var v) && int.TryParse(v, out var n) && n > 0 ? n : 1;
        var updated = meta.TryGetValue("updated", out var u)
            && DateTimeOffset.TryParse(u, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : fallbackUpdatedAt;

        return new Page
        {
            Scope = scope,
            Path = path,
            Title = title,
            Body = body.TrimEnd('\n'),
            Tags = meta.TryGetValue("tags", out var tags) ? ParseTags(tags) : [],
            Version = version,
            UpdatedAt = updated,
        };
    }

    public static string TitleFromPath(PagePath path)
    {
        var name = path.Value[(path.Value.LastIndexOf('/') + 1)..];
        return name[..^3].Replace('-', ' ').Replace('_', ' ');
    }

    /// <summary>Tags viram slugs minúsculos; o que não for válido é descartado.</summary>
    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags) =>
        (tags ?? [])
            .Select(tag => new string(tag.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-'))
            .Where(tag => tag.Length is > 0 and <= 40)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

    private static IReadOnlyList<string> ParseTags(string raw) =>
        NormalizeTags(raw.Trim().TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.RemoveEmptyEntries));

    private static string Quote(string value) =>
        value.Length > 0 && value.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '/')
            && !value.StartsWith(' ') && !value.EndsWith(' ')
                ? value
                : JsonSerializer.Serialize(value, ReadableJson);

    private static string Unquote(string value) =>
        value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2
            ? JsonSerializer.Deserialize<string>(value) ?? value
            : value;
}
