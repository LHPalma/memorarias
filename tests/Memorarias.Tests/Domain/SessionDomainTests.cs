using Memorarias.Domain.Scopes;
using Memorarias.Domain.Sessions;

namespace Memorarias.Tests.Domain;

public class SessionIdTests
{
    [Theory]
    [InlineData("3f2b8c1e-9d4a-4c11-8a7e-0a1b2c3d4e5f")]
    [InlineData("sessao_1")]
    public void Aceita_ids_de_agentes(string raw) => Assert.True(SessionId.TryParse(raw, out _));

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("a.md")]
    public void Recusa_ids_que_virariam_caminho_perigoso(string raw) => Assert.False(SessionId.TryParse(raw, out _));

    [Fact]
    public void Recusa_id_gigante() => Assert.False(SessionId.TryParse(new string('a', 101), out _));
}

public class CapturePolicyTests
{
    [Theory]
    [InlineData("Edit", true)]
    [InlineData("Write", true)]
    [InlineData("Bash", true)]
    [InlineData("bash", true)]
    [InlineData("Read", false)]
    [InlineData("Grep", false)]
    [InlineData("Glob", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void So_edicoes_e_comandos_entram(string? tool, bool expected) =>
        Assert.Equal(expected, CapturePolicy.ShouldCaptureTool(tool));

    [Fact]
    public void Comando_com_segredo_e_sanitizado_e_encurtado()
    {
        var target = CapturePolicy.CleanTarget("curl -H 'Authorization: Bearer abcdefghijklmnopqrstuvwxyz012345' " + new string('x', 500));
        Assert.DoesNotContain("abcdefghijklmnop", target);
        Assert.True(target.Length < 330);
    }

    [Theory]
    [InlineData("<system-reminder>\nregras\n</system-reminder>\nmigrar a rota", "migrar a rota")]
    [InlineData("<system-reminder>a</system-reminder>\n\n<system-reminder>b</system-reminder>\nmigrar a rota", "migrar a rota")]
    [InlineData("<task-notification>\n<status>completed</status>\n</task-notification>", "")]
    [InlineData("<system-reminder>sem fechamento", "")]
    [InlineData("o que é <system-reminder> no log?", "o que é <system-reminder> no log?")]
    public void Pedido_perde_os_blocos_que_o_agente_poe_na_frente(string prompt, string expected) =>
        Assert.Equal(expected, CapturePolicy.CleanPrompt(prompt));

    [Fact]
    public void Bloco_grande_na_frente_nao_consome_o_limite_do_pedido()
    {
        var prompt = "<system-reminder>" + new string('r', CapturePolicy.PromptMaxLength * 2) + "</system-reminder>\nmigrar a rota";
        Assert.Equal("migrar a rota", CapturePolicy.CleanPrompt(prompt));
    }
}

public class SessionDigestTests
{
    private static readonly Session Sample = new(
        SessionId.Parse("s1"), AgentKind.ClaudeCode, Scope.ForProject("forte", "firc"),
        new DateTimeOffset(2026, 12, 20, 16, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 20, 17, 0, 0, TimeSpan.Zero), null);

    private static Observation Obs(ObservationKind kind, string title, string body) =>
        new(Sample.Id, kind, title, body, Sample.StartedAt);

    [Fact]
    public void Resumo_lista_pedidos_arquivos_e_comandos_sem_repetir()
    {
        var observations = new[]
        {
            Obs(ObservationKind.UserPrompt, "Pedido", "criar o endpoint de hooks\ncom detalhes"),
            Obs(ObservationKind.ToolUse, "Edit", "src/A.cs"),
            Obs(ObservationKind.ToolUse, "Edit", "src/A.cs"),
            Obs(ObservationKind.ToolUse, "Write", "src/B.cs"),
            Obs(ObservationKind.ToolUse, "Bash", "dotnet test"),
        };

        var body = SessionDigest.BuildPageBody(Sample, observations);

        Assert.Contains("criar o endpoint de hooks", body);
        Assert.DoesNotContain("com detalhes", body); // só a primeira linha
        Assert.Equal(1, body.Split("`src/A.cs`").Length - 1);
        Assert.Contains("`src/B.cs`", body);
        Assert.Contains("`dotnet test`", body);
    }

    [Fact]
    public void Handoff_se_apresenta_como_historico_com_ultimo_pedido()
    {
        var handoff = SessionDigest.BuildHandoff(Sample, [
            Obs(ObservationKind.UserPrompt, "Pedido", "primeiro"),
            Obs(ObservationKind.UserPrompt, "Pedido", "segundo"),
            Obs(ObservationKind.ToolUse, "Edit", "src/A.cs")]);

        Assert.Contains("Último pedido: segundo", handoff);
        Assert.Contains("Primeiro pedido: primeiro", handoff);
        Assert.Contains("`src/A.cs`", handoff);
        Assert.Contains("sessions/s1.md", handoff);
    }

    [Fact]
    public void Pedidos_ja_gravados_com_blocos_sao_limpos_no_resumo_e_no_handoff()
    {
        var observations = new[]
        {
            Obs(ObservationKind.UserPrompt, "Pedido", "<system-reminder>\nregras\n</system-reminder>\ncriar o endpoint"),
            Obs(ObservationKind.UserPrompt, "Pedido", "<task-notification>\n<status>completed</status>\n</task-notification>"),
        };

        var body = SessionDigest.BuildPageBody(Sample, observations);
        var handoff = SessionDigest.BuildHandoff(Sample, observations);

        Assert.Contains("- criar o endpoint", body);
        Assert.DoesNotContain("system-reminder", body);
        Assert.DoesNotContain("task-notification", body);
        Assert.Contains("Último pedido: criar o endpoint", handoff);
        Assert.DoesNotContain("Primeiro pedido", handoff); // só há um pedido de verdade
    }

    [Fact]
    public void Sessao_longa_mostra_os_primeiros_e_os_ultimos_pedidos()
    {
        var observations = Enumerable.Range(1, 30).Select(i => Obs(ObservationKind.UserPrompt, "Pedido", $"pedido {i:00}")).ToArray();

        var body = SessionDigest.BuildPageBody(Sample, observations);

        Assert.Contains("- pedido 01", body);
        Assert.Contains("- pedido 03", body);
        Assert.DoesNotContain("- pedido 04", body);
        Assert.Contains("- … 15 no meio", body);
        Assert.Contains("- pedido 19", body);
        Assert.Contains("- pedido 30", body);
    }

    [Fact]
    public void Arquivos_alem_do_limite_ficam_os_mexidos_por_ultimo()
    {
        var observations = Enumerable.Range(0, 40).Select(i => Obs(ObservationKind.ToolUse, "Edit", $"src/f{i:00}.cs"))
            .Append(Obs(ObservationKind.ToolUse, "Edit", "src/f00.cs")).ToArray(); // o primeiro, mexido de novo no fim

        var body = SessionDigest.BuildPageBody(Sample, observations);

        Assert.Contains("`src/f39.cs`", body);
        Assert.Contains("`src/f00.cs`", body);
        Assert.DoesNotContain("`src/f01.cs`", body);
    }

    [Fact]
    public void Muitos_arquivos_sao_limitados_com_contagem_do_resto()
    {
        var observations = Enumerable.Range(0, 40).Select(i => Obs(ObservationKind.ToolUse, "Edit", $"src/f{i}.cs")).ToArray();
        var body = SessionDigest.BuildPageBody(Sample, observations);
        Assert.Contains("… e mais 15", body);
    }
}
