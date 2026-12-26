using Memorarias.Application.Consolidation;
using Memorarias.Application.Indexing;
using Memorarias.Application.Pages;
using Memorarias.Application.Abstractions;
using Memorarias.Application.Search;
using Memorarias.Application.Search.Semantic;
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
        services.TryAddSingleton<IEmbedder, DisabledEmbedder>();
        services.TryAddSingleton(SemanticSettings.Default);
        services.AddSingleton<SemanticIndexer>();
        services.AddSingleton<SearchMemory>();
        services.AddSingleton<ReadPage>();
        services.AddSingleton<ListPages>();
        services.AddSingleton<ListScopes>();
        services.AddSingleton<Reindex>();
        services.AddSingleton<RebuildIndexes>();
        services.AddSingleton<EndSession>();
        services.AddSingleton<BuildSessionContext>();
        services.AddSingleton<IngestHookEvent>();
        services.AddSingleton<Consolidate>();
        return services;
    }
}
