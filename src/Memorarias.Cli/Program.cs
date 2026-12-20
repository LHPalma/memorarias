using System.Text;
using Memorarias.Application.Abstractions;
using Memorarias.Application.Consolidation;
using Memorarias.Application.Indexing;
using Memorarias.Application.Search;
using Memorarias.Cli;
using Memorarias.Cli.Import;
using Memorarias.Domain.Scopes;
using Memorarias.Server;
using Memorarias.Cli.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var utf8 = new UTF8Encoding(false);
Console.OutputEncoding = utf8;
Console.InputEncoding = utf8;

var command = args.FirstOrDefault()?.ToLowerInvariant();
var options = new Args(args.Skip(1));
var paths = MemorariasPaths.Resolve();

try
{
    return command switch
    {
        "serve" => await Commands.ServeAsync(paths, options),
        "hook" => await Commands.HookAsync(paths, options),
        "mcp" => await Commands.McpAsync(paths),
        "consolidate" => await Commands.ConsolidateAsync(paths, options),
        "import-claude" => await Commands.ImportClaudeAsync(paths, options),
        "init" => Commands.Init(paths),
        "reindex" => await Commands.ReindexAsync(paths),
        "search" => await Commands.SearchAsync(paths, options),
        _ => Commands.Help(),
    };
}
catch (Exception ex) when (command != "hook")
{
    Console.Error.WriteLine($"erro: {ex.Message}");
    return 1;
}

internal static class Commands
{
    public static int Help()
    {
        Console.WriteLine("""
            memorarias — memória de longo prazo para agentes de código

              init                         cria a pasta de dados e o token, e mostra a configuração dos hooks
              serve [--port N]             inicia o servidor local (127.0.0.1)
              hook --event E [--agent A]   usado pelos hooks do agente (lê o JSON do stdin)
              mcp                          servidor MCP (stdio) para o agente buscar e gravar notas
              consolidate [--dry-run] [--limit N]
                                           extrai decisões, armadilhas e procedimentos das sessões
                                           encerradas usando um LLM (--dry-run só mostra, não grava)
              import-claude PASTA|ZIP [--map ARQUIVO] [--format notion] [--source RÓTULO] [--dry-run]
                                           importa o export de memórias do Claude (ou de Markdown do Notion); o mapa diz para onde cada
                                           grupo vai (sem --map só profile, preferences e topics, no perfil global)
              search "texto" [--cwd PASTA] busca no projeto da pasta e no perfil global
              reindex                      reconstrói o índice SQLite a partir da wiki

            Dados em ~/.memorarias (ou MEMORARIAS_HOME). Porta padrão 47474 (ou MEMORARIAS_PORT).
            LLM da consolidação: MEMORARIAS_LLM=claude-cli|anthropic|none (padrão: o claude do PATH, depois ANTHROPIC_API_KEY)
            e MEMORARIAS_LLM_MODEL para escolher o modelo. Quem roda o LLM é o servidor (`serve`), então defina isso nele.
            """);
        return 0;
    }

    public static async Task<int> ServeAsync(MemorariasPaths paths, Args options)
    {
        var port = int.TryParse(options.Option("port"), out var p) && p is > 0 and < 65536 ? p : MemorariasPaths.ResolvePort();
        await using var app = ServerHost.Build(paths, port);
        Console.WriteLine($"memorarias ouvindo em http://127.0.0.1:{port} (dados em {paths.Home})");
        await app.RunAsync();
        return 0;
    }

