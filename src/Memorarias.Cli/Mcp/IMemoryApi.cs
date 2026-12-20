using Memorarias.Server;

namespace Memorarias.Cli.Mcp;

public sealed record ApiHit(string Path, string Title, string Snippet);

public sealed record ApiPage(string Path, string Title);

public sealed record SearchResponse(string Scope, IReadOnlyList<ApiHit> Project, IReadOnlyList<ApiHit> Global);

public sealed record PageResponse(string Scope, string Path, string Title, string Body, IReadOnlyList<string> Tags, int Version);

public sealed record WriteResponse(string Scope, string Path, int Version, bool Changed);

public sealed record ListResponse(string Scope, IReadOnlyList<ApiPage> Pages);

/// <summary>O que o servidor MCP precisa do servidor local. A implementação HTTP mora no mesmo arquivo (única).</summary>
public interface IMemoryApi
{
    Task<SearchResponse> SearchAsync(string query, int? limit, CancellationToken ct);

    Task<PageResponse?> ReadAsync(string path, bool global, CancellationToken ct);

    Task<WriteResponse> WriteAsync(string path, string title, string body, string[]? tags, bool global, CancellationToken ct);

    Task<ListResponse> ListAsync(string? prefix, bool global, CancellationToken ct);
}

/// <summary>Chama a API do servidor local anexando o token e a pasta de trabalho do agente (que define o projeto).</summary>
public sealed class HttpMemoryApi(HttpClient http, MemorariasPaths paths, string workingDirectory) : IMemoryApi
{
    private readonly ServerClient _server = new(http, paths, TimeSpan.FromSeconds(15));

    public Task<SearchResponse> SearchAsync(string query, int? limit, CancellationToken ct) =>
        _server.PostAsync<SearchResponse>("/api/search", new { query, cwd = workingDirectory, limit }, ct)!;

    public async Task<PageResponse?> ReadAsync(string path, bool global, CancellationToken ct) =>
        await _server.PostAsync<PageResponse>("/api/read", new { path, scope = Scope(global), cwd = workingDirectory }, ct, notFoundIsNull: true);

    public Task<WriteResponse> WriteAsync(string path, string title, string body, string[]? tags, bool global, CancellationToken ct) =>
        _server.PostAsync<WriteResponse>("/api/write", new { path, title, body, tags, scope = Scope(global), cwd = workingDirectory }, ct)!;

    public Task<ListResponse> ListAsync(string? prefix, bool global, CancellationToken ct) =>
        _server.PostAsync<ListResponse>("/api/list", new { prefix, scope = Scope(global), cwd = workingDirectory }, ct)!;

    private static string Scope(bool global) => global ? MemoryApi.GlobalScope : MemoryApi.ProjectScope;
}
