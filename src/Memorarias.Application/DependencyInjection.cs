using Memorarias.Application.Consolidation;
using Memorarias.Application.Indexing;
using Memorarias.Application.Pages;
using Memorarias.Application.Search;
using Memorarias.Application.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Memorarias.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddMemorariasApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<WritePage>();
        services.AddSingleton<SearchMemory>();
        services.AddSingleton<ReadPage>();
        services.AddSingleton<ListPages>();
        services.AddSingleton<Reindex>();
        services.AddSingleton<RebuildIndexes>();
        services.AddSingleton<EndSession>();
        services.AddSingleton<CheckpointSessions>();
        services.AddSingleton<BuildSessionContext>();
        services.AddSingleton<IngestHookEvent>();
        services.AddSingleton<Consolidate>();
        return services;
    }
}
