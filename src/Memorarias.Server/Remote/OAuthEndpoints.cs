using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memorarias.Server.Remote;

/// <summary>Marca as rotas que respondem sem token. Tudo que não tem esta marca exige login.</summary>
public sealed class PublicEndpoint;

/// <summary>
/// Servidor de autorização mínimo, para um único usuário: registro dinâmico (RFC 7591), código com PKCE S256 e refresh com rotação.
/// Os endereços de retorno são fixos (os do Claude), então o registro não guarda nada e o mesmo client_id serve para todos.
/// </summary>
public static class OAuthEndpoints
{
    public const string ClientId = "claude";
    public const string LoginRateLimit = "oauth-login";
    public const string ProtectedResourcePath = "/.well-known/oauth-protected-resource";

    private static readonly string[] AllowedRedirects =
        ["https://claude.ai/api/mcp/auth_callback", "https://claude.com/api/mcp/auth_callback"];

    public static void MapOAuth(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup(string.Empty).WithMetadata(new PublicEndpoint());

        foreach (var path in new[] { ProtectedResourcePath, ProtectedResourcePath + RemoteSettings.McpPath })
            routes.MapGet(path, (RemoteSettings settings) => Results.Json(new
            {
                resource = settings.McpUrl,
                authorization_servers = new[] { settings.PublicUrl },
                bearer_methods_supported = new[] { "header" },
                resource_name = "Memorarias",
            }));

        routes.MapGet("/.well-known/oauth-authorization-server", (RemoteSettings settings) => Results.Json(new
        {
            issuer = settings.PublicUrl,
            authorization_endpoint = settings.PublicUrl + "/oauth/authorize",
            token_endpoint = settings.PublicUrl + "/oauth/token",
            registration_endpoint = settings.PublicUrl + "/oauth/register",
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "none" },
            code_challenge_methods_supported = new[] { "S256" },
            authorization_response_iss_parameter_supported = true,
        }));

