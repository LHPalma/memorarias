using Memorarias.Application.Abstractions;
using Memorarias.Application.Consolidation;
using Memorarias.Application.Indexing;
using Memorarias.Application.Pages;
using Memorarias.Application.Search;
using Memorarias.Application.Sessions;
using Memorarias.Infrastructure.Sqlite;
using Memorarias.Infrastructure.Wiki;
using Memorarias.Infrastructure.Wiki.Scoping;
using Microsoft.Extensions.Time.Testing;

namespace Memorarias.Tests;

/// <summary>Monta o sistema inteiro (wiki, SQLite e casos de uso) em uma pasta temporária.</summary>
public sealed class Harness : IDisposable
{
    public TempDirectory Dir { get; } = new();
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 20, 16, 0, 0, TimeSpan.Zero));
    public SqliteDatabase Database { get; }
    public MarkdownWikiStore Wiki { get; }
    public SqliteMemoryIndex Index { get; }
    public SqliteSessionStore Sessions { get; }
    public MarkerScopeResolver Scopes { get; } = new();
    public WritePage WritePage { get; }
    public SearchMemory Search { get; }
    public Reindex Reindex { get; }
    public RebuildIndexes Rebuild { get; }
    public EndSession EndSession { get; }
    public CheckpointSessions Checkpoint { get; }
    public BuildSessionContext Context { get; }
    public IngestHookEvent Ingest { get; }
    public FakeLlm Llm { get; } = new();
    public Consolidate Consolidate { get; }

    public Harness()
    {
        Wiki = new MarkdownWikiStore(new WikiOptions(Dir.Combine("wiki")));
        Database = new SqliteDatabase(Dir.Combine("db", "memory.sqlite"));
        Index = new SqliteMemoryIndex(Database);
        Sessions = new SqliteSessionStore(Database);
        WritePage = new WritePage(Wiki, Index, Clock);
        Search = new SearchMemory(Index);
        Reindex = new Reindex(Wiki, Index);
        Rebuild = new RebuildIndexes(Wiki, Clock);
        EndSession = new EndSession(Sessions, WritePage, Clock);
        Checkpoint = new CheckpointSessions(Sessions, EndSession, Clock);
        Context = new BuildSessionContext(Index, Sessions, Clock);
        Ingest = new IngestHookEvent(Sessions, Scopes, EndSession, Context, Clock);
        Consolidate = new Consolidate(Sessions, Index, WritePage, Llm, Clock, Wiki);
    }

    /// <summary>Cria uma pasta de projeto com o marcador .memorarias.toml e devolve o caminho.</summary>
    public string Project(string workspace, string project)
    {
        var dir = Dir.Combine("repos", project);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".memorarias.toml"), $"workspace = \"{workspace}\"\nproject = \"{project}\"\n");
        return dir;
    }

    private int _counter;

    public HookEvent Event(string name, string session, string cwd, string? prompt = null, string? tool = null, string? target = null, string? key = null) =>
        new(name, "claude-code", session, cwd, key ?? $"k{++_counter}", prompt, tool, target);

    public void Dispose()
    {
        Database.Dispose();
        Dir.Dispose();
    }
}

/// <summary>LLM de mentira: devolve o que o teste mandar e guarda os pedidos recebidos.</summary>
public sealed class FakeLlm : ILlmClient
{
    public List<LlmRequest> Requests { get; } = [];

    public Func<LlmRequest, string> Handler { get; set; } = _ => "{\"pages\":[]}";

    public string Name => "fake";

    public Task<string> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(Handler(request));
    }
}
