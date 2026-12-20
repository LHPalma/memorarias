using System.Text;
using Memorarias.Cli.Import;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Wiki;

namespace Memorarias.Tests.Infrastructure;

public class RawSnapshotTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private static readonly Scope Project = Scope.ForProject("exemplo", "loja");

    public void Dispose() => _dir.Dispose();

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source) list.Add(item);
        return list;
    }

    private static RawFile File_(string path, string text) => new(path, Encoding.UTF8.GetBytes(text));

    private string Target(params string[] parts) => _dir.Combine(["wiki", "exemplo", "projetos", "loja", "raw", .. parts]);

    [Fact]
    public void Copia_espelha_a_origem_e_escreve_a_origem_ao_lado()
    {
        var first = RawSnapshot.Apply(_dir.Combine("wiki"), Project, "docs", [File_("srs/a.md", "um"), File_("adr/b.md", "dois")], "Origem: x");
        Assert.Equal(new RawSnapshotResult(2, 0, 0, 0), first);
        Assert.Equal("um", File.ReadAllText(Target("docs", "srs", "a.md")));
        Assert.Equal("Origem: x\n", File.ReadAllText(Target("docs.origem.txt")));

        var second = RawSnapshot.Apply(_dir.Combine("wiki"), Project, "docs", [File_("srs/a.md", "um editado"), File_("novo.md", "tres")], "Origem: x");

        Assert.Equal(new RawSnapshotResult(1, 1, 1, 0), second);
        Assert.Equal("um editado", File.ReadAllText(Target("docs", "srs", "a.md")));
        Assert.False(File.Exists(Target("docs", "adr", "b.md")));
        Assert.False(Directory.Exists(Target("docs", "adr"))); // pasta que ficou vazia sai junto

        var third = RawSnapshot.Apply(_dir.Combine("wiki"), Project, "docs", [File_("srs/a.md", "um editado"), File_("novo.md", "tres")], "Origem: x");
        Assert.False(third.Changed);
        Assert.Equal(2, third.Unchanged);
    }

    [Fact]
    public void Outras_copias_do_mesmo_escopo_nao_sao_tocadas()
    {
        RawSnapshot.Apply(_dir.Combine("wiki"), Project, "docs", [File_("a.md", "1")], "o");
        RawSnapshot.Apply(_dir.Combine("wiki"), Project, "outra", [File_("b.md", "2")], "o");

        RawSnapshot.Apply(_dir.Combine("wiki"), Project, "docs", [File_("c.md", "3")], "o");

        Assert.True(File.Exists(Target("outra", "b.md")));
    }

    [Theory]
    [InlineData("../fora.md")]
    [InlineData("a/../../fora.md")]
    [InlineData("/abs.md")]
    [InlineData("a\\b.md")]
    [InlineData("")]
    public void Caminho_perigoso_e_recusado_e_nada_vaza_para_fora(string path)
    {
        Assert.Throws<ArgumentException>(() => RawSnapshot.Apply(_dir.Combine("wiki"), Project, "docs", [File_(path, "x")], "o"));
        Assert.False(File.Exists(_dir.Combine("wiki", "exemplo", "projetos", "loja", "fora.md")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(".oculto")]
    [InlineData("a/b")]
    [InlineData("com espaço")]
    public void Nome_invalido_da_copia_e_recusado(string name) =>
        Assert.Throws<ArgumentException>(() => RawSnapshot.Apply(_dir.Combine("wiki"), Project, name, [File_("a.md", "x")], "o"));

    [Fact]
    public void Perfil_global_nao_tem_raw() =>
        Assert.Throws<ArgumentException>(() => RawSnapshot.Apply(_dir.Combine("wiki"), Scope.Global, "docs", [File_("a.md", "x")], "o"));

    [Fact]
    public void Coleta_so_texto_pequeno_e_pula_pastas_de_build_e_git()
    {
        var source = _dir.Combine("repo", "docs");
        Directory.CreateDirectory(Path.Combine(source, "srs"));
        Directory.CreateDirectory(Path.Combine(source, "node_modules"));
        File.WriteAllText(Path.Combine(source, "srs", "a.md"), "ok");
        File.WriteAllText(Path.Combine(source, "diagrama.puml"), "ok");
        File.WriteAllBytes(Path.Combine(source, "foto.png"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(source, "node_modules", "x.md"), "no");
        File.WriteAllBytes(Path.Combine(source, "grande.md"), new byte[RawSnapshot.MaxFileBytes + 1]);

        var files = RawSnapshot.Collect(source, out var skipped);

        Assert.Equal(["diagrama.puml", "srs/a.md"], files.Select(f => f.RelativePath).Order());
        Assert.Contains(skipped, s => s == "foto.png");
        Assert.Contains(skipped, s => s.StartsWith("grande.md", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pasta_raw_e_reservada_e_nao_vira_pagina_nem_entra_no_indice()
    {
        Assert.False(PagePath.TryParse("raw/docs/srs/a.md", out _, out var error));
        Assert.Contains("reservada", error);
        Assert.False(PagePath.TryParse("RAW/a.md", out _, out _));
        Assert.True(PagePath.TryParse("concepts/raw.md", out _, out _));

        using var h = new Harness();
        RawSnapshot.Apply(h.Dir.Combine("wiki"), Project, "docs", [File_("srs/a.md", "# SRS secreta")], "o");
        var found = await ToListAsync(h.Wiki.EnumerateAsync(default));
        Assert.DoesNotContain(found, f => f.Path.Value.StartsWith("raw/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://ghp_abcdef:x-oauth-basic@github.com/dono/repo.git", "https://github.com/dono/repo")]
    [InlineData("https://user:senha@github.com/dono/repo", "https://github.com/dono/repo")]
    [InlineData("https://github.com/dono/repo.git", "https://github.com/dono/repo")]
    [InlineData("git@github.com:dono/repo.git", "git@github.com:dono/repo")]
    public void Origem_nunca_leva_usuario_e_senha(string remote, string expected) =>
        Assert.Equal(expected, GitOrigin.StripCredentials(remote));
}