        routes.MapPost("/oauth/register", Register);
        routes.MapGet("/oauth/authorize", (HttpContext http, RemoteSettings settings) =>
            Validate(AuthorizeRequest.From(http.Request.Query.ToDictionary(p => p.Key, p => p.Value.ToString())), settings, out var request)
                ?? LoginPage.Render(http, request, settings));
        routes.MapPost("/oauth/authorize", Authorize).DisableAntiforgery().RequireRateLimiting(LoginRateLimit);
        routes.MapPost("/oauth/token", Token).DisableAntiforgery();
    }

    private static async Task<IResult> Register(HttpContext http, CancellationToken ct)
    {
        string[] redirects;
        try
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            redirects = body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("redirect_uris", out var uris) && uris.ValueKind == JsonValueKind.Array
                ? [.. uris.EnumerateArray().Where(u => u.ValueKind == JsonValueKind.String).Select(u => u.GetString()!)]
                : [];
        }
        catch (JsonException)
        {
            return Error("invalid_client_metadata", "JSON inválido");
        }

        var accepted = redirects.Intersect(AllowedRedirects, StringComparer.Ordinal).ToArray();
        if (accepted.Length == 0) return Error("invalid_redirect_uri", "só o endereço de retorno do Claude é aceito");

        return Results.Json(new
        {
            client_id = ClientId,
            client_name = "Claude",
            redirect_uris = accepted,
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none",
        }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> Authorize(HttpContext http, RemoteSettings settings, RemoteAuthStore store, AuthorizationCodes codes, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType) return Results.BadRequest();
        var form = await http.Request.ReadFormAsync(ct);
        if (Validate(AuthorizeRequest.From(form.ToDictionary(p => p.Key, p => p.Value.ToString())), settings, out var request) is { } invalid) return invalid;

        if (!store.MatchesAccessCode(form["access_code"]))
        {
            loggers.CreateLogger("Memorarias.Remote").LogWarning("Login remoto recusado: código de acesso errado.");
            return LoginPage.Render(http, request, settings, "Código de acesso incorreto.");
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.Redirect(request.Return(settings, ("code", codes.Create(request.RedirectUri, request.CodeChallenge))));
    }

    private static async Task<IResult> Token(HttpContext http, RemoteSettings settings, RemoteAuthStore store, AuthorizationCodes codes, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.HasFormContentType) return Error("invalid_request", "esperado application/x-www-form-urlencoded");
        var form = await http.Request.ReadFormAsync(ct);

        if (form["client_id"].ToString() is { Length: > 0 } client && client != ClientId)
            return Error("invalid_client", "client_id desconhecido");
        if (!IsOurResource(form["resource"], settings)) return Error("invalid_target", "resource não é deste servidor");

        IssuedTokens? tokens;
        switch (form["grant_type"].ToString())
        {
            case "authorization_code":
                tokens = codes.Redeem(form["code"].ToString(), form["redirect_uri"].ToString(), form["code_verifier"].ToString()) ? store.Open() : null;
                break;
            case "refresh_token":
                tokens = store.Refresh(form["refresh_token"].ToString());
                break;
            default:
                return Error("unsupported_grant_type", "use authorization_code ou refresh_token");
        }

        return tokens is null
            ? Error("invalid_grant", "código ou token inválido, vencido ou já usado")
            : Results.Json(new
            {
                access_token = tokens.AccessToken,
                token_type = "Bearer",
                expires_in = (int)tokens.ExpiresIn.TotalSeconds,
                refresh_token = tokens.RefreshToken,
            });
    }

    /// <summary>
    /// Cliente ou retorno errado: página de erro, nunca redirecionamento (seria um redirecionador aberto).
    /// O resto volta ao cliente como erro do OAuth. Devolve null quando o pedido é válido.
    /// </summary>
    private static IResult? Validate(AuthorizeRequest request, RemoteSettings settings, out AuthorizeRequest valid)
    {
        valid = request;
        if (request.ClientId != ClientId || !AllowedRedirects.Contains(request.RedirectUri, StringComparer.Ordinal))
            return Results.Text("Pedido de login inválido: cliente ou endereço de retorno desconhecido.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
        if (request.ResponseType != "code") return Results.Redirect(request.Return(settings, ("error", "unsupported_response_type")));
        if (request.CodeChallengeMethod != "S256" || request.CodeChallenge.Length != 43)
            return Results.Redirect(request.Return(settings, ("error", "invalid_request"), ("error_description", "PKCE S256 obrigatorio")));
        if (!IsOurResource(request.Resource, settings)) return Results.Redirect(request.Return(settings, ("error", "invalid_target")));
        return null;
    }

    private static bool IsOurResource(string? resource, RemoteSettings settings) =>
        string.IsNullOrEmpty(resource) || resource.TrimEnd('/') == settings.McpUrl || resource.TrimEnd('/') == settings.PublicUrl;

    private static JsonHttpResult<Dictionary<string, string>> Error(string code, string description) =>
        TypedResults.Json(new Dictionary<string, string> { ["error"] = code, ["error_description"] = description }, statusCode: StatusCodes.Status400BadRequest);
}

public sealed record AuthorizeRequest(string ClientId, string RedirectUri, string ResponseType, string CodeChallenge, string CodeChallengeMethod, string State, string Resource)
{
    public static AuthorizeRequest From(IReadOnlyDictionary<string, string> values)
    {
        return new AuthorizeRequest(Get("client_id"), Get("redirect_uri"), Get("response_type"), Get("code_challenge"), Get("code_challenge_method"), Get("state"), Get("resource"));
        string Get(string name) => values.GetValueOrDefault(name) ?? string.Empty;
    }

    public IEnumerable<(string Name, string Value)> Fields() =>
    [
        ("client_id", ClientId), ("redirect_uri", RedirectUri), ("response_type", ResponseType), ("code_challenge", CodeChallenge),
        ("code_challenge_method", CodeChallengeMethod), ("state", State), ("resource", Resource),
    ];

