using System.Diagnostics;
using System.Text;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Security;

namespace Memorarias.Infrastructure.Llm;

/// <summary>
/// Usa o próprio Claude Code instalado (<c>claude -p</c>), com o login que o usuário já tem. Sem ferramentas,
/// sem sessão salva e, importante, com os hooks do memorarias desligados para a chamada não virar uma sessão capturada.
/// </summary>
public sealed class ClaudeCliClient(string executable, string? model = null, TimeSpan? timeout = null) : ILlmClient
{
    public const string DisableHooksVariable = "MEMORARIAS_DISABLE_HOOKS";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    public string Name => "claude-cli";

    public async Task<string> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        // Pasta neutra: sem CLAUDE.md nem .mcp.json de nenhum projeto.
        var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "memorarias-llm", Guid.NewGuid().ToString("N")));
        var systemFile = Path.Combine(work.FullName, "system.txt");
        try
        {
            await File.WriteAllTextAsync(systemFile, request.System, new UTF8Encoding(false), ct);

            var start = new ProcessStartInfo
            {
                WorkingDirectory = work.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            ApplyExecutable(start, executable);
            foreach (var arg in new[]
                     {
                         "-p", "--output-format", "text", "--tools", string.Empty, "--no-session-persistence",
                         "--disable-slash-commands", "--strict-mcp-config", "--system-prompt-file", systemFile,
                     })
                start.ArgumentList.Add(arg);
            if (!string.IsNullOrWhiteSpace(model)) { start.ArgumentList.Add("--model"); start.ArgumentList.Add(model); }
            start.Environment[DisableHooksVariable] = "1";

            using var process = new Process { StartInfo = start };
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
            {
                throw new LlmUnavailableException($"não consegui executar '{executable}'. Instale o Claude Code ou use MEMORARIAS_LLM=anthropic com ANTHROPIC_API_KEY.");
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout ?? DefaultTimeout);
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var error = process.StandardError.ReadToEndAsync(limit.Token);
                try
                {
                    await process.StandardInput.WriteAsync(request.User.AsMemory(), limit.Token);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // o processo saiu antes de ler tudo; o código de saída e o stderr explicam abaixo
                }

                await process.WaitForExitAsync(limit.Token);
                var text = (await output).Trim();
                if (process.ExitCode != 0)
                {
                    var detail = Short(await error, text);
                    throw new LlmException($"o claude terminou com código {process.ExitCode}: {detail}{AuthHint(detail)}");
                }
                if (text.Length == 0) throw new LlmException("o claude respondeu sem texto.");
                return text;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new LlmException($"o claude demorou mais de {(timeout ?? DefaultTimeout).TotalSeconds:0} s e foi interrompido.");
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* já saiu */ }
                }
            }
        }
        finally
        {
            try { work.Delete(recursive: true); } catch (IOException) { /* lixo em temp não derruba a rodada */ }
        }
    }

    /// <summary>No Windows, instalações por npm deixam um <c>claude.cmd</c>, que só roda através do cmd.exe.</summary>
    private static void ApplyExecutable(ProcessStartInfo start, string path)
    {
        if (OperatingSystem.IsWindows() && path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            start.FileName = "cmd.exe";
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add(path);
        }
        else
        {
            start.FileName = path;
        }
    }

    /// <summary>Login expirado é a falha mais comum do <c>claude -p</c> sem navegador: diz como checar e como evitar.</summary>
    private static string AuthHint(string detail) =>
        detail.Contains("401", StringComparison.Ordinal) || detail.Contains("authenticat", StringComparison.OrdinalIgnoreCase)
            ? " Dica: confira o login com `claude auth status --text`; para uso sem navegador gere um token com `claude setup-token` e defina CLAUDE_CODE_OAUTH_TOKEN no terminal em que roda `memorarias serve`."
            : string.Empty;

    private static string Short(string stderr, string stdout)
    {
        var text = Sanitizer.Clean(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr, 300).ReplaceLineEndings(" ").Trim();
        return text.Length > 0 ? text : "sem mensagem";
    }
}
