using System.Globalization;
using Memorarias.Application.Search.Semantic;
using Memorarias.Infrastructure.Embeddings;

namespace Memorarias.Server;

/// <summary>
/// Configuração da busca semântica, lida do ambiente (como o LLM da consolidação). Desligada por padrão: a wiki tem dados pessoais,
/// então nada de modelo, download ou cálculo extra acontece sem <c>MEMORARIAS_SEMANTIC=on</c>.
/// </summary>
/// <param name="Enabled"><c>MEMORARIAS_SEMANTIC</c> = on, true, 1 ou sim.</param>
/// <param name="ModelDirectory"><c>MEMORARIAS_EMBED_MODEL_DIR</c>; padrão <c>~/.memorarias/models/multilingual-e5-small</c>.</param>
/// <param name="Settings"><c>MEMORARIAS_SEMANTIC_MIN</c> (cosseno mínimo, 0 a 1) e <c>MEMORARIAS_SEMANTIC_MARGIN</c> (distância máxima até o melhor, 0 a 1) ajustam os cortes dos resultados vetoriais.</param>
public sealed record SemanticConfig(bool Enabled, string ModelDirectory, SemanticSettings Settings)
{
    public static SemanticConfig Read(Func<string, string?> env, string home)
    {
        var enabled = env("MEMORARIAS_SEMANTIC")?.Trim().ToLowerInvariant() is "on" or "true" or "1" or "sim";
        var directory = env("MEMORARIAS_EMBED_MODEL_DIR")?.Trim() is { Length: > 0 } custom ? custom : ModelFiles.DefaultDirectory(home);

        var settings = SemanticSettings.Default;
        if (double.TryParse(env("MEMORARIAS_SEMANTIC_MIN"), NumberStyles.Float, CultureInfo.InvariantCulture, out var min) && min is >= 0 and <= 1)
            settings = settings with { MinScore = min };

        if (double.TryParse(env("MEMORARIAS_SEMANTIC_MARGIN"), NumberStyles.Float, CultureInfo.InvariantCulture, out var margin) && margin is >= 0 and <= 1)
            settings = settings with { RelativeMargin = margin };

        return new SemanticConfig(enabled, directory, settings);
    }
}