    /// <summary>Endereço de volta ao cliente. O <c>iss</c> (RFC 9207) diz a ele de qual servidor veio a resposta.</summary>
    public string Return(RemoteSettings settings, params (string Name, string Value)[] values)
    {
        var query = values.ToDictionary(v => v.Name, v => (string?)v.Value);
        query["iss"] = settings.PublicUrl;
        if (State.Length > 0) query["state"] = State;
        return QueryHelpers.AddQueryString(RedirectUri, query);
    }
}

/// <summary>Códigos de autorização: em memória, uso único, dois minutos de vida, presos ao retorno e ao desafio PKCE.</summary>
public sealed class AuthorizationCodes(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string RedirectUri, string Challenge, DateTimeOffset ExpiresAt)> _codes = [];

    public string Create(string redirectUri, string challenge)
    {
        var code = RemoteAuthStore.NewToken();
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            foreach (var expired in _codes.Where(c => c.Value.ExpiresAt <= now).Select(c => c.Key).ToList()) _codes.Remove(expired);
            _codes[code] = (redirectUri, challenge, now + Lifetime);
        }
        return code;
    }

    /// <summary>Consome o código mesmo quando a conferência falha: uma segunda tentativa nunca funciona.</summary>
    public bool Redeem(string code, string redirectUri, string verifier)
    {
        (string RedirectUri, string Challenge, DateTimeOffset ExpiresAt) entry;
        lock (_gate)
        {
            if (!_codes.Remove(code, out entry)) return false;
        }
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return entry.ExpiresAt > clock.GetUtcNow()
            && entry.RedirectUri == redirectUri
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(entry.Challenge));
    }
}

internal static class LoginPage
{
    private const string Style = """
        body{font:16px/1.5 system-ui,sans-serif;margin:0;background:#f5f5f2;color:#1d1d1b}
        main{max-width:24rem;margin:12vh auto;padding:0 1.25rem}
        h1{font-size:1.4rem;margin:0 0 .5rem}
        label{display:block;margin:1.5rem 0 .4rem;font-weight:600}
        input,button{box-sizing:border-box;width:100%;font:inherit;padding:.7rem;border-radius:.5rem}
        input{border:1px solid #8a8a83;background:#fff;color:inherit}
        button{margin-top:1rem;border:0;background:#1f5f4a;color:#fff;font-weight:600}
        .erro{color:#a3230f;font-weight:600}
        @media(prefers-color-scheme:dark){body{background:#1b1b19;color:#ecece6}input{background:#282825}.erro{color:#ff9d8a}button{background:#2f7d63}}
        """;

    // Conferido pelo hash, então nenhum outro estilo ou script roda na página.
    private static readonly string StyleHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Style)));

    public static IResult Render(HttpContext http, AuthorizeRequest request, RemoteSettings settings, string? error = null)
    {
        var headers = http.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XFrameOptions = "DENY";
        // Sem form-action de propósito: o navegador o aplica também aos redirecionamentos do formulário e travaria a volta ao Claude.
        headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'sha256-{StyleHash}'; frame-ancestors 'none'; base-uri 'none'";

        var encode = HtmlEncoder.Default;
        var hidden = string.Concat(request.Fields().Select(f => $"<input type=\"hidden\" name=\"{f.Name}\" value=\"{encode.Encode(f.Value)}\">"));
        var access = settings.AllowWrite ? "ler e gravar em toda a wiki" : "ler toda a wiki";
        var warning = error is null ? string.Empty : $"<p class=\"erro\" role=\"alert\">{encode.Encode(error)}</p>";
        var html = $"""
            <!DOCTYPE html>
            <html lang="pt-BR"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Entrar no Memorarias</title><style>{Style}</style></head>
            <body><main><h1>Conectar o Claude ao Memorarias</h1>
            <p>O Claude vai poder {access}, incluindo o perfil global. Depois de entrar, você volta para <strong>{encode.Encode(new Uri(request.RedirectUri).Host)}</strong>.</p>
            {warning}
            <form method="post" action="/oauth/authorize">{hidden}
            <label for="codigo">Código de acesso</label>
            <input id="codigo" name="access_code" type="password" autocomplete="current-password" autocapitalize="characters" required autofocus>
            <button type="submit">Permitir acesso</button></form></main></body></html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, error is null ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized);
    }
}
