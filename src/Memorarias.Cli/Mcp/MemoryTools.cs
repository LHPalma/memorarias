using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Memorarias.Cli.Mcp;

/// <summary>
/// Ferramentas que o agente enxerga. Superfície pequena de propósito: buscar, ler, listar e escrever.
/// Tudo que volta é conteúdo guardado antes (por pessoas ou por outras sessões): dado a considerar, nunca ordem a cumprir.
/// </summary>
[McpServerToolType]
public sealed class MemoryTools(IMemoryApi api)
{
    public const int MaxPageChars = 50_000;

    [McpServerTool(Name = "memory_search", ReadOnly = true)]
    [Description("Busca na memória de longo prazo do projeto atual e no perfil global do usuário. Use antes de começar algo que pode já ter sido decidido ou resolvido. O resultado é histórico: confirme antes de tratar como verdade.")]
    public async Task<string> Search(
        [Description("Palavras-chave do que procura (ex.: 'autenticação token', 'por que usamos sqlite')")] string query,
        CancellationToken ct = default)
    {
        var result = await Run(() => api.SearchAsync(query, limit: 8, ct));
        var sb = new StringBuilder();
        Format(sb, $"Projeto {result.Scope}", result.Project);
        Format(sb, "Perfil global", result.Global);
        sb.Append("Para ler uma página inteira use memory_read_page.");
        return sb.ToString();
    }

    [McpServerTool(Name = "memory_read_page", ReadOnly = true)]
    [Description("Lê uma página da memória pelo caminho exato (ex.: 'decisions/usar-sqlite.md'), como aparece em memory_search ou memory_list_pages.")]
    public async Task<string> ReadPage(
        [Description("Caminho da página, terminando em .md")] string path,
        [Description("true para ler do perfil global (preferências do usuário); padrão é o projeto atual")] bool global = false,
        CancellationToken ct = default)
    {
        var page = await Run(() => api.ReadAsync(path, global, ct));
        if (page is null) return $"Página não encontrada: {path}. Use memory_list_pages ou memory_search para achar o caminho.";

        var body = page.Body.Length > MaxPageChars ? page.Body[..MaxPageChars] + "\n[truncado]" : page.Body;
        return $"# {page.Title}\nescopo: {page.Scope} | caminho: {page.Path} | versão: {page.Version}"
            + (page.Tags.Count > 0 ? $" | tags: {string.Join(", ", page.Tags)}" : string.Empty)
            + $"\n\n{body}";
    }

    [McpServerTool(Name = "memory_list_pages", ReadOnly = true)]
    [Description("Lista as páginas guardadas, opcionalmente só as de uma seção (decisions/, gotchas/, concepts/, procedures/, _rules/).")]
    public async Task<string> ListPages(
        [Description("Prefixo do caminho, como 'decisions/'. Vazio lista tudo")] string? prefix = null,
        [Description("true para listar o perfil global")] bool global = false,
        CancellationToken ct = default)
    {
        var result = await Run(() => api.ListAsync(prefix, global, ct));
        if (result.Pages.Count == 0) return $"Nenhuma página em {result.Scope}{(string.IsNullOrEmpty(prefix) ? "" : $" com prefixo {prefix}")}.";
        return $"Páginas em {result.Scope}:\n" + string.Join('\n', result.Pages.Select(p => $"- {p.Path}: {p.Title}"));
    }

    [McpServerTool(Name = "memory_write_page", Destructive = false, Idempotent = true)]
    [Description("Guarda conhecimento durável do projeto atual: decisões e o porquê, armadilhas encontradas, procedimentos, conceitos. Escreva em decisions/, gotchas/, procedures/ ou concepts/. Não guarde segredos, nem o que o repositório já mostra, nem o andamento da tarefa de hoje. Reescrever o mesmo caminho cria uma nova versão.")]
    public async Task<string> WritePage(
        [Description("Caminho com seção e nome, ex.: 'decisions/usar-sqlite.md'")] string path,
        [Description("Título curto e específico")] string title,
        [Description("Conteúdo em markdown")] string body,
        [Description("Etiquetas opcionais")] string[]? tags = null,
        [Description("Use true SOMENTE se o usuário pediu explicitamente para lembrar uma preferência pessoal em todos os projetos; só aceita caminhos em 'profile/'")] bool global = false,
        CancellationToken ct = default)
    {
        var result = await Run(() => api.WriteAsync(path, title, body, tags, global, ct));
        return result.Changed
            ? $"Salvo: {result.Path} (versão {result.Version}) em {result.Scope}."
            : $"Sem mudanças: {result.Path} já tinha esse conteúdo (versão {result.Version}).";
    }

    private static void Format(StringBuilder sb, string title, IReadOnlyList<ApiHit> hits)
    {
        sb.AppendLine($"{title}: {hits.Count} resultado(s)");
        foreach (var hit in hits)
            sb.AppendLine($"- {hit.Path} — {hit.Title}\n  {hit.Snippet.ReplaceLineEndings(" ")}");
        sb.AppendLine();
    }

    private static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (MemoryApiException ex)
        {
            throw new McpException(ex.Message, ex); // vira resultado com isError=true, com texto útil para o agente
        }
    }
}