    public static async Task<int> McpAsync(MemorariasPaths paths)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace); // stdout é só do protocolo
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{MemorariasPaths.ResolvePort()}") };
        builder.Services.AddSingleton<IMemoryApi>(new HttpMemoryApi(http, paths, Directory.GetCurrentDirectory()));
        builder.Services
            .AddMcpServer(options => options.ServerInfo = new() { Name = "memorarias", Version = "1.0.0" })
            .WithStdioServerTransport()
            .WithTools<MemoryTools>();

        await builder.Build().RunAsync();
        return 0;
    }

    public static async Task<int> ConsolidateAsync(MemorariasPaths paths, Args options)
    {
        var dryRun = options.Flag("dry-run");
        int? limit = int.TryParse(options.Option("limit"), out var n) && n > 0 ? n : null;

        // O LLM pode levar minutos por projeto; o servidor segue sendo o único dono do banco e da wiki.
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{MemorariasPaths.ResolvePort()}") };
        var server = new ServerClient(http, paths, TimeSpan.FromMinutes(20));
        Console.Error.WriteLine(dryRun ? "Consolidando (simulação, nada será gravado)..." : "Consolidando...");

        var report = await server.PostAsync<ConsolidationReport>("/api/consolidate", new { dryRun, limit }, CancellationToken.None)
            ?? throw new MemoryApiException("resposta vazia do servidor");
        return ConsolidationPrinter.Print(report, Console.Out);
    }

    public static async Task<int> ImportClaudeAsync(MemorariasPaths paths, Args options)
    {
        var source = options.Positional.Count > 0 ? options.Positional[0] : null;
        if (source is null) { Console.Error.WriteLine("uso: memorarias import-claude PASTA|ZIP [--map ARQUIVO] [--format notion] [--source RÓTULO] [--dry-run]"); return 2; }

        var map = options.Option("map") is { Length: > 0 } mapFile
            ? ImportMap.Parse(await File.ReadAllTextAsync(mapFile, Encoding.UTF8))
            : ImportMap.Default;
        var notion = string.Equals(options.Option("format"), "notion", StringComparison.OrdinalIgnoreCase);
        var (files, date, skipped) = notion ? NotionExport.Read(source) : ClaudeExport.Read(source);
        var defaultLabel = notion ? NotionExport.SourceLabel : ImportPlanner.ClaudeSource;
        var plan = ImportPlanner.Plan(files, map, date, ImportPlanner.CleanSourceLabel(options.Option("source"), defaultLabel));
        ImportPrinter.PrintPlan(plan, skipped, Console.Out);

        // Tudo ou nada: se algo ficou sem destino ou duas páginas colidem, nada é gravado.
        if (plan.Unmapped.Count > 0 || plan.Conflicts.Count > 0)
        {
            Console.Error.WriteLine("Nada foi gravado. Ajuste o mapa (--map) e rode de novo.");
            return 1;
        }

        if (options.Flag("dry-run")) { Console.WriteLine("Simulação: nada foi gravado."); return 0; }

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{MemorariasPaths.ResolvePort()}") };
        var server = new ServerClient(http, paths, TimeSpan.FromSeconds(30));
        var created = 0;
        var unchanged = 0;
        foreach (var item in plan.Items)
        {
            var result = await server.PostAsync<ImportResult>(
                "/api/import", new { item.Workspace, item.Project, item.Path, item.Title, item.Body, item.Tags }, CancellationToken.None)
                ?? throw new MemoryApiException("resposta vazia do servidor");
            if (result.Changed) created++; else unchanged++;
        }

        Console.WriteLine($"Importadas {created} página(s); {unchanged} já estavam iguais.");
        return 0;
    }

    private sealed record ImportResult(string Scope, string Path, int Version, bool Changed);

    public static async Task<int> HookAsync(MemorariasPaths paths, Args options)
    {
        // Um hook nunca pode falhar nem demorar: qualquer problema vira saída vazia e código 0.
        try
        {
            // O próprio memorarias chama o claude para consolidar; essa chamada não pode virar uma sessão capturada.
            if (Environment.GetEnvironmentVariable(Memorarias.Infrastructure.Llm.ClaudeCliClient.DisableHooksVariable) == "1") return 0;

            var eventName = options.Option("event") ?? string.Empty;
            var agent = options.Option("agent") ?? "claude-code";

            using var read = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            string stdin;
            using (var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
                stdin = await reader.ReadToEndAsync(read.Token);
            if (stdin.Length > HookEndpoints.MaxBodyBytes) return 0;

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{MemorariasPaths.ResolvePort()}") };
            var output = await new HookRelay(paths, http).RunAsync(eventName, agent, stdin);
            if (output is not null) Console.Out.Write(output);
        }
        catch (Exception)
        {
            // silêncio de propósito
        }
        return 0;
    }

    public static int Init(MemorariasPaths paths)
    {
        paths.EnsureDirectories();
        AuthToken.LoadOrCreate(paths.AuthTokenFile);
        Console.WriteLine($"Pronto: {paths.Home}");
        Console.WriteLine();
        Console.WriteLine("Coloque isto em ~/.claude/settings.json (junte com o que já existir em \"hooks\"):");
        Console.WriteLine();
        Console.WriteLine(ClaudeSettings.Snippet);
        Console.WriteLine();
        Console.WriteLine("Para o agente buscar e gravar notas: claude mcp add memorarias -- memorarias mcp");
        Console.WriteLine();
        Console.WriteLine("Depois inicie o servidor com `memorarias serve`. Para separar projetos, crie um .memorarias.toml na raiz:");
        Console.WriteLine("  workspace = \"forte\"\n  project = \"firc\"");
        return 0;
    }

    public static async Task<int> ReindexAsync(MemorariasPaths paths)
    {
        await using var services = new ServiceCollection().AddMemorarias(paths).BuildServiceProvider();
        var result = await services.GetRequiredService<Reindex>().ExecuteAsync();
        Console.WriteLine($"{result.Pages} páginas indexadas, {result.Skipped} ignoradas.");
        return 0;
    }

    public static async Task<int> SearchAsync(MemorariasPaths paths, Args options)
    {
        var text = string.Join(' ', options.Positional);
        if (text.Length == 0) { Console.Error.WriteLine("uso: memorarias search \"texto\" [--cwd PASTA]"); return 2; }

        await using var services = new ServiceCollection().AddMemorarias(paths).BuildServiceProvider();
        var scope = services.GetRequiredService<IScopeResolver>().Resolve(options.Option("cwd") ?? Directory.GetCurrentDirectory());
        var result = await services.GetRequiredService<SearchMemory>().ExecuteAsync(text, scope);

        Print($"Projeto {scope}", result.ProjectHits);
        Print("Perfil global", result.GlobalHits);
        return 0;

        static void Print(string title, IReadOnlyList<SearchHit> hits)
        {
            Console.WriteLine($"{title}: {hits.Count} resultado(s)");
            foreach (var hit in hits) Console.WriteLine($"  {hit.Path}  {hit.Title}\n    {hit.Snippet.ReplaceLineEndings(" ")}");
        }
    }
}

internal static class ClaudeSettings
{
    public const string Snippet = """
        {
          "hooks": {
            "SessionStart":    [{ "hooks": [{ "type": "command", "command": "memorarias hook --event SessionStart",    "timeout": 5 }] }],
            "UserPromptSubmit":[{ "hooks": [{ "type": "command", "command": "memorarias hook --event UserPromptSubmit","timeout": 5 }] }],
            "PostToolUse":     [{ "matcher": "Edit|Write|MultiEdit|NotebookEdit|Bash",
                                  "hooks": [{ "type": "command", "command": "memorarias hook --event PostToolUse",     "timeout": 5 }] }],
            "Stop":            [{ "hooks": [{ "type": "command", "command": "memorarias hook --event Stop",             "timeout": 5 }] }],
            "SessionEnd":      [{ "hooks": [{ "type": "command", "command": "memorarias hook --event SessionEnd",       "timeout": 10 }] }]
          }
        }
        """;
}
