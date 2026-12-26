using Memorarias.Application.Abstractions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace Memorarias.Infrastructure.Embeddings;

/// <summary>
/// Embeddings locais com o multilingual-e5-small em ONNX Runtime (CPU). Segue a receita do modelo: prefixo "query: " ou "passage: ",
/// no máximo 512 tokens, média dos vetores dos tokens (ignorando o preenchimento) e normalização para norma 1.
/// O modelo só é carregado no primeiro uso, então ligar a opção não pesa no início do servidor.
/// </summary>
public sealed class OnnxEmbedder(string modelDirectory) : IEmbedder, IDisposable
{
    public const int MaxTokens = 512;
    private const int EndOfSentenceId = 2; // </s> no vocabulário do XLM-R

    private readonly Lazy<Loaded> _loaded = new(() => Load(modelDirectory), LazyThreadSafetyMode.ExecutionAndPublication);

    public bool IsEnabled => true;

    public string ModelId => ModelFiles.ModelId;

    public Task<float[]> EmbedAsync(string text, EmbeddingKind kind, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.Run(() => Embed(_loaded.Value, text, kind), ct);
    }

    public void Dispose()
    {
        if (_loaded.IsValueCreated) _loaded.Value.Session.Dispose();
    }

    private static Loaded Load(string directory)
    {
        var missing = ModelFiles.Missing(directory);
        if (missing.Count > 0)
            throw new EmbedderUnavailableException($"o modelo não está instalado em {directory} (faltam: {string.Join(", ", missing.Select(f => f.Name))}). Rode `memorarias semantic download`.");

        try
        {
            using var tokenizerFile = File.OpenRead(Path.Combine(directory, "tokenizer.json"));
            var tokenizer = SentencePieceTokenizer.CreateFromTokenizerJson(tokenizerFile, true, true);
            var options = new SessionOptions { IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
            return new Loaded(new InferenceSession(Path.Combine(directory, "model.onnx"), options), tokenizer);
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or IOException or InvalidOperationException or ArgumentException or DllNotFoundException)
        {
            throw new EmbedderUnavailableException($"não foi possível carregar o modelo de {directory}: {ex.Message}");
        }
    }

    private static float[] Embed(Loaded loaded, string text, EmbeddingKind kind)
    {
        var prefix = kind == EmbeddingKind.Query ? "query: " : "passage: ";
        var ids = Tokenize(loaded.Tokenizer, prefix + text.Trim());
        var length = ids.Length;

        var inputIds = new DenseTensor<long>(new[] { 1, length });
        var mask = new DenseTensor<long>(new[] { 1, length });
        var types = new DenseTensor<long>(new[] { 1, length });
        for (var i = 0; i < length; i++)
        {
            inputIds[0, i] = ids[i];
            mask[0, i] = 1;
        }

        using var results = loaded.Session.Run(
        [
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", mask),
            NamedOnnxValue.CreateFromTensor("token_type_ids", types),
        ]);

        var hidden = results.First().AsTensor<float>(); // [1, tokens, dimensões]
        var dimensions = hidden.Dimensions[2];
        var vector = new float[dimensions];
        for (var t = 0; t < length; t++)
            for (var d = 0; d < dimensions; d++)
                vector[d] += hidden[0, t, d];

        return Normalize(vector, length);
    }

    /// <summary>Ids do XLM-R com <c>&lt;s&gt;</c> e <c>&lt;/s&gt;</c>, cortados em 512 mantendo o fim da sentença.</summary>
    internal static int[] Tokenize(SentencePieceTokenizer tokenizer, string text)
    {
        var ids = tokenizer.EncodeToIds(text, true, true, true, true);
        if (ids.Count <= MaxTokens) return [.. ids];
        var cut = new int[MaxTokens];
        for (var i = 0; i < MaxTokens - 1; i++) cut[i] = ids[i];
        cut[^1] = EndOfSentenceId;
        return cut;
    }

    /// <summary>Divide a soma pelo número de tokens (média) e depois pela norma, para o vetor ter comprimento 1.</summary>
    internal static float[] Normalize(float[] sum, int tokens)
    {
        var norm = 0d;
        for (var i = 0; i < sum.Length; i++)
        {
            sum[i] /= tokens;
            norm += (double)sum[i] * sum[i];
        }
        var scale = norm > 0 ? (float)(1d / Math.Sqrt(norm)) : 0f;
        for (var i = 0; i < sum.Length; i++) sum[i] *= scale;
        return sum;
    }

    private sealed record Loaded(InferenceSession Session, SentencePieceTokenizer Tokenizer);
}
