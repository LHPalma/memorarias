using Memorarias.Cli.Import;

namespace Memorarias.Tests.Cli;

public sealed class SourceLabelTests
{
    [Theory]
    [InlineData(null, "padrão")]
    [InlineData("", "padrão")]
    [InlineData("   ", "padrão")]
    [InlineData("`` ", "padrão")]
    public void Sem_rotulo_util_usa_o_padrao(string? label, string expected)
        => Assert.Equal(expected, ImportPlanner.CleanSourceLabel(label, "padrão"));

    [Fact]
    public void Junta_espacos_e_tira_crases_e_quebras_de_linha()
        => Assert.Equal("docs do repositório financarias", ImportPlanner.CleanSourceLabel("  docs do\n repositório `financarias`  ", "padrão"));

    [Fact]
    public void Corta_rotulos_longos_em_80_caracteres()
        => Assert.Equal(80, ImportPlanner.CleanSourceLabel(new string('a', 200), "padrão").Length);
}
