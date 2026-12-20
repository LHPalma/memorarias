using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Memorarias.Server;

/// <summary>
/// Segredo local que os hooks mandam em <c>Authorization: Bearer</c>. Fica num arquivo só do usuário
/// (modo 0600 no Linux; no Windows vale a ACL da pasta do perfil). O servidor também só escuta em 127.0.0.1.
/// </summary>
public sealed class AuthToken(string value)
{
    public string Value { get; } = value;

    public bool Matches(string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return false;
        var expected = Encoding.UTF8.GetBytes(Value);
        var actual = Encoding.UTF8.GetBytes(presented);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public static AuthToken LoadOrCreate(string path)
    {
        if (TryRead(path, out var existing)) return new AuthToken(existing);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // nunca legível por outros, nem por um instante
            using var stream = new FileStream(path, options);
            stream.Write(Encoding.UTF8.GetBytes(token));
            return new AuthToken(token);
        }
        catch (IOException) when (TryRead(path, out var raced))
        {
            return new AuthToken(raced); // outro processo criou primeiro
        }
    }

    /// <summary>Só lê. Quem manda hooks nunca deve criar o segredo (isso é papel do <c>init</c> e do servidor).</summary>
    public static AuthToken? TryLoad(string path) => TryRead(path, out var token) ? new AuthToken(token) : null;

    private static bool TryRead(string path, out string token)
    {
        token = string.Empty;
        if (!File.Exists(path)) return false;
        token = File.ReadAllText(path).Trim();
        return token.Length >= 32;
    }
}
