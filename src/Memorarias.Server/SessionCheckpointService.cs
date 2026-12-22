using System.Globalization;
using Memorarias.Application.Sessions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Memorarias.Server;

/// <summary>De quanto em quanto tempo salvar as sessões abertas e quando considerar uma sessão parada como encerrada.</summary>
public sealed record SessionCheckpointOptions(TimeSpan? Interval, TimeSpan? IdleAfter)
{
    public const string IntervalVariable = "MEMORARIAS_CHECKPOINT_MINUTES";
    public const string IdleVariable = "MEMORARIAS_IDLE_MINUTES";
    public const int DefaultIntervalMinutes = 10;
    public const int DefaultIdleMinutes = 60;
    public const int MaxMinutes = 7 * 24 * 60;

    /// <summary>Zero desliga; valor inválido ou fora do limite vira o padrão.</summary>
    public static SessionCheckpointOptions Resolve(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        return new(Minutes(environment(IntervalVariable), DefaultIntervalMinutes), Minutes(environment(IdleVariable), DefaultIdleMinutes));
    }

    public string Describe() => (Interval, IdleAfter) switch
    {
        (null, _) => "salvamento periódico das sessões desligado",
        ({ } every, null) => $"sessões salvas a cada {every.TotalMinutes:0} min",
        ({ } every, { } idle) => $"sessões salvas a cada {every.TotalMinutes:0} min e encerradas após {idle.TotalMinutes:0} min sem atividade",
    };

    private static TimeSpan? Minutes(string? raw, int fallback)
    {
        var minutes = int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= MaxMinutes ? n : fallback;
        return minutes == 0 ? null : TimeSpan.FromMinutes(minutes);
    }
}

/// <summary>
/// O "hook por tempo" do memorarias. Os agentes só têm hooks por evento, então quem marca o tempo é o servidor, que já fica rodando.
/// A primeira rodada é na partida: recolhe o que ficou aberto quando o computador foi desligado.
/// </summary>
public sealed class SessionCheckpointService(
    CheckpointSessions checkpoint,
    SessionCheckpointOptions options,
    TimeProvider clock,
    ILogger<SessionCheckpointService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Interval is not { } interval) return;

        using var timer = new PeriodicTimer(interval, clock);
        try
        {
            do await RunOnceAsync(stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // servidor parando: o que faltou fica para a primeira rodada da próxima partida
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            var report = await checkpoint.ExecuteAsync(options.IdleAfter, ct);
            foreach (var failure in report.Failures)
                logger.LogWarning(failure.Error, "Não foi possível salvar a sessão {Session}; nova tentativa na próxima rodada.", failure.Session);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "O salvamento periódico das sessões falhou; nova tentativa na próxima rodada."); // nunca derruba o servidor
        }
    }
}
