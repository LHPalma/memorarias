using Memorarias.Application.Sessions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Sessions;

namespace Memorarias.Tests.Sessions;

public class CheckpointTests : IDisposable
{
    private static readonly Scope Firc = Scope.ForProject("forte", "firc");
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(60);

    private readonly Harness _h = new();
    private readonly string _cwd;

    public CheckpointTests() => _cwd = _h.Project("forte", "firc");

    public void Dispose() => _h.Dispose();

    private Task Prompt(string id, string text) => _h.Ingest.ExecuteAsync(_h.Event("UserPromptSubmit", id, _cwd, prompt: text));

    private async Task<string> Start(string id) => (await _h.Ingest.ExecuteAsync(_h.Event("SessionStart", id, _cwd))).AdditionalContext ?? "";

    private async Task<(int Saved, int Closed)> Round(TimeSpan? idle)
    {
        var report = await _h.Checkpoint.ExecuteAsync(idle);
        Assert.Empty(report.Failures);
        return (report.Saved, report.Closed);
    }

    private Task<Page?> PageOf(string id) => _h.Index.GetAsync(Firc, PagePath.Parse($"sessions/{id}.md"), default);

    private async Task<Session> SessionOf(string id) => (await _h.Sessions.GetSessionAsync(SessionId.Parse(id), default))!;

    [Fact]
    public async Task Sessao_aberta_ganha_pagina_e_handoff_sem_ser_encerrada()
    {
        await Start("s1");
        await Prompt("s1", "criar o relatório");

        Assert.Equal((1, 0), await Round(Idle));

        Assert.Contains("criar o relatório", (await PageOf("s1"))!.Body);
        Assert.False((await SessionOf("s1")).IsEnded);
        Assert.Empty(await _h.Sessions.GetPendingConsolidationAsync(10, default));
        var context = await Start("s2");
        Assert.Contains("criar o relatório", context);
        Assert.Contains("ainda pode estar aberta", context);
    }

    [Fact]
    public async Task Sem_novidade_a_rodada_nao_faz_nada_e_com_novidade_atualiza_a_mesma_pagina()
    {
        await Prompt("s1", "primeiro");
        await Round(Idle);
        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal((0, 0), await Round(Idle));
        Assert.Equal(1, (await PageOf("s1"))!.Version);

        await Prompt("s1", "segundo");
        Assert.Equal((1, 0), await Round(Idle));

        var page = (await PageOf("s1"))!;
        Assert.Equal(2, page.Version);
        Assert.Contains("segundo", page.Body);
    }

    [Fact]
    public async Task Sessao_parada_e_encerrada_com_a_hora_da_ultima_atividade_e_entra_na_consolidacao()
    {
        await Prompt("s1", "algo");
        var last = _h.Clock.GetUtcNow();
        await Round(Idle);
        _h.Clock.Advance(Idle);

        Assert.Equal((0, 1), await Round(Idle));

        Assert.Equal(last, (await SessionOf("s1")).EndedAt);
        Assert.Equal("s1", Assert.Single(await _h.Sessions.GetPendingConsolidationAsync(10, default)).Id.Value);
        Assert.Equal(1, (await PageOf("s1"))!.Version); // nada mudou desde o salvamento: sem versão nem commit novos
        Assert.Equal((0, 0), await Round(Idle));
    }

    [Fact]
    public async Task Sem_limite_de_inatividade_a_sessao_nunca_e_encerrada()
    {
        await Prompt("s1", "algo");
        await Round(null);
        _h.Clock.Advance(TimeSpan.FromDays(3));

        Assert.Equal((0, 0), await Round(null));
        Assert.False((await SessionOf("s1")).IsEnded);
    }

    [Fact]
    public async Task Novo_pedido_reabre_a_sessao_encerrada_por_inatividade()
    {
        await Prompt("s1", "antes do almoço");
        _h.Clock.Advance(Idle);
        await Round(Idle);

        await Prompt("s1", "depois do almoço");

        Assert.False((await SessionOf("s1")).IsEnded);
        Assert.Equal((1, 0), await Round(Idle));
        Assert.Contains("depois do almoço", (await PageOf("s1"))!.Body);
    }

    [Fact]
    public async Task So_abrir_uma_conversa_ja_consolidada_nao_a_devolve_para_a_consolidacao()
    {
        await Prompt("s1", "algo");
        _h.Clock.Advance(Idle);
        await Round(Idle);
        await _h.Sessions.MarkConsolidatedAsync([SessionId.Parse("s1")], _h.Clock.GetUtcNow(), default);

        await Start("s1");
        _h.Clock.Advance(Idle);
        await Round(Idle);
        Assert.Empty(await _h.Sessions.GetPendingConsolidationAsync(10, default));

        await Prompt("s1", "agora sim, trabalho novo");
        _h.Clock.Advance(Idle);
        await Round(Idle);
        Assert.Single(await _h.Sessions.GetPendingConsolidationAsync(10, default));
    }

