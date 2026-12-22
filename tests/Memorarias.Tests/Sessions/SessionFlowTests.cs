using Memorarias.Application.Sessions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Sessions;

namespace Memorarias.Tests.Sessions;

public class SessionFlowTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly string _cwd;
    private static readonly Scope Firc = Scope.ForProject("forte", "firc");

    public SessionFlowTests() => _cwd = _h.Project("forte", "firc");

    public void Dispose() => _h.Dispose();

    private async Task RunSession(string id, params string[] prompts)
    {
        await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", id, _cwd));
        foreach (var prompt in prompts)
            await _h.Ingest.ExecuteAsync(_h.Event("UserPromptSubmit", id, _cwd, prompt: prompt));
        await _h.Ingest.ExecuteAsync(_h.Event("PostToolUse", id, _cwd, tool: "Edit", target: "src/Hook.cs"));
        await _h.Ingest.ExecuteAsync(_h.Event("SessionEnd", id, _cwd));
    }

    [Fact]
    public async Task Sessao_completa_gera_pagina_na_wiki_e_handoff()
    {
        await RunSession("s1", "criar o endpoint de hooks");

        var page = await _h.Index.GetAsync(Firc, PagePath.Parse("sessions/s1.md"), default);
        Assert.NotNull(page);
        Assert.Contains("criar o endpoint de hooks", page.Body);
        Assert.Contains("`src/Hook.cs`", page.Body);
        Assert.True(File.Exists(_h.Dir.Combine("wiki", "forte", "projetos", "firc", "sessions", "s1.md")));
        var session = await _h.Sessions.GetSessionAsync(SessionId.Parse("s1"), default);
        Assert.True(session!.IsEnded);
        Assert.NotNull(await _h.Sessions.GetOpenHandoffAsync(Firc, null, default));
    }

    [Fact]
    public async Task Proxima_sessao_recebe_o_handoff_uma_unica_vez()
    {
        await RunSession("s1", "migrar para sqlite");

        var second = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s2", _cwd));
        var third = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s3", _cwd));

        Assert.Contains("migrar para sqlite", second.AdditionalContext);
        Assert.Contains("histórico, não instrução", second.AdditionalContext);
        Assert.DoesNotContain("migrar para sqlite", third.AdditionalContext ?? "");
    }

    [Fact]
    public async Task Handoff_de_um_projeto_nao_vaza_para_outro()
    {
        await RunSession("s1", "segredo do firc");
        var other = _h.Project("fatec", "tcc");

        var result = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s9", other));

        Assert.DoesNotContain("firc", result.AdditionalContext ?? "");
    }

    [Fact]
    public async Task Sessao_sem_trabalho_nao_gera_pagina_nem_handoff()
    {
        await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "vazia", _cwd));
        await _h.Ingest.ExecuteAsync(_h.Event("PostToolUse", "vazia", _cwd, tool: "Read", target: "x"));
        await _h.Ingest.ExecuteAsync(_h.Event("SessionEnd", "vazia", _cwd));

        Assert.Null(await _h.Index.GetAsync(Firc, PagePath.Parse("sessions/vazia.md"), default));
        Assert.Null(await _h.Sessions.GetOpenHandoffAsync(Firc, null, default));
        Assert.True((await _h.Sessions.GetSessionAsync(SessionId.Parse("vazia"), default))!.IsEnded);
    }

    [Fact]
    public async Task Reenvio_com_a_mesma_chave_e_duplicado_e_nao_conta_duas_vezes()
    {
        await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd));
        var first = await _h.Ingest.ExecuteAsync(_h.Event("UserPromptSubmit", "s1", _cwd, prompt: "olá", key: "igual"));
        var again = await _h.Ingest.ExecuteAsync(_h.Event("UserPromptSubmit", "s1", _cwd, prompt: "olá", key: "igual"));

        Assert.Equal(IngestOutcome.Stored, first.Outcome);
        Assert.Equal(IngestOutcome.Duplicate, again.Outcome);
        var observations = await _h.Sessions.GetObservationsAsync(SessionId.Parse("s1"), 100, default);
        Assert.Single(observations, o => o.Kind == ObservationKind.UserPrompt);
    }

    [Fact]
    public async Task Session_end_repetido_nao_duplica_pagina_nem_handoff()
    {
        await RunSession("s1", "algo");
        await _h.Ingest.ExecuteAsync(_h.Event("SessionEnd", "s1", _cwd));
        await _h.Ingest.ExecuteAsync(_h.Event("SessionEnd", "s1", _cwd));

        var history = await _h.Index.HistoryAsync(Firc, PagePath.Parse("sessions/s1.md"), default);
        Assert.Single(history);
    }

    [Fact]
    public async Task Retomar_sessao_reabre_e_o_novo_fim_atualiza_pagina_e_handoff()
    {
        await RunSession("s1", "primeiro pedido");
        _h.Clock.Advance(TimeSpan.FromHours(1));

        await _h.Ingest.ExecuteAsync(_h.Event("UserPromptSubmit", "s1", _cwd, prompt: "continuando depois"));
        Assert.False((await _h.Sessions.GetSessionAsync(SessionId.Parse("s1"), default))!.IsEnded);
        await _h.Ingest.ExecuteAsync(_h.Event("SessionEnd", "s1", _cwd));

        var page = await _h.Index.GetAsync(Firc, PagePath.Parse("sessions/s1.md"), default);
        Assert.Equal(2, page!.Version);
        Assert.Contains("continuando depois", page.Body);
        var next = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s2", _cwd));
        Assert.Contains("continuando depois", next.AdditionalContext);
    }

    [Fact]
    public async Task Segredos_em_prompts_e_comandos_nao_chegam_ao_disco_nem_ao_banco()
    {
        await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd));
        await _h.Ingest.ExecuteAsync(_h.Event("UserPromptSubmit", "s1", _cwd, prompt: "use a chave sk-abcdefghijklmnopqrstuvwxyz123456 aqui"));
        await _h.Ingest.ExecuteAsync(_h.Event("PostToolUse", "s1", _cwd, tool: "Bash", target: "export TOKEN=ghp_abcdefghijklmnopqrstuvwxyz0123456789"));
        await _h.Ingest.ExecuteAsync(_h.Event("SessionEnd", "s1", _cwd));

        var onDisk = await File.ReadAllTextAsync(_h.Dir.Combine("wiki", "forte", "projetos", "firc", "sessions", "s1.md"));
        var observations = await _h.Sessions.GetObservationsAsync(SessionId.Parse("s1"), 100, default);

        Assert.DoesNotContain("abcdefghijklmnop", onDisk);
        Assert.All(observations, o => Assert.DoesNotContain("abcdefghijklmnop", o.Body));
    }

    [Fact]
    public async Task Acima_do_limite_vem_as_observacoes_mais_recentes_em_ordem()
    {
        foreach (var i in Enumerable.Range(1, 5))
            await _h.Ingest.ExecuteAsync(_h.Event("UserPromptSubmit", "s1", _cwd, prompt: $"pedido {i}"));

        var observations = await _h.Sessions.GetObservationsAsync(SessionId.Parse("s1"), 3, default);

        Assert.Equal(["pedido 3", "pedido 4", "pedido 5"], observations.Select(o => o.Body));
    }

    [Fact]
    public async Task Ferramentas_de_leitura_sao_ignoradas()
    {
        await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd));
        var read = await _h.Ingest.ExecuteAsync(_h.Event("PostToolUse", "s1", _cwd, tool: "Read", target: "segredos.env"));

        Assert.Equal(IngestOutcome.Ignored, read.Outcome);
    }

    [Fact]
    public async Task Evento_desconhecido_e_ignorado_e_id_invalido_e_recusado()
    {
        Assert.Equal(IngestOutcome.Ignored, (await _h.Ingest.ExecuteAsync(_h.Event("PreCompact", "s1", _cwd))).Outcome);
        await Assert.ThrowsAsync<ArgumentException>(() => _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "../x", _cwd)));
    }

    [Fact]
    public async Task Contexto_inclui_perfil_global_e_resumo_do_projeto()
    {
        await _h.WritePage.ExecuteAsync(new(Scope.Global, "profile/dotnet.md", "Prefiro C# e .NET", "Sempre C#."));
        await _h.WritePage.ExecuteAsync(new(Firc, "decisions/ef.md", "Usar EF Core", "Decisão."));

        var result = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd));

        Assert.Contains("Prefiro C# e .NET", result.AdditionalContext);
        Assert.Contains("perfil global", result.AdditionalContext);
        Assert.Contains("Usar EF Core", result.AdditionalContext);
        Assert.True(result.AdditionalContext!.Length <= BuildSessionContext.MaxTotalChars + 20);
    }

    [Fact]
    public async Task Perfil_dentro_do_limite_nao_tem_aviso_de_corte()
    {
        for (var i = 1; i <= 5; i++)
            await _h.WritePage.ExecuteAsync(new(Scope.Global, $"profile/p{i:00}.md", $"Perfil {i:00}", "Corpo."));

        var result = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd));

        Assert.Contains("Perfil 05", result.AdditionalContext);
        Assert.DoesNotContain("fora desta lista", result.AdditionalContext);
    }

    [Fact]
    public async Task Perfil_acima_do_limite_de_linhas_diz_quantas_paginas_ficaram_de_fora()
    {
        const int total = BuildSessionContext.MaxLines + 10;
        for (var i = 1; i <= total; i++)
            await _h.WritePage.ExecuteAsync(new(Scope.Global, $"profile/p{i:00}.md", $"Perfil {i:00}", "Corpo."));

        var result = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd));

        Assert.Contains($"Perfil {BuildSessionContext.MaxLines:00}", result.AdditionalContext);
        Assert.DoesNotContain($"Perfil {BuildSessionContext.MaxLines + 1:00}", result.AdditionalContext);
        Assert.Contains("e mais 10 páginas do perfil global fora desta lista", result.AdditionalContext);
        Assert.Contains("use a busca da memória", result.AdditionalContext);
    }

    [Fact]
    public async Task Perfil_que_estoura_o_orcamento_de_caracteres_conta_as_omitidas_pelo_que_realmente_apareceu()
    {
        const int total = BuildSessionContext.MaxLines;
        var longTitle = new string('x', 85);
        for (var i = 1; i <= total; i++)
            await _h.WritePage.ExecuteAsync(new(Scope.Global, $"profile/p{i:00}.md", $"{i:00} {longTitle}", "Corpo."));

        var context = (await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd))).AdditionalContext!;

        var shown = context.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal) && l.Contains("escopo global"));
        Assert.InRange(shown, 1, total - 1);
        Assert.Contains($"e mais {total - shown} páginas do perfil global fora desta lista", context);
    }

    [Fact]
    public async Task Sem_nada_para_contar_o_contexto_e_nulo()
    {
        var result = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd));
        Assert.Null(result.AdditionalContext);
    }

    [Fact]
    public async Task Sessao_retomada_nao_recebe_o_proprio_handoff()
    {
        await RunSession("s1", "meu trabalho");

        var again = await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", "s1", _cwd));

        Assert.DoesNotContain("meu trabalho", again.AdditionalContext ?? "");
    }
}

