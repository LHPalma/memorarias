using System.Text;
using System.Text.RegularExpressions;

namespace Memorarias.Domain.Security;

/// <summary>
/// Única porta de entrada para texto vindo de agentes ou ferramentas. Tudo que chega aqui é dado não confiável:
/// remove segredos óbvios, caracteres de controle e limita o tamanho antes de qualquer gravação.
/// </summary>
public static partial class Sanitizer
{
    public const string Redacted = "[REDACTED]";

    public static string Clean(string? text, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var normalized = StripControlCharacters(text);
        var redacted = RedactSecrets(normalized);

        return redacted.Length <= maxLength
            ? redacted
            : redacted[..maxLength].TrimEnd() + "\n[truncado]";
    }

    public static string RedactSecrets(string text)
    {
        var result = PrivateKeyBlock().Replace(text, Redacted);
        foreach (var pattern in TokenPatterns())
            result = pattern.Replace(result, Redacted);
        return AssignedSecret().Replace(result, m => $"{m.Groups["key"].Value}{m.Groups["sep"].Value}{Redacted}");
    }

    private static string StripControlCharacters(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\n' or '\t' || !char.IsControl(c))
                sb.Append(c);
            else if (c == '\r')
                continue;
        }
        return sb.ToString();
    }

    private static Regex[] TokenPatterns() => _tokenPatterns;

    private static readonly Regex[] _tokenPatterns =
    [
        new(@"\bsk-[A-Za-z0-9_\-]{16,}\b", RegexOptions.Compiled),
        new(@"\bgh[pousr]_[A-Za-z0-9]{20,}\b", RegexOptions.Compiled),
        new(@"\bgithub_pat_[A-Za-z0-9_]{20,}\b", RegexOptions.Compiled),
        new(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled),
        new(@"\bxox[abprs]-[A-Za-z0-9\-]{10,}\b", RegexOptions.Compiled),
        new(@"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\b", RegexOptions.Compiled),
        new(@"(?i)\bbearer\s+[A-Za-z0-9._~+/\-]{16,}=*", RegexOptions.Compiled),
    ];

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)")]
    private static partial Regex PrivateKeyBlock();

    [GeneratedRegex(@"(?i)(?<key>\b(?:password|passwd|senha|secret|api[_-]?key|token|connectionstring)\b""?)(?<sep>\s*[:=]\s*""?)(?<value>[^\s""',;]{4,})")]
    private static partial Regex AssignedSecret();
}
