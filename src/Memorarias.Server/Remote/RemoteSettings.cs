namespace Memorarias.Server.Remote;

/// <summary>
/// Configuração do MCP remoto (conector do Claude). Sem <c>MEMORARIAS_PUBLIC_URL</c> ele não existe: nenhuma porta extra é aberta.
/// </summary>
/// <param name="PublicUrl">Origem pública em HTTPS (a do túnel), sem barra no fim. É o emissor (issuer) do OAuth.</param>
/// <param name="Port">Porta local para onde o túnel aponta. É outra porta, para o túnel nunca alcançar /hook nem /api.</param>
/// <param name="AllowWrite">Liga a ferramenta de escrita. Desligada por padrão.</param>
public sealed record RemoteSettings(string PublicUrl, int Port, bool AllowWrite = false)
{
    public const string PublicUrlVariable = "MEMORARIAS_PUBLIC_URL";
    public const string PortVariable = "MEMORARIAS_REMOTE_PORT";
    public const string WriteVariable = "MEMORARIAS_REMOTE_WRITE";
    public const int DefaultPort = 47475;
    public const string McpPath = "/mcp";

    /// <summary>O endereço que se cola no Claude, e o "resource" do OAuth.</summary>
    public string McpUrl => PublicUrl + McpPath;

    /// <summary>Devolve null quando o remoto não foi pedido; lança <see cref="FormatException"/> se o endereço não serve.</summary>
    public static RemoteSettings? Read(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var raw = environment(PublicUrlVariable)?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)))
            throw new FormatException($"{PublicUrlVariable} deve ser um endereço https:// (recebi '{raw}')");
        if (url.AbsolutePath != "/" || url.Query.Length > 0 || url.Fragment.Length > 0 || url.UserInfo.Length > 0)
            throw new FormatException($"{PublicUrlVariable} deve ser só a origem, sem caminho: https://{url.Authority} (o {McpPath} é acrescentado sozinho)");
        if (url.Scheme == Uri.UriSchemeHttps && !url.IsDefaultPort)
            throw new FormatException($"{PublicUrlVariable} não pode ter porta: o Claude só conecta na 443");

        var port = int.TryParse(environment(PortVariable), out var parsed) && parsed is > 0 and < 65536 ? parsed : DefaultPort;
        var write = environment(WriteVariable)?.Trim().ToLowerInvariant() is "on" or "1" or "true";
        return new RemoteSettings(url.GetLeftPart(UriPartial.Authority), port, write);
    }
}
