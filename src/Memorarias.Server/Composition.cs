using Memorarias.Application;
using Memorarias.Application.Search.Semantic;
using Memorarias.Application.Abstractions;
using Memorarias.Infrastructure.Embeddings;
using Memorarias.Infrastructure.Llm;
using Memorarias.Infrastructure.Sqlite;
using Memorarias.Infrastructure.Wiki;
using Memorarias.Infrastructure.Wiki.Scoping;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Memorarias.Server;

/// <summary>Composition root: liga as portas do Application às implementações da Infrastructure.</summary>
public static class Composition
{
    public static IServiceCollection AddMemorarias(this IServiceCollection services, MemorariasPaths paths)
    {
        paths.EnsureDirectories();

        services.AddSingleton(paths);
        services.AddSingleton(_ => new SqliteDatabase(paths.Database)); // o container descarta (Dispose) no fim
        services.AddSingleton<IMemoryIndex, SqliteMemoryIndex>();
        services.AddSingleton<IVectorIndex, SqliteVectorIndex>();
        services.AddSingleton<ISessionStore, SqliteSessionStore>();
        services.AddSingleton<IWikiStore>(_ => new MarkdownWikiStore(new WikiOptions(paths.Wiki)));
        services.AddSingleton<IScopeResolver>(new MarkerScopeResolver(paths.ScopeMapFile));
        services.TryAddSingleton<ILlmClient>(_ => LlmClientFactory.Create(Environment.GetEnvironmentVariable, LlmClientFactory.FindOnPath));

        // Busca semântica: desligada por padrão. Quando ligada, o modelo só é carregado no primeiro uso.
        var semantic = SemanticConfig.Read(Environment.GetEnvironmentVariable, paths.Home);
        services.AddSingleton(semantic);
        services.AddSingleton(semantic.Settings);
        services.AddSingleton<IEmbedder>(_ => semantic.Enabled ? new OnnxEmbedder(semantic.ModelDirectory) : new DisabledEmbedder());
        services.AddSingleton<SemanticSyncState>();
        services.AddHostedService<SemanticSyncService>();

        services.AddMemorariasApplication();
        return services;
    }
}
