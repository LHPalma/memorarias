namespace Memorarias.Domain.Sessions;

/// <summary>
/// Identificador de sessão vindo do agente. Vira nome de arquivo (<c>sessions/&lt;id&gt;.md</c>),
/// então só aceita letras, dígitos, '-' e '_' (UUIDs do Claude Code passam).
/// </summary>
public readonly record struct SessionId
{
    public const int MaxLength = 100;

    public string Value { get; }

    private SessionId(string value) => Value = value;

    public static SessionId Parse(string? raw) =>
        TryParse(raw, out var id) ? id : throw new ArgumentException("Identificador de sessão inválido.", nameof(raw));

    public static bool TryParse(string? raw, out SessionId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxLength) return false;
        foreach (var c in raw)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        id = new SessionId(raw);
        return true;
    }

    public override string ToString() => Value;
}
