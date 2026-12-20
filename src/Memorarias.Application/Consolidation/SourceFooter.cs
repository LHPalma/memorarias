using System.Text;
using System.Text.RegularExpressions;
using Memorarias.Domain.Sessions;

namespace Memorarias.Application.Consolidation;

/// <summary>
/// Rodapé "> Fontes: ..." das páginas consolidadas: diz de quais sessões o conhecimento veio.
/// O sistema (não o LLM) escreve e mantém esta linha, então ela é removida antes de mostrar a página ao modelo.
/// </summary>
public static partial class SourceFooter
{
    public const string Marker = "> Fontes:";
    public const int MaxSources = 20;

    public static string Strip(string body, out IReadOnlyList<string> sources)
    {
        var lines = body.TrimEnd().Split('\n').ToList();
        var ids = new List<string>();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (lines[i].Trim().Length == 0) continue;
            if (!lines[i].StartsWith(Marker, StringComparison.Ordinal)) break;
            ids.InsertRange(0, SessionRef().Matches(lines[i]).Select(m => m.Groups["id"].Value));
            lines.RemoveRange(i, lines.Count - i);
            break;
        }
        sources = ids;
        return string.Join('\n', lines).TrimEnd();
    }

    /// <summary>Tira qualquer rodapé que o modelo tenha escrito por conta própria e anexa o do sistema (antigas + novas fontes).</summary>
    public static string Append(string body, IEnumerable<string> previous, IEnumerable<SessionId> added)
    {
        var clean = Strip(body, out _);
        var all = previous.Concat(added.Select(a => a.Value))
            .Distinct(StringComparer.Ordinal).TakeLast(MaxSources).ToList();
        if (all.Count == 0) return clean;

        var sb = new StringBuilder(clean).Append("\n\n"); // \n fixo: o texto das páginas é sempre LF
        sb.Append(Marker).Append(' ').Append(string.Join(", ", all.Select(id => $"sessions/{id}.md")));
        return sb.ToString();
    }

    [GeneratedRegex(@"sessions/(?<id>[^,\s]+?)\.md")]
    private static partial Regex SessionRef();
}
