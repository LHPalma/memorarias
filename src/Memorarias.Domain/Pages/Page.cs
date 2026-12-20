using System.Security.Cryptography;
using System.Text;
using Memorarias.Domain.Scopes;

namespace Memorarias.Domain.Pages;

/// <summary>Uma versão de uma página da wiki. A cada mudança de conteúdo nasce uma nova versão.</summary>
public sealed record Page
{
    public required Scope Scope { get; init; }
    public required PagePath Path { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public int Version { get; init; } = 1;
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Quebras de linha em LF e sem linhas em branco no fim: a forma que sobrevive ao ciclo gravar → reler.</summary>
    public static string NormalizeBody(string body) => body.Replace("\r\n", "\n").TrimEnd('\n');

    /// <summary>Hash do que importa para o conteúdo (título, corpo e tags). Igual = nada mudou.</summary>
    public string ContentHash
    {
        get
        {
            var material = $"{Title}\n{string.Join(',', Tags)}\n{NormalizeBody(Body)}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
        }
    }
}