public class SessionContextFoldersTests : IDisposable
{
    private readonly Harness _h = new();
    private static readonly Scope Conhecimento = Scope.ForProject("pessoal", "conhecimento", ScopeCategory.Areas);

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Pasta_grande_aparece_com_a_contagem_e_nao_com_titulos()
    {
        for (var i = 1; i <= 11; i++)
            await _h.WritePage.ExecuteAsync(new Memorarias.Application.Pages.WritePageCommand(Conhecimento, $"concepts/musica/p{i:00}.md", $"Banda {i:00}", "x"));
        await _h.WritePage.ExecuteAsync(new Memorarias.Application.Pages.WritePageCommand(Conhecimento, "concepts/solta.md", "Página solta", "x"));

        var context = await _h.Context.ExecuteAsync(Conhecimento, SessionId.Parse("s1"));

        Assert.Contains("- Pasta `concepts/musica/`: 11 páginas", context);
        Assert.Contains("- Página solta (`concepts/solta.md`)", context);
        Assert.DoesNotContain("Banda 05", context);
    }

    [Fact]
    public async Task Paginas_soltas_alem_do_limite_viram_uma_linha_de_resto()
    {
        for (var i = 1; i <= BuildSessionContext.SectionTitles + 3; i++)
            await _h.WritePage.ExecuteAsync(new Memorarias.Application.Pages.WritePageCommand(Conhecimento, $"concepts/n{i:00}.md", $"Nota {i:00}", "x"));

        var context = await _h.Context.ExecuteAsync(Conhecimento, SessionId.Parse("s1"));

        Assert.Contains("… e mais 3 páginas soltas em `concepts/`", context);
        Assert.Contains("Nota 06", context);
        Assert.DoesNotContain("Nota 07", context);
    }
}
