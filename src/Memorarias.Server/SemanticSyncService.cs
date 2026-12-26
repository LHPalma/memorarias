using Memorarias.Application.Abstractions;
using Memorarias.Application.Search.Semantic;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Memorarias.Server;

/// <summary>Estado compartilhado da sincronização: a trava que impede duas rodadas ao mesmo tempo e o último erro, para o <c>status</c>.</summary>
public sealed class SemanticSyncState
{
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public string? LastError { get; set; }

    public DateTimeOffset? LastSyncAt { get; set; }
}

/// <summary>
/// Mantém os vetores em dia em segundo plano: na partida e de tempos em tempos calcula o que falta (páginas novas ou alteradas).
/// A escrita de páginas não espera por isso; até o vetor existir, a página já é achada pela busca textual.
/// </summary>
public sealed class SemanticSyncService(IEmbedder embedder, SemanticIndexer indexer, SemanticSyncState state, ILogger<SemanticSyncService> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!embedder.IsEnabled) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = Interval;
            try
            {
                await state.Gate.WaitAsync(stoppingToken);
                try
                {
                    SemanticSyncResult result;
                    do
                    {
                        result = await indexer.SyncAsync(ct: stoppingToken);
                    } while (result.PagesEmbedded > 0 && !stoppingToken.IsCancellationRequested);
                    state.LastError = null;
                    state.LastSyncAt = DateTimeOffset.UtcNow;
                }
                finally
                {
                    state.Gate.Release();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (EmbedderUnavailableException ex)
            {
                state.LastError = ex.Message;
                log.LogWarning("busca semântica parada: {Message}", ex.Message);
                delay = RetryAfterFailure;
            }
            catch (Exception ex)
            {
                state.LastError = ex.Message;
                log.LogError(ex, "falha ao sincronizar os vetores");
                delay = RetryAfterFailure;
            }

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
