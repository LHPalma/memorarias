using System.Diagnostics;
using System.Text;

namespace Memorarias.Cli.Import;

/// <summary>De onde veio uma cópia de documentos. Melhor esforço: sem git ou sem repositório, só deixa de dizer a origem.</summary>
public static class GitOrigin
{
    public static string Describe(string repoDirectory, string relativePath, int files, DateTimeOffset now)
    {
        var text = new StringBuilder();
        text.AppendLine("Cópia de documentos. Não é memória: fica fora da busca e do contexto das sessões. O original, no repositório, é quem manda.");
        if (Run(repoDirectory, "remote", "get-url", "origin") is { Length: > 0 } remote) text.AppendLine($"Origem: {StripCredentials(remote)}");
        text.AppendLine($"Pasta: {relativePath}");
        if (Run(repoDirectory, "rev-parse", "--abbrev-ref", "HEAD") is { Length: > 0 } branch) text.AppendLine($"Ramo: {branch}");
        if (Run(repoDirectory, "log", "-1", "--format=%h (%cs)") is { Length: > 0 } head) text.AppendLine($"Commit do repositório: {head}");
        if (Run(repoDirectory, "log", "-1", "--format=%h (%cs)", "--", relativePath) is { Length: > 0 } last) text.AppendLine($"Última alteração nessa pasta: {last}");
        text.AppendLine($"Copiado em: {now:yyyy-MM-dd}");
        text.AppendLine($"Arquivos: {files}");
        return text.ToString();
    }

    /// <summary>Remote com usuário e senha (https://user:token@host/...) nunca vai para a wiki.</summary>
    public static string StripCredentials(string remote)
    {
        var value = remote.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
            value = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.ToString().TrimEnd('/');
        return value.EndsWith(".git", StringComparison.Ordinal) ? value[..^4] : value;
    }

    private static string? Run(string directory, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = directory };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEnd().Trim();
            if (!process.WaitForExit(5000)) { process.Kill(); return null; }
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
