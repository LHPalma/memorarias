using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Memorarias.Server.Remote;

public sealed record IssuedTokens(string AccessToken, string RefreshToken, TimeSpan ExpiresIn);

public sealed record RemoteAuthStatus(bool HasAccessCode, IReadOnlyList<(DateTimeOffset CreatedAt, DateTimeOffset LastRefreshAt)> Connections);

/// <summary>
/// Estado do login remoto em <c>~/.memorarias/remote-auth.json</c>: só hashes, nunca o código nem os tokens. O arquivo é relido a cada
/// operação, então <c>memorarias remote revoke</c> vale na hora, com o servidor no ar. Um arquivo de trava serializa servidor e CLI.
/// </summary>
public sealed class RemoteAuthStore(string file, TimeProvider clock)
{
    public static readonly TimeSpan AccessLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(60);

    /// <summary>Por quanto tempo o refresh token anterior ainda vale: cobre a resposta que se perdeu no caminho.</summary>
    public static readonly TimeSpan RotationGrace = TimeSpan.FromMinutes(1);

    public const int MaxConnections = 10;

    // Base32 de Crockford: sem I, L, O e U, que se confundem ao digitar.
    private const string CodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int CodeLength = 20; // 100 bits: um hash simples basta, não há o que adivinhar por força bruta

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Gera um código de acesso novo (o anterior deixa de valer). É a única vez em que ele aparece.</summary>
    public string NewAccessCode()
    {
        var code = RandomNumberGenerator.GetString(CodeAlphabet, CodeLength);
        Update(state => state.AccessCodeHash = Hash(code));
        return string.Join('-', code.Chunk(5).Select(part => new string(part)));
    }

    public bool MatchesAccessCode(string? presented)
    {
        if (string.IsNullOrWhiteSpace(presented) || presented.Length > 100) return false;
        var normalized = new string([.. presented.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)
            .Select(c => c switch { 'O' => '0', 'I' or 'L' => '1', _ => c })]);
        return Same(Read().AccessCodeHash, Hash(normalized));
    }

    /// <summary>Abre uma conexão nova, depois do login. Passando do limite, a que está há mais tempo sem uso cai.</summary>
    public IssuedTokens Open()
    {
        IssuedTokens? tokens = null;
        Update(state =>
        {
            var now = clock.GetUtcNow();
            var connection = new Connection { CreatedAt = now };
            tokens = Issue(connection, now);
            state.Connections.Add(connection);
            if (state.Connections.Count > MaxConnections)
                state.Connections = [.. state.Connections.OrderByDescending(c => c.LastRefreshAt).Take(MaxConnections)];
        });
        return tokens!;
    }

    /// <summary>
    /// Troca o refresh token por um par novo. Reapresentar um token já trocado, fora da tolerância, indica cópia: a conexão inteira cai.
    /// </summary>
    public IssuedTokens? Refresh(string? refreshToken)
    {
        if (string.IsNullOrEmpty(refreshToken)) return null;
        var hash = Hash(refreshToken);
        IssuedTokens? tokens = null;
        Update(state =>
        {
            var now = clock.GetUtcNow();
            if (state.Connections.Find(c => Same(c.RefreshHash, hash) || Same(c.PreviousRefreshHash, hash)) is not { } connection) return;

            var reused = !Same(connection.RefreshHash, hash) && now - connection.LastRefreshAt > RotationGrace;
            if (reused) state.Connections.Remove(connection);
            else tokens = Issue(connection, now);
        });
        return tokens;
    }

    public bool IsValidAccessToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        var hash = Hash(token);
        var now = clock.GetUtcNow();
        return Read().Connections.Any(c => c.AccessTokens.Any(a => a.ExpiresAt > now && Same(a.Hash, hash)));
    }

    /// <summary>Derruba todas as conexões. O código de acesso continua valendo para entrar de novo.</summary>
    public int RevokeAll()
    {
        var count = 0;
        Update(state =>
        {
            count = state.Connections.Count;
            state.Connections.Clear();
        });
        return count;
    }

    public RemoteAuthStatus Status()
    {
        var state = Read();
        var now = clock.GetUtcNow();
        return new RemoteAuthStatus(state.AccessCodeHash is not null,
            [.. state.Connections.Where(c => c.LastRefreshAt + RefreshLifetime > now).Select(c => (c.CreatedAt, c.LastRefreshAt))]);
    }

    private static IssuedTokens Issue(Connection connection, DateTimeOffset now)
    {
        var access = NewToken();
        var refresh = NewToken();
        connection.PreviousRefreshHash = connection.RefreshHash;
        connection.RefreshHash = Hash(refresh);
        connection.LastRefreshAt = now;
        // Os tokens de acesso anteriores seguem até vencer: pode haver uma chamada em andamento com eles.
        connection.AccessTokens.RemoveAll(a => a.ExpiresAt <= now);
        connection.AccessTokens.Add(new AccessToken { Hash = Hash(access), ExpiresAt = now + AccessLifetime });
        return new IssuedTokens(access, refresh, AccessLifetime);
    }

    internal static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool Same(string? stored, string hash) =>
        stored is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(stored), Encoding.ASCII.GetBytes(hash));

    private State Read()
    {
        using var _ = Lock();
        return Load();
    }

    private void Update(Action<State> change)
    {
        using var _ = Lock();
        var state = Load();
        var now = clock.GetUtcNow();
        state.Connections.RemoveAll(c => c.LastRefreshAt + RefreshLifetime <= now);
        change(state);

        var temporary = file + ".tmp";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options)) JsonSerializer.Serialize(stream, state, Json);
        File.Move(temporary, file, overwrite: true);
    }

    /// <summary>Arquivo ilegível não vira "sem configuração": lança, e ninguém entra.</summary>
    private State Load() => File.Exists(file) ? JsonSerializer.Deserialize<State>(File.ReadAllBytes(file)) ?? new State() : new State();

    private FileStream Lock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 200)
            {
                Thread.Sleep(10);
            }
        }
    }

    private sealed class State
    {
        public string? AccessCodeHash { get; set; }
        public List<Connection> Connections { get; set; } = [];
    }

    private sealed class Connection
    {
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastRefreshAt { get; set; }
        public string? RefreshHash { get; set; }
        public string? PreviousRefreshHash { get; set; }
        public List<AccessToken> AccessTokens { get; set; } = [];
    }

    private sealed class AccessToken
    {
        public string Hash { get; set; } = string.Empty;
        public DateTimeOffset ExpiresAt { get; set; }
    }
}
