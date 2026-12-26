using System.Text.Json;
using Memorarias.Application.Abstractions;
using Memorarias.Infrastructure.Embeddings;
using Microsoft.ML.Tokenizers;

namespace Memorarias.Tests.Search;

public class EmbeddingsTests
{
    [Fact]
    public void Normalizar_divide_pela_media_e_deixa_norma_um()
    {
        var vector = OnnxEmbedder.Normalize([6f, 8f], tokens: 2);

        Assert.Equal(0.6f, vector[0], 5);
        Assert.Equal(0.8f, vector[1], 5);
    }

    [Fact]
    public void Vetor_zerado_continua_zerado_sem_dividir_por_zero()
    {
        Assert.All(OnnxEmbedder.Normalize([0f, 0f], tokens: 1), x => Assert.Equal(0f, x));
    }

    [Fact]
    public void Arquivos_ausentes_ou_com_tamanho_errado_contam_como_faltando()
    {
        using var dir = new TempDirectory();
        Assert.Equal(2, ModelFiles.Missing(dir.Path).Count);

        File.WriteAllBytes(Path.Combine(dir.Path, "tokenizer.json"), new byte[10]);

        Assert.Equal(["model.onnx", "tokenizer.json"], ModelFiles.Missing(dir.Path).Select(f => f.Name));
    }

    [Fact]
    public async Task Modelo_nao_instalado_vira_erro_que_diz_o_comando_para_baixar()
    {
        using var dir = new TempDirectory();
        using var embedder = new OnnxEmbedder(dir.Combine("modelo"));

        var error = await Assert.ThrowsAsync<EmbedderUnavailableException>(() => embedder.EmbedAsync("oi", EmbeddingKind.Query));

        Assert.Contains("memorarias semantic download", error.Message);
    }

    /// <summary>
    /// Confere o modelo de verdade contra tokens e vetores gerados em Python (tokenizers + onnxruntime). Só roda quando
    /// MEMORARIAS_TEST_MODEL_DIR aponta para uma pasta com model.onnx e tokenizer.json; sem isso passa sem fazer nada,
    /// porque o modelo tem ~470 MB e não vai para o repositório nem para o CI.
    /// </summary>
    [Fact]
    public async Task Modelo_real_gera_os_mesmos_tokens_e_vetores_da_referencia()
    {
        var directory = Environment.GetEnvironmentVariable("MEMORARIAS_TEST_MODEL_DIR");
        if (string.IsNullOrEmpty(directory) || ModelFiles.Missing(directory).Count > 0) return;

        using var embedder = new OnnxEmbedder(directory);
        using var tokenizerFile = File.OpenRead(Path.Combine(directory, "tokenizer.json"));
        var tokenizer = SentencePieceTokenizer.CreateFromTokenizerJson(tokenizerFile, true, true);

        var references = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Search", "e5-reference.json"))).RootElement;
        foreach (var reference in references.EnumerateArray())
        {
            var kind = reference.GetProperty("kind").GetString() == "query" ? EmbeddingKind.Query : EmbeddingKind.Passage;
            var text = reference.GetProperty("text").GetString()!;
            var expectedIds = reference.GetProperty("ids").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var expectedVector = reference.GetProperty("vec").EnumerateArray().Select(x => x.GetSingle()).ToArray();

            var prefix = kind == EmbeddingKind.Query ? "query: " : "passage: ";
            Assert.Equal(expectedIds, OnnxEmbedder.Tokenize(tokenizer, prefix + text));

            var vector = await embedder.EmbedAsync(text, kind);
            Assert.Equal(expectedVector.Length, vector.Length);
            var cosine = vector.Zip(expectedVector, (a, b) => (double)a * b).Sum();
            Assert.True(cosine > 0.9995, $"cosseno {cosine} para \"{text}\"");
            Assert.Equal(1.0, Math.Sqrt(vector.Sum(x => (double)x * x)), 4);
        }
    }

    [Fact]
    public void Textos_acima_de_512_tokens_sao_cortados_mantendo_o_fim_de_sentenca()
    {
        var directory = Environment.GetEnvironmentVariable("MEMORARIAS_TEST_MODEL_DIR");
        if (string.IsNullOrEmpty(directory) || ModelFiles.Missing(directory).Count > 0) return;

        using var tokenizerFile = File.OpenRead(Path.Combine(directory, "tokenizer.json"));
        var tokenizer = SentencePieceTokenizer.CreateFromTokenizerJson(tokenizerFile, true, true);

        var ids = OnnxEmbedder.Tokenize(tokenizer, "passage: " + string.Concat(Enumerable.Repeat("Linha longa de texto repetido. ", 200)));

        Assert.Equal(OnnxEmbedder.MaxTokens, ids.Length);
        Assert.Equal(0, ids[0]);
        Assert.Equal(2, ids[^1]);
    }
}
