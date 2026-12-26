using System.Text;

namespace Memorarias.Application.Search.Semantic;

/// <summary>
/// Divide uma página em trechos que cabem no limite do modelo (512 tokens, uns 1.500 caracteres de português com folga).
/// Cada trecho leva o título, para que um parágrafo solto ainda saiba de que página é. Páginas enormes ficam limitadas aos
/// primeiros trechos: o texto completo continua achável pela busca textual.
/// </summary>
public static class PageChunker
{
    public const int DefaultMaxChars = 1200;
    public const int DefaultMaxChunks = 12;

    public static IReadOnlyList<string> Chunk(string title, string body, int maxChars = DefaultMaxChars, int maxChunks = DefaultMaxChunks)
    {
        var head = title.Trim();
        var budget = Math.Max(200, maxChars - head.Length - 2);
        var pieces = new List<string>();
        var current = new StringBuilder();

        foreach (var paragraph in body.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var part in Split(paragraph, budget))
            {
                if (current.Length > 0 && current.Length + part.Length + 2 > budget)
                {
                    pieces.Add(current.ToString());
                    current.Clear();
                }
                if (current.Length > 0) current.Append("\n\n");
                current.Append(part);
            }
            if (pieces.Count >= maxChunks) break;
        }
        if (current.Length > 0 && pieces.Count < maxChunks) pieces.Add(current.ToString());

        if (pieces.Count == 0) return [head.Length > 0 ? head : string.Empty];
        return [.. pieces.Take(maxChunks).Select(piece => head.Length > 0 ? $"{head}\n\n{piece}" : piece)];
    }

    /// <summary>Quebra um parágrafo maior que o limite em pedaços, preferindo cortar em espaço.</summary>
    private static IEnumerable<string> Split(string text, int budget)
    {
        while (text.Length > budget)
        {
            var cut = text.LastIndexOf(' ', budget - 1, Math.Min(budget, text.Length));
            if (cut < budget / 2) cut = budget;
            yield return text[..cut].TrimEnd();
            text = text[cut..].TrimStart();
        }
        if (text.Length > 0) yield return text;
    }
}
