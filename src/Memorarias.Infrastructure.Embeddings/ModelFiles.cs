namespace Memorarias.Infrastructure.Embeddings;

/// <summary>Um arquivo do modelo: nome local, caminho no repositório do modelo e tamanho esperado em bytes.</summary>
public sealed record ModelFile(string Name, string RemotePath, long Size);

/// <summary>
/// O modelo usado: <c>intfloat/multilingual-e5-small</c> (licença MIT, 100 idiomas, vetores de 384 dimensões), em ONNX.
/// Só dois arquivos são necessários: o grafo (float32, ~470 MB) e o <c>tokenizer.json</c>. O download é explícito
/// (<c>memorarias semantic download</c>); nada sai da máquina além desse download, e a busca roda toda localmente.
/// </summary>
public static class ModelFiles
{
    public const string ModelId = "multilingual-e5-small";
    public const string Repository = "https://huggingface.co/intfloat/multilingual-e5-small/resolve/main/";

    public static IReadOnlyList<ModelFile> Required { get; } =
    [
        new("model.onnx", "onnx/model.onnx", 470_268_510),
        new("tokenizer.json", "onnx/tokenizer.json", 17_082_730),
    ];

    public static string DefaultDirectory(string home) => Path.Combine(home, "models", ModelId);

    /// <summary>Arquivos que faltam (ou com tamanho diferente do esperado) na pasta.</summary>
    public static IReadOnlyList<ModelFile> Missing(string directory) =>
        [.. Required.Where(file =>
        {
            var path = Path.Combine(directory, file.Name);
            return !File.Exists(path) || new FileInfo(path).Length != file.Size;
        })];
}
