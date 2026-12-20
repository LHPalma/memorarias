using Memorarias.Application.Indexing;
using Memorarias.Application.Pages;
using Memorarias.Application.Search;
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
        services.AddSingleton<Reindex>();
        return services;
    }
}
