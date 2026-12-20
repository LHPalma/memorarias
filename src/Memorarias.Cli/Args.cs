namespace Memorarias.Cli;

/// <summary>Leitor mínimo de argumentos: posicionais e <c>--chave valor</c>.</summary>
public sealed class Args
{
    private readonly Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _positional = [];

    public Args(IEnumerable<string> raw)
    {
        using var enumerator = raw.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var item = enumerator.Current;
            if (!item.StartsWith("--", StringComparison.Ordinal)) { _positional.Add(item); continue; }

            var name = item[2..];
            var eq = name.IndexOf('=');
            if (eq >= 0) _options[name[..eq]] = name[(eq + 1)..];
            else _options[name] = enumerator.MoveNext() ? enumerator.Current : string.Empty;
        }
    }

    public IReadOnlyList<string> Positional => _positional;

    public string? Option(string name) => _options.TryGetValue(name, out var value) ? value : null;
}