    [Fact]
    public async Task Handoff_ja_entregue_nao_volta_quando_a_sessao_acaba_sem_novidade()
    {
        await Prompt("s1", "recado único");
        await Round(Idle);
        Assert.Contains("recado único", await Start("s2"));

        _h.Clock.Advance(Idle);
        await Round(Idle);

        Assert.DoesNotContain("Último pedido", await Start("s3"));
    }

    [Fact]
    public async Task Sessao_velha_encerrada_agora_nao_passa_na_frente_da_mais_recente()
    {
        await Prompt("velha", "trabalho velho");
        _h.Clock.Advance(TimeSpan.FromMinutes(50));
        await Prompt("nova", "trabalho novo");
        await _h.Ingest.ExecuteAsync(_h.Event("SessionEnd", "nova", _cwd));
        _h.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal((0, 1), await Round(Idle));

        Assert.Contains("trabalho novo", await Start("s3"));
    }

    [Fact]
    public async Task Sessao_abandonada_ha_mais_de_uma_semana_ganha_pagina_mas_nao_vira_recado()
    {
        await Prompt("s1", "coisa antiga");
        _h.Clock.Advance(EndSession.HandoffMaxAge + TimeSpan.FromHours(1));

        Assert.Equal((0, 1), await Round(Idle));

        Assert.NotNull(await PageOf("s1"));
        Assert.Null(await _h.Sessions.GetOpenHandoffAsync(Firc, null, default));
    }

    [Fact]
    public async Task Sessao_sem_trabalho_nao_gera_pagina_e_e_encerrada_quando_para()
    {
        await Start("vazia");
        await Round(Idle);
        _h.Clock.Advance(Idle);
        Assert.Equal((0, 1), await Round(Idle));

        Assert.Null(await PageOf("vazia"));
        Assert.Null(await _h.Sessions.GetOpenHandoffAsync(Firc, null, default));
    }

    [Fact]
    public async Task Atividade_que_chega_durante_o_encerramento_impede_o_encerramento()
    {
        await Prompt("s1", "algo");
        var seen = (await SessionOf("s1")).LastActivityAt;
        _h.Clock.Advance(Idle);
        await Prompt("s1", "chegou no meio");

        Assert.False(await _h.Sessions.SaveCheckpointAsync(SessionId.Parse("s1"), seen, "texto velho", close: true, default));
        Assert.False((await SessionOf("s1")).IsEnded);

        // Só salvar vale, mas a sessão continua devendo a novidade.
        Assert.True(await _h.Sessions.SaveCheckpointAsync(SessionId.Parse("s1"), seen, "texto velho", close: false, default));
        Assert.Single(await _h.Sessions.GetCheckpointCandidatesAsync(null, default));
    }

    [Fact]
    public async Task Resposta_do_agente_vai_marcada_no_pedido_de_consolidacao_e_pode_ser_desligada()
    {
        await Prompt("s1", "algo");
        await _h.Ingest.ExecuteAsync(new HookEvent("Stop", "claude-code", "s1", _cwd, "r1", Response: "Fiz <isto>"));
        var off = new IngestHookEvent(_h.Sessions, _h.Scopes, _h.EndSession, _h.Context, _h.Clock, new CaptureOptions(Responses: false));
        await off.ExecuteAsync(new HookEvent("Stop", "claude-code", "s1", _cwd, "r2", Response: "não guardar"));

        var block = Memorarias.Application.Consolidation.ConsolidationPrompt.SessionBlock(
            await SessionOf("s1"), await _h.Sessions.GetObservationsAsync(SessionId.Parse("s1"), 100, default));

        Assert.Contains("Respostas finais do agente (contexto, podem estar erradas):", block);
        Assert.Contains("Fiz &lt;isto>", block);
        Assert.DoesNotContain("não guardar", block);
    }

    [Fact]
    public async Task Session_end_depois_do_salvamento_atualiza_a_pagina_e_encerra()
    {
        await Prompt("s1", "um");
        await Round(Idle);
        await Prompt("s1", "dois");
        await _h.Ingest.ExecuteAsync(_h.Event("SessionEnd", "s1", _cwd));

        Assert.Contains("dois", (await PageOf("s1"))!.Body);
        Assert.True((await SessionOf("s1")).IsEnded);
        Assert.Equal((0, 0), await Round(Idle));
    }
}
