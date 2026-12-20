namespace Memorarias.Domain.Pages;

/// <summary>
/// Caminho relativo de uma página dentro de um escopo (ex.: <c>decisions/usar-sqlite.md</c>).
/// É a única forma de um texto externo virar caminho em disco, então valida tudo aqui.
/// </summary>
public readonly record struct PagePath
{
    public const int MaxLength = 200;

    /// <summary>Nomes que só o sistema escreve: o mapa da pasta (<c>_index.md</c>) e o registro append-only (<c>_log.md</c>).</summary>
    public const string IndexFileName = "_index.md";

    public const string LogFileName = "_log.md";

    /// <summary>Pasta de cópias de documentos (SRS, ADRs) de um escopo: fica na wiki e no git, mas não é memória nem entra na busca.</summary>
    public const string RawDirectoryName = "raw";

    public string Value { get; }

    private PagePath(string value) => Value = value;

    public static PagePath Parse(string raw)
    {
        if (!TryParse(raw, out var path, out var error))
            throw new ArgumentException(error, nameof(raw));
        return path;
    }

    public static bool TryParse(string? raw, out PagePath path, out string error)
    {
        path = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw)) return Fail("caminho vazio", out error);
        if (raw.Length > MaxLength) return Fail($"caminho maior que {MaxLength} caracteres", out error);
        if (raw.Contains('\\')) return Fail("use '/' como separador", out error);
        if (raw.StartsWith('/')) return Fail("caminho absoluto não é permitido", out error);
        if (!raw.EndsWith(".md", StringComparison.Ordinal)) return Fail("a página precisa terminar em .md", out error);

        if (raw.StartsWith(RawDirectoryName + "/", StringComparison.OrdinalIgnoreCase))
            return Fail($"'{RawDirectoryName}/' é reservada para cópias de documentos, não para páginas", out error);

        foreach (var segment in raw.Split('/'))
        {
            if (segment.Length == 0) return Fail("segmento vazio", out error);
            if (segment.StartsWith('.')) return Fail("segmentos ocultos ou '..' não são permitidos", out error);
            foreach (var c in segment)
            {
                var ok = char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ';
                if (!ok || char.IsControl(c)) return Fail($"caractere inválido '{c}'", out error);
            }
        }

        path = new PagePath(raw);
        return true;
    }

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }

    /// <summary>Primeiro segmento: concepts, decisions, gotchas, procedures, sessions, _rules...</summary>
    public string Section => Value.Contains('/') ? Value[..Value.IndexOf('/')] : string.Empty;

    /// <summary>Arquivo gerado pelo sistema (índice ou registro): não é memória, não entra na busca e ninguém grava por cima.</summary>
    public bool IsGenerated => IsGeneratedName(Value);

    public static bool IsGeneratedName(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.Equals(IndexFileName, StringComparison.OrdinalIgnoreCase) || name.Equals(LogFileName, StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString() => Value;
}
