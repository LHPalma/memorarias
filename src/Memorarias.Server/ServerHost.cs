using Memorarias.Application.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Threading.RateLimiting;

namespace Memorarias.Server;

public static class ServerHost
{
    /// <summary>Monta o servidor local. <paramref name="configure"/> existe para os testes trocarem o transporte.</summary>
    public static WebApplication Build(MemorariasPaths paths, int? port = null, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddMemorarias(paths);
        builder.Services.AddSingleton(AuthToken.LoadOrCreate(paths.AuthTokenFile));

        builder.Services.AddSingleton(SessionCheckpointOptions.Resolve());
        builder.Services.AddSingleton(new CaptureOptions(Responses: Environment.GetEnvironmentVariable(MemorariasPaths.CaptureResponsesVariable) != "0"));
        builder.Services.AddHostedService<SessionCheckpointService>();

        // Hooks nunca esperam em fila: servidor saturado responde 429 e o agente segue a vida.
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddConcurrencyLimiter(HookEndpoints.RateLimitPolicy, limiter =>
            {
                limiter.PermitLimit = 8;
                limiter.QueueLimit = 0;
                limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
            });
        });

        if (port is { } p)
        {
            builder.WebHost.UseUrls($"http://127.0.0.1:{p}"); // só a própria máquina
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = HookEndpoints.MaxBodyBytes);
        }

        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseRateLimiter();
        app.MapHookEndpoints();
        app.MapMemoryApi();
        return app;
    }
}
