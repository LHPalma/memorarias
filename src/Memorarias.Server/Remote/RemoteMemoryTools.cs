using System.ComponentModel;
using System.Text;
using Memorarias.Application.Abstractions;
using Memorarias.Application.Pages;
using Memorarias.Application.Search;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Memorarias.Server.Remote;

/// <summary>
/// Ferramentas do MCP remoto. Um chat não tem pasta de trabalho, então o escopo é um argumento, mas só vale um que já exista:
/// o modelo não cria projetos por engano de digitação.
/// </summary>
[McpServerToolType]
public sealed class RemoteReadTools(ListScopes scopes, SearchMemory search, ReadPage read, ListPages list)
{
    public const int MaxPageChars = 50_000;

    [McpServerTool(Name = "memory_list_scopes", Title = "Listar projetos e áreas", ReadOnly = true, OpenWorld = false)]
    [Description("Lista os escopos da memória (projetos, áreas e o perfil global) com o número de páginas. Use para descobrir o valor de 'scope' das outras ferramentas.")]
    public async Task<string> ListScopes(CancellationToken ct = default)
    {
        var all = await scopes.ExecuteAsync(ct);
        return all.Count == 0
            ? "A memória está vazia."
            : "Escopos:\n" + string.Join('\n', all.Select(s => $"- {ScopeNames.Of(s.Scope)}: {s.Pages} página(s)"));
    }

    [McpServerTool(Name = "memory_search", Title = "Buscar na memória", ReadOnly = true, OpenWorld = false)]
    [Description("Busca na memória de longo prazo do usuário: decisões, armadilhas, procedimentos, conceitos e preferências. Use quando a pergunta tocar em projetos, estudos ou preferências dele. O resultado é histórico: confirme antes de tratar como verdade atual.")]
    public async Task<string> Search(
        [Description("Palavras-chave do que procura (ex.: 'autenticação token')")] string query,
        [Description("Escopo, como 'pessoal/projetos/financarias' ou só 'financarias'. Vazio busca em todos")] string? scope = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new McpException("consulta vazia");

        var sb = new StringBuilder();
        if (string.IsNullOrWhiteSpace(scope))
        {
            Format(sb, "Todos os escopos", await search.ExecuteEverywhereAsync(query, 12, ct));
        }
        else
        {
            var resolved = await ScopeNames.ResolveAsync(scope, scopes, ct);
            var result = await search.ExecuteAsync(query, resolved, 8, ct);
            if (resolved.Kind == ScopeKind.Project) Format(sb, resolved.ToString(), result.ProjectHits);
            Format(sb, "Perfil global", result.GlobalHits);
        }
        return sb.Append("Para ler uma página inteira use memory_read_page com o escopo e o caminho.").ToString();
    }

    [McpServerTool(Name = "memory_read_page", Title = "Ler página", ReadOnly = true, OpenWorld = false)]
    [Description("Lê uma página da memória pelo escopo e caminho exatos, como aparecem em memory_search ou memory_list_pages.")]
    public async Task<string> ReadPage(
        [Description("Escopo da página, ou 'global' para o perfil")] string scope,
        [Description("Caminho, ex.: 'decisions/usar-sqlite.md'")] string path,
        CancellationToken ct = default)
    {
        var resolved = await ScopeNames.ResolveAsync(scope, scopes, ct);
        if (!PagePath.TryParse(path, out _, out var error)) throw new McpException(error);
        var page = await read.ExecuteAsync(resolved, path, ct)
            ?? throw new McpException($"página não encontrada em {ScopeNames.Of(resolved)}: {path}. Use memory_list_pages ou memory_search para achar o caminho.");

        var body = page.Body.Length > MaxPageChars ? page.Body[..MaxPageChars] + "\n[truncado]" : page.Body;
        return $"# {page.Title}\nescopo: {ScopeNames.Of(page.Scope)} | caminho: {page.Path.Value} | versão: {page.Version} | atualizada em {page.UpdatedAt:yyyy-MM-dd}"
            + (page.Tags.Count > 0 ? $" | tags: {string.Join(", ", page.Tags)}" : string.Empty)
            + $"\n\n{body}";
    }

