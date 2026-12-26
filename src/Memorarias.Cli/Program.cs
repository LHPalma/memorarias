using System.Text;
using System.Text.Json;
using Memorarias.Application.Abstractions;
using Memorarias.Application.Consolidation;
using Memorarias.Application.Indexing;
using Memorarias.Application.Search;
using Memorarias.Application.Search.Semantic;
using Memorarias.Cli;
using Memorarias.Cli.Import;
using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Embeddings;
using Memorarias.Infrastructure.Wiki;
using Memorarias.Infrastructure.Wiki.Scoping;
using Memorarias.Server;
using Memorarias.Cli.Mcp;
using Memorarias.Server.Remote;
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
        "remote" => Commands.Remote(paths, options),
        "consolidate" => await Commands.ConsolidateAsync(paths, options),
        "import-claude" => await Commands.ImportClaudeAsync(paths, options),
        "import-history" => await Commands.ImportHistoryAsync(paths, options),
        "init" => Commands.Init(paths),
        "reindex" => await Commands.ReindexAsync(paths),
        "migrate-layout" => await Commands.MigrateLayoutAsync(paths, options),
        "snapshot-docs" => await Commands.SnapshotDocsAsync(paths, options),
        "search" => await Commands.SearchAsync(paths, options),
        "semantic" => await Commands.SemanticAsync(paths, options),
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
              remote code|status|revoke    MCP remoto, para usar a memória em qualquer chat do Claude (precisa de MEMORARIAS_PUBLIC_URL
                                           no ambiente do `serve`): `code` gera o código de acesso do login, `status` mostra as
                                           conexões e `revoke` derruba todas
              consolidate [--dry-run] [--limit N]
                                           extrai decisões, armadilhas e procedimentos das sessões
                                           encerradas usando um LLM (--dry-run só mostra, não grava)
              import-claude PASTA|ZIP [--map ARQUIVO] [--format notion] [--source RÓTULO] [--dry-run]
                                           importa o export de memórias do Claude (ou de Markdown do Notion); o mapa diz para onde cada
                                           grupo vai (sem --map só profile, preferences e topics, no perfil global)
              import-history [PASTA] [--since AAAA-MM-DD] [--limit N] [--only-mapped] [--dry-run]
                                           importa as conversas antigas do Claude Code (padrão ~/.claude/projects) como sessões,
                                           com a data original; --only-mapped só traz pastas do scopes.map;
                                           depois rode `consolidate` para virar memória
              snapshot-docs REPO [--path docs] [--name docs] [--to workspace/projeto] [--dry-run]
                                           copia os documentos do repositório (SRS, ADRs) para <escopo>/raw/<nome>/, fora da busca e do
                                           contexto, com a origem e o commit. É um espelho. Pare o servidor antes
              search "texto" [--cwd PASTA] busca no projeto da pasta e no perfil global
              semantic download|sync|status|explain "consulta"
                                           busca semântica (opcional, desligada por padrão): `download` baixa o modelo local (~490 MB),
                                           `sync` calcula os vetores que faltam e `status` mostra o estado. Para ligar, defina
                                           MEMORARIAS_SEMANTIC=on no ambiente do servidor e reinicie `serve`
              reindex                      reconstrói o índice SQLite a partir da wiki e atualiza os _index.md
              migrate-layout [--map ARQUIVO] [--dry-run]
                                           move as pastas antigas (workspace/projeto) para workspace/projetos|areas/projeto;
                                           o mapa diz quais são areas ("workspace/nome => areas"), o resto vira projetos.
                                           Pare o servidor antes

            Dados em ~/.memorarias (ou MEMORARIAS_HOME). Porta padrão 47474 (ou MEMORARIAS_PORT).
            LLM da consolidação: MEMORARIAS_LLM=claude-cli|anthropic|none (padrão: o claude do PATH, depois ANTHROPIC_API_KEY)
            e MEMORARIAS_LLM_MODEL para escolher o modelo. Quem roda o LLM é o servidor (`serve`), então defina isso nele.
            """);
        return 0;
    }

    public static async Task<int> ServeAsync(MemorariasPaths paths, Args options)
    {
        var port = int.TryParse(options.Option("port"), out var p) && p is > 0 and < 65536 ? p : MemorariasPaths.ResolvePort();
        var settings = RemoteSettings.Read();
        await using var app = ServerHost.Build(paths, port);
        await using var remote = settings is null ? null : RemoteHost.Build(settings, paths, app.Services);
        await app.StartAsync();
        Console.WriteLine($"memorarias ouvindo em http://127.0.0.1:{port} (dados em {paths.Home})");

        if (remote is not null)
        {
            try
            {
                await remote.StartAsync();
                Console.WriteLine($"MCP remoto em {settings!.McpUrl} ({(settings.AllowWrite ? "leitura e escrita" : "só leitura")}); aponte o túnel para http://127.0.0.1:{settings.Port}");
                if (!new RemoteAuthStore(paths.RemoteAuthFile, TimeProvider.System).Status().HasAccessCode)
                    Console.WriteLine("Falta o código de acesso: rode `memorarias remote code`.");
            }
            catch (IOException ex)
            {
                // A memória local (hooks) não pode cair porque a porta do remoto está ocupada.
                Console.Error.WriteLine($"aviso: o MCP remoto não subiu ({ex.Message})");
            }
        }

        await app.WaitForShutdownAsync();
        if (remote is not null) await remote.StopAsync();
        return 0;
    }

    public static int Remote(MemorariasPaths paths, Args options)
    {
        var store = new RemoteAuthStore(paths.RemoteAuthFile, TimeProvider.System);
        switch (options.Positional.FirstOrDefault()?.ToLowerInvariant())
        {
            case "code":
                Console.WriteLine($"Código de acesso: {store.NewAccessCode()}");
                Console.WriteLine("Guarde no gerenciador de senhas: ele não aparece de novo. O código anterior deixou de valer;");
                Console.WriteLine("as conexões já abertas continuam (para derrubá-las: `memorarias remote revoke`).");
                return 0;
            case "status":
                var settings = RemoteSettings.Read();
                Console.WriteLine(settings is null
                    ? $"Endereço: não definido neste terminal ({RemoteSettings.PublicUrlVariable})"
                    : $"Endereço: {settings.McpUrl} ({(settings.AllowWrite ? "leitura e escrita" : "só leitura")}), porta local {settings.Port}");
                var status = store.Status();
                Console.WriteLine($"Código de acesso: {(status.HasAccessCode ? "criado" : "falta criar (`memorarias remote code`)")}");
                Console.WriteLine($"Conexões: {status.Connections.Count}");
                foreach (var (created, last) in status.Connections)
                    Console.WriteLine($"- aberta em {created.ToLocalTime():yyyy-MM-dd HH:mm}, renovada em {last.ToLocalTime():yyyy-MM-dd HH:mm}");
                return 0;
            case "revoke":
                Console.WriteLine($"{store.RevokeAll()} conexão(ões) derrubada(s).");
                return 0;
            default:
                Console.Error.WriteLine("uso: memorarias remote code|status|revoke");
                return 1;
        }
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
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = new Uri($"http://127.0.0.1:{MemorariasPaths.ResolvePort()}") };
        var server = new ServerClient(http, paths, TimeSpan.FromMinutes(20));
        Console.Error.WriteLine(dryRun ? "Consolidando (simulação, nada será gravado)..." : "Consolidando...");

        var report = await server.PostAsync<ConsolidationReport>("/api/consolidate", new { dryRun, limit }, CancellationToken.None)
            ?? throw new MemoryApiException("resposta vazia do servidor");
        return ConsolidationPrinter.Print(report, Console.Out);
    }

    public static async Task<int> ImportHistoryAsync(MemorariasPaths paths, Args options)
    {
        var root = options.Positional.Count > 0
            ? options.Positional[0]
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        if (!Directory.Exists(root)) { Console.Error.WriteLine($"pasta não encontrada: {root}"); return 2; }

        DateTimeOffset? since = DateTimeOffset.TryParse(options.Option("since"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var from) ? from : null;
        int? limit = int.TryParse(options.Option("limit"), out var n) && n > 0 ? n : null;
        var dryRun = options.Flag("dry-run");

        var sessions = new List<HistorySession>();
        var map = ScopeMap.Load(paths.ScopeMapFile);
        var onlyMapped = options.Flag("only-mapped");
        var resolver = new Memorarias.Infrastructure.Wiki.Scoping.MarkerScopeResolver(paths.ScopeMapFile);
        foreach (var file in ClaudeHistory.FindSessionFiles(root))
        {
            if (ClaudeHistory.Read(file) is not { } session) continue;
            if (since is { } min && (session.End ?? session.Start) < min) continue;
            if (onlyMapped && map.Match(session.Cwd) is null) continue;
            sessions.Add(session);
        }
        sessions = [.. sessions.OrderBy(s => s.Start ?? DateTimeOffset.MinValue)];
        if (limit is { } max) sessions = [.. sessions.Take(max)];

        foreach (var s in sessions)
            Console.WriteLine($"{s.Start:yyyy-MM-dd}  {s.Prompts,4} pedidos  {s.Tools,4} ferramentas  {resolver.Resolve(s.Cwd).RelativeRoot}  <-  {s.Cwd ?? "(sem pasta)"}");
        Console.WriteLine($"{sessions.Count} sessão(ões), {sessions.Sum(s => s.Prompts)} pedidos, {sessions.Sum(s => s.Tools)} ferramentas.");
        if (dryRun || sessions.Count == 0) { if (dryRun) Console.WriteLine("Simulação: nada foi enviado."); return 0; }

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = new Uri($"http://127.0.0.1:{MemorariasPaths.ResolvePort()}") };
        var server = new ServerClient(http, paths, TimeSpan.FromSeconds(60));
        int stored = 0, duplicate = 0, ignored = 0, rejected = 0;
        foreach (var session in sessions)
        {
            foreach (var chunk in session.Events.Chunk(HookEndpoints.MaxBatchItems))
            {
                var body = chunk.Select(e => new { @event = e.Event, agent = ClaudeHistory.Agent, key = e.Key, payload = e.Payload }).ToArray();
                var results = await server.PostAsync<List<System.Text.Json.JsonElement>>("/hook/batch", body, CancellationToken.None)
                    ?? throw new MemoryApiException("resposta vazia do servidor");
                foreach (var r in results)
                {
                    switch (r.TryGetProperty("outcome", out var o) ? o.GetString() : null)
                    {
                        case "stored": stored++; break;
                        case "duplicate": duplicate++; break;
                        case "ignored": ignored++; break;
                        default: rejected++; break;
                    }
                }
            }
        }

        Console.WriteLine($"Eventos: {stored} novos, {duplicate} repetidos, {ignored} ignorados, {rejected} rejeitados.");
        Console.WriteLine("Rode `memorarias consolidate --dry-run --limit 3` para ver o que a consolidação extrairia.");
        return rejected == 0 ? 0 : 1;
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

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = new Uri($"http://127.0.0.1:{MemorariasPaths.ResolvePort()}") };
        var server = new ServerClient(http, paths, TimeSpan.FromSeconds(30));
        var created = 0;
        var unchanged = 0;
        foreach (var item in plan.Items)
        {
            var result = await server.PostAsync<ImportResult>(
                "/api/import", new { item.Workspace, item.Project, item.Kind, item.Path, item.Title, item.Body, item.Tags }, CancellationToken.None)
                ?? throw new MemoryApiException("resposta vazia do servidor");
            if (result.Changed) created++; else unchanged++;
        }

        Console.WriteLine($"Importadas {created} página(s); {unchanged} já estavam iguais.");

        // Mapas (_index.md) e registro (_log.md) de cada escopo tocado, uma vez só no fim (não a cada página).
        var touched = plan.Items.Select(i => new { i.Workspace, i.Project, i.Kind }).Distinct().ToArray();
        var note = $"importação de {ImportPlanner.CleanSourceLabel(options.Option("source"), defaultLabel)}: {plan.Items.Count} página(s) no plano, {created} nova(s) ou alterada(s)";
        await server.PostAsync<object>("/api/indexes", new { note, scopes = touched }, CancellationToken.None);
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
        PrintLegacy(result.LegacyDirectories);

        var maps = await services.GetRequiredService<RebuildIndexes>().ExecuteAsync();
        Console.WriteLine($"Mapas: {maps.Written} arquivo(s) _index.md gravado(s), {maps.Removed} removido(s).");
        return 0;
    }

    private static void PrintLegacy(IReadOnlyList<string> legacy)
    {
        if (legacy.Count == 0) return;
        Console.WriteLine($"Atenção: {legacy.Count} pasta(s) no layout antigo ficaram fora do índice: {string.Join(", ", legacy)}. Rode `memorarias migrate-layout`.");
    }

    public static async Task<int> MigrateLayoutAsync(MemorariasPaths paths, Args options)
    {
        var map = options.Option("map") is { Length: > 0 } file
            ? LayoutMigration.ParseMap(await File.ReadAllTextAsync(file, Encoding.UTF8))
            : new Dictionary<string, ScopeCategory>();
        var plan = LayoutMigration.Plan(paths.Wiki, map);

        foreach (var move in plan.Moves) Console.WriteLine($"{move.From}  ->  {move.To}  ({move.Pages} página(s))");
        foreach (var problem in plan.Problems) Console.Error.WriteLine($"problema: {problem}");
        Console.WriteLine($"{plan.Moves.Count} pasta(s) a mover, {plan.Moves.Sum(m => m.Pages)} página(s).");
        if (plan.Problems.Count > 0) { Console.Error.WriteLine("Nada foi movido. Resolva os problemas acima e rode de novo."); return 1; }
        if (plan.Moves.Count == 0) { Console.WriteLine("Nada a migrar: a wiki já está no layout novo."); return 0; }
        if (options.Flag("dry-run")) { Console.WriteLine("Simulação: nada foi movido."); return 0; }

        // Mover pastas com o servidor escrevendo corrompe o índice e o git; quem tem a porta aberta é ele.
        if (ServerIsRunning(MemorariasPaths.ResolvePort()))
        {
            Console.Error.WriteLine("O servidor do memorarias está rodando. Pare-o (e feche os agentes que o usam) antes de migrar.");
            return 1;
        }

        LayoutMigration.Apply(paths.Wiki, plan);
        await using var services = new ServiceCollection().AddMemorarias(paths).BuildServiceProvider();
        var wiki = services.GetRequiredService<IWikiStore>();
        var commit = await wiki.CheckpointAsync($"migrate layout: {plan.Moves.Count} pasta(s) para workspace/tipo/nome", CancellationToken.None);
        Console.WriteLine($"Movidas {plan.Moves.Count} pasta(s)" + (commit is null ? "." : $"; commit {commit[..7]} na wiki (sem push)."));

        var reindex = await services.GetRequiredService<Reindex>().ExecuteAsync();
        Console.WriteLine($"{reindex.Pages} páginas indexadas, {reindex.Skipped} ignoradas.");
        PrintLegacy(reindex.LegacyDirectories);

        var log = plan.Moves.Select(m => new LogEntry(Scope.ForProject(m.Workspace, m.Name, m.Category), $"layout migrado de {m.From} para {m.To} ({m.Pages} página(s))")).ToList();
        var maps = await services.GetRequiredService<RebuildIndexes>().ExecuteAsync(log);
        Console.WriteLine($"Mapas: {maps.Written} arquivo(s) _index.md gravado(s), {maps.Removed} removido(s).");
        return 0;
    }

    public static async Task<int> SnapshotDocsAsync(MemorariasPaths paths, Args options)
    {
        var repo = options.Positional.Count > 0 ? Path.GetFullPath(options.Positional[0]) : null;
        if (repo is null || !Directory.Exists(repo)) { Console.Error.WriteLine("uso: memorarias snapshot-docs REPO [--path docs] [--name docs] [--to workspace/projeto] [--dry-run]"); return 2; }

        var relative = (options.Option("path") is { Length: > 0 } p ? p : "docs").Replace('\\', '/').Trim('/');
        var name = options.Option("name") is { Length: > 0 } n ? n : relative.Replace('/', '-');
        var source = Path.GetFullPath(Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!source.StartsWith(repo.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            Console.Error.WriteLine("--path precisa ficar dentro do repositório.");
            return 2;
        }

        Scope scope;
        if (options.Option("to") is { Length: > 0 } to)
        {
            var parts = to.Split('/', StringSplitOptions.TrimEntries);
            scope = parts switch
            {
                [var ws, var project] => Scope.ForProject(ws, project),
                [var ws, var kind, var project] when ScopeCategories.TryParse(kind, out var category) => Scope.ForProject(ws, project, category),
                _ => throw new MemoryApiException("--to espera workspace/projeto ou workspace/projetos|areas/projeto"),
            };
        }
        else
        {
            scope = new MarkerScopeResolver(paths.ScopeMapFile).Resolve(repo);
        }

        var files = RawSnapshot.Collect(source, out var skipped);
        Console.WriteLine($"{files.Count} arquivo(s) de {relative}/ para {scope}/raw/{name}/ ({files.Sum(f => (long)f.Content.Length) / 1024} KB); {skipped.Count} ignorado(s) (não é texto, grande demais ou link).");
        if (files.Count == 0) { Console.Error.WriteLine("Nada para copiar."); return 1; }
        if (options.Flag("dry-run")) { Console.WriteLine("Simulação: nada foi copiado."); return 0; }

        if (ServerIsRunning(MemorariasPaths.ResolvePort()))
        {
            Console.Error.WriteLine("O servidor do memorarias está rodando. Pare-o antes de copiar documentos.");
            return 1;
        }

        var origin = GitOrigin.Describe(repo, relative, files.Count, DateTimeOffset.UtcNow);
        var result = RawSnapshot.Apply(paths.Wiki, scope, name, files, origin);

        await using var services = new ServiceCollection().AddMemorarias(paths).BuildServiceProvider();
        var wiki = services.GetRequiredService<IWikiStore>();
        var commit = await wiki.CheckpointAsync($"raw: {scope}/{name} (+{result.Added} ~{result.Updated} -{result.Removed})", CancellationToken.None);
        Console.WriteLine($"{result.Added} nova(s), {result.Updated} atualizada(s), {result.Removed} removida(s), {result.Unchanged} igual(is)" + (commit is null ? "." : $"; commit {commit[..7]} na wiki (sem push)."));
        if (result.Changed)
            await services.GetRequiredService<RebuildIndexes>().ExecuteAsync([new LogEntry(scope, $"cópia de documentos em raw/{name}/: +{result.Added} ~{result.Updated} -{result.Removed} ({files.Count} arquivo(s))")]);
        return 0;
    }

    private static bool ServerIsRunning(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            return client.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromMilliseconds(500)) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static async Task<int> SemanticAsync(MemorariasPaths paths, Args options) =>
        await SemanticCommands.RunAsync(paths, options);

    public static async Task<int> SearchAsync(MemorariasPaths paths, Args options)
    {
        var text = string.Join(' ', options.Positional);
        if (text.Length == 0) { Console.Error.WriteLine("uso: memorarias search \"texto\" [--cwd PASTA]"); return 2; }

        await using var services = new ServiceCollection().AddMemorarias(paths).BuildServiceProvider();
        var scope = services.GetRequiredService<IScopeResolver>().Resolve(options.Option("cwd") ?? Directory.GetCurrentDirectory());
        var result = await services.GetRequiredService<SearchMemory>().ExecuteAsync(text, scope);

        Print($"Projeto {scope}", result.ProjectHits);
        Print("Perfil global", result.GlobalHits);
        foreach (var note in result.Notes ?? []) Console.Error.WriteLine($"aviso: {note}");
        return 0;

        static void Print(string title, IReadOnlyList<SearchHit> hits)
        {
            Console.WriteLine($"{title}: {hits.Count} resultado(s)");
            foreach (var hit in hits) Console.WriteLine($"  {hit.Path}  {hit.Title}\n    {hit.Snippet.ReplaceLineEndings(" ")}");
        }
    }
}

internal static class SemanticCommands
{
    public static async Task<int> RunAsync(MemorariasPaths paths, Args options)
    {
        var config = SemanticConfig.Read(Environment.GetEnvironmentVariable, paths.Home);
        switch (options.Positional.FirstOrDefault()?.ToLowerInvariant())
        {
            case "download":
                using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
                    await new ModelDownloader(http).DownloadAsync(config.ModelDirectory, message => Console.Error.WriteLine(message));
                Console.WriteLine($"Modelo pronto em {config.ModelDirectory}.");
                Console.WriteLine(config.Enabled
                    ? "Rode `memorarias semantic sync` para calcular os vetores."
                    : "Para ligar: defina MEMORARIAS_SEMANTIC=on no ambiente do servidor, reinicie `memorarias serve` e rode `memorarias semantic sync`.");
                return 0;

            case "status":
                return await StatusAsync(paths);

            case "sync":
                return await SyncAsync(paths);

            case "explain":
                return await ExplainAsync(paths, options);

            default:
                Console.Error.WriteLine("uso: memorarias semantic download|sync|status|explain \"consulta\" [--cwd PASTA]");
                return 2;
        }
    }

    /// <summary>
    /// Mostra a nota (cosseno) de cada página para a consulta, sem cortes, e marca as que passariam nos cortes atuais.
    /// Serve para ajustar MEMORARIAS_SEMANTIC_MIN e MEMORARIAS_SEMANTIC_MARGIN olhando a sua própria wiki.
    /// </summary>
    private static async Task<int> ExplainAsync(MemorariasPaths paths, Args options)
    {
        var text = string.Join(' ', options.Positional.Skip(1));
        if (text.Length == 0) { Console.Error.WriteLine("uso: memorarias semantic explain \"consulta\" [--cwd PASTA]"); return 2; }

        await using var services = new ServiceCollection().AddMemorarias(paths).BuildServiceProvider();
        var embedder = services.GetRequiredService<IEmbedder>();
        if (!embedder.IsEnabled) { Console.Error.WriteLine("A busca semântica está desligada (defina MEMORARIAS_SEMANTIC=on)."); return 2; }

        var settings = services.GetRequiredService<SemanticSettings>();
        var vectors = services.GetRequiredService<IVectorIndex>();
        var scope = services.GetRequiredService<IScopeResolver>().Resolve(options.Option("cwd") ?? Directory.GetCurrentDirectory());
        float[] query;
        try { query = await embedder.EmbedAsync(text, EmbeddingKind.Query); }
        catch (EmbedderUnavailableException ex) { Console.Error.WriteLine(ex.Message); return 2; }

        Console.WriteLine($"Cortes: nota mínima {settings.MinScore:0.000}; no máximo {settings.RelativeMargin:0.000} abaixo da melhor; z mínimo {settings.MinZScore:0.0} (só em escopos com {settings.MinPagesForZScore}+ páginas).");
        foreach (var target in new[] { scope, Memorarias.Domain.Scopes.Scope.Global })
        {
            var nearest = await vectors.NearestAsync(target, embedder.ModelId, query, 10, CancellationToken.None);
            var kept = settings.Filter(nearest).Select(hit => hit.Path.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Console.WriteLine($"{target}: {nearest.Count} página(s) com vetor, nota média {nearest.Mean:0.000} (desvio {nearest.StdDev:0.000})");
            foreach (var hit in nearest.Hits)
                Console.WriteLine($"  {hit.Score:0.000}  z={SemanticSettings.ZScore(hit.Score, nearest),5:0.0}  {(kept.Contains(hit.Path.Value) ? "entra" : "fora ")}  {hit.Path}  {hit.Title}");
        }
        return 0;
    }

    private static ServerClient Client(MemorariasPaths paths, out HttpClient http)
    {
        http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = new Uri($"http://127.0.0.1:{MemorariasPaths.ResolvePort()}") };
        return new ServerClient(http, paths, TimeSpan.FromMinutes(30));
    }

    private static async Task<int> StatusAsync(MemorariasPaths paths)
    {
        var server = Client(paths, out var http);
        using (http)
        {
            var status = await server.PostAsync<JsonElement>("/api/semantic/status", new { }, CancellationToken.None);
            Console.WriteLine(status.GetProperty("enabled").GetBoolean()
                ? $"Busca semântica: ligada (modelo {status.GetProperty("model").GetString()}, piso {status.GetProperty("minScore").GetDouble():0.00}, margem {status.GetProperty("margin").GetDouble():0.00})"
                : "Busca semântica: desligada (defina MEMORARIAS_SEMANTIC=on no ambiente do servidor e reinicie)");
            Console.WriteLine($"Pasta do modelo: {status.GetProperty("modelDirectory").GetString()}");
            Console.WriteLine($"Páginas com vetores: {status.GetProperty("pagesWithVectors").GetInt32()} de {status.GetProperty("pages").GetInt32()} ({status.GetProperty("chunks").GetInt32()} trechos)");
            if (status.TryGetProperty("lastError", out var error) && error.ValueKind == JsonValueKind.String)
                Console.WriteLine($"Último erro: {error.GetString()}");
        }
        return 0;
    }

    private static async Task<int> SyncAsync(MemorariasPaths paths)
    {
        var server = Client(paths, out var http);
        using (http)
        {
            var total = 0;
            while (true)
            {
                var result = await server.PostAsync<JsonElement>("/api/semantic/sync", new { }, CancellationToken.None);
                if (!result.GetProperty("enabled").GetBoolean())
                {
                    Console.Error.WriteLine("A busca semântica está desligada no servidor (defina MEMORARIAS_SEMANTIC=on e reinicie `serve`).");
                    return 2;
                }

                var embedded = result.GetProperty("pagesEmbedded").GetInt32();
                total += embedded;
                var stats = result.GetProperty("stats");
                Console.Error.WriteLine($"{stats.GetProperty("pagesWithVectors").GetInt32()} de {stats.GetProperty("pages").GetInt32()} páginas com vetores");
                if (embedded == 0)
                {
                    Console.WriteLine($"Pronto: {total} página(s) calculada(s) agora; {result.GetProperty("pruned").GetInt32()} trecho(s) antigo(s) removido(s).");
                    return 0;
                }
            }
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
