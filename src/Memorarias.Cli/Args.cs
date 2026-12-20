namespace Memorarias.Cli;

/// <summary>Leitor mínimo de argumentos: posicionais, <c>--chave valor</c>, <c>--chave=valor</c> e flags (<c>--dry-run</c>).</summary>
public sealed class Args
{
    private readonly Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _positional = [];

    public Args(IEnumerable<string> raw)
    {
        var items = raw.ToList();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!item.StartsWith("--", StringComparison.Ordinal)) { _positional.Add(item); continue; }

            var name = item[2..];
            var eq = name.IndexOf('=');
            if (eq >= 0) _options[name[..eq]] = name[(eq + 1)..];
            else if (i + 1 < items.Count && !items[i + 1].StartsWith("--", StringComparison.Ordinal)) _options[name] = items[++i];
            else _options[name] = string.Empty; // flag sem valor
        }
    }

    public IReadOnlyList<string> Positional => _positional;

    public string? Option(string name) => _options.TryGetValue(name, out var value) ? value : null;

    /// <summary>Flag presente (<c>--dry-run</c>) ou ligada explicitamente (<c>--dry-run=true</c>).</summary>
    public bool Flag(string name) =>
        _options.TryGetValue(name, out var value) && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
}
