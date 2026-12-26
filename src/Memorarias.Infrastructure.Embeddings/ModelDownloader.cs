namespace Memorarias.Infrastructure.Embeddings;

/// <summary>Baixa os arquivos do modelo para uma pasta. Retomável: o que já está completo é pulado, e cada arquivo só aparece inteiro.</summary>
public sealed class ModelDownloader(HttpClient http)
{
    public async Task DownloadAsync(string directory, Action<string>? report = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(directory);
        foreach (var file in ModelFiles.Missing(directory))
        {
            var target = Path.Combine(directory, file.Name);
            var partial = target + ".part";
            report?.Invoke($"baixando {file.Name} ({file.Size / 1_000_000} MB)...");

            using (var response = await http.GetAsync(new Uri(ModelFiles.Repository + file.RemotePath), HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var destination = File.Create(partial);
                await source.CopyToAsync(destination, ct);
            }

            var size = new FileInfo(partial).Length;
            if (size != file.Size)
            {
                File.Delete(partial);
                throw new InvalidDataException($"{file.Name} veio com {size} bytes, esperado {file.Size}. Tente de novo.");
            }
            File.Move(partial, target, overwrite: true);
        }
    }
}