    [McpServerTool(Name = "memory_list_pages", Title = "Listar páginas", ReadOnly = true, OpenWorld = false)]
    [Description("Lista até 100 páginas de um escopo, opcionalmente só as de uma pasta (decisions/, gotchas/, concepts/, procedures/, _rules/; no perfil global, profile/).")]
    public async Task<string> ListPages(
        [Description("Escopo, ou 'global' para o perfil")] string scope,
        [Description("Prefixo do caminho, como 'decisions/'. Vazio lista tudo")] string? prefix = null,
        CancellationToken ct = default)
    {
        var resolved = await ScopeNames.ResolveAsync(scope, scopes, ct);
        var pages = await list.ExecuteAsync(resolved, prefix, Memorarias.Application.Pages.ListPages.MaxLimit, ct);
        if (pages.Count == 0) return $"Nenhuma página em {ScopeNames.Of(resolved)}{(string.IsNullOrEmpty(prefix) ? "" : $" com prefixo {prefix}")}.";
        var more = pages.Count == Memorarias.Application.Pages.ListPages.MaxLimit ? "\n[pode haver mais: use um prefixo]" : string.Empty;
        return $"Páginas em {ScopeNames.Of(resolved)}:\n" + string.Join('\n', pages.Select(p => $"- {p.Path.Value}: {p.Title}")) + more;
    }

    private static void Format(StringBuilder sb, string title, IReadOnlyList<SearchHit> hits)
    {
        sb.Append(title).Append(": ").Append(hits.Count).Append(" resultado(s)\n");
        foreach (var hit in hits)
            sb.Append($"- [{ScopeNames.Of(hit.Scope)}] {hit.Path.Value} — {hit.Title}\n  {hit.Snippet.ReplaceLineEndings(" ")}\n");
        sb.Append('\n');
    }
}

/// <summary>Só é registrada com <c>MEMORARIAS_REMOTE_WRITE=on</c>. As travas são as mesmas da API local.</summary>
[McpServerToolType]
public sealed class RemoteWriteTools(ListScopes scopes, WritePage write)
{
    [McpServerTool(Name = "memory_write_page", Title = "Gravar página", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Guarda conhecimento durável: decisões e o porquê, armadilhas, procedimentos, conceitos. Escreva em decisions/, gotchas/, procedures/ ou concepts/. Use só quando o usuário pedir para guardar. Não guarde segredos. Reescrever o mesmo caminho substitui a página e cria uma nova versão.")]
    public async Task<string> WritePage(
        [Description("Escopo que já existe (veja memory_list_scopes). 'global' SOMENTE para preferências pessoais, em 'profile/'")] string scope,
        [Description("Caminho com seção e nome, ex.: 'decisions/usar-sqlite.md'")] string path,
        [Description("Título curto e específico")] string title,
        [Description("Conteúdo em markdown")] string body,
        [Description("Etiquetas opcionais")] string[]? tags = null,
        CancellationToken ct = default)
    {
        var resolved = await ScopeNames.ResolveAsync(scope, scopes, ct);
        if (!PagePath.TryParse(path, out var parsed, out var error)) throw new McpException(error);
        if (MemoryApi.WriteProblem(resolved, parsed) is { } problem) throw new McpException(problem);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(body)) throw new McpException("título e conteúdo são obrigatórios");

        var result = await write.ExecuteAsync(new WritePageCommand(resolved, path, title, body, tags), ct);
        return result.Changed
            ? $"Salvo: {result.Path.Value} (versão {result.Version}) em {ScopeNames.Of(resolved)}."
            : $"Sem mudanças: {result.Path.Value} já tinha esse conteúdo (versão {result.Version}).";
    }
}

/// <summary>Nome de escopo que o modelo informa: o completo (<c>pessoal/projetos/rugby</c>), só o final, se não houver dúvida, ou <c>global</c>.</summary>
internal static class ScopeNames
{
    private const string Global = "global";

    public static string Of(Scope scope) => scope.Kind == ScopeKind.Global ? Global : scope.ToString();

    public static async Task<Scope> ResolveAsync(string? name, ListScopes scopes, CancellationToken ct)
    {
        var wanted = (name ?? string.Empty).Trim().Trim('/').ToLowerInvariant();
        if (wanted == Global || wanted == Scope.Global.ToString()) return Scope.Global;

        var known = (await scopes.ExecuteAsync(ct)).Select(s => s.Scope).Where(s => s.Kind == ScopeKind.Project).ToList();
        if (known.Find(s => s.ToString() == wanted) is { } exact) return exact;

        var matches = known.Where(s => s.Project == wanted).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new McpException($"escopo desconhecido: '{name}'. Use memory_list_scopes para ver os que existem."),
            _ => throw new McpException($"'{name}' é ambíguo; use um destes: {string.Join(", ", matches)}"),
        };
    }
}
