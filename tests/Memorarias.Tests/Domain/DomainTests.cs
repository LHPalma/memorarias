using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Domain.Security;

namespace Memorarias.Tests.Domain;

public class PagePathTests
{
    [Theory]
    [InlineData("concepts/arquitetura.md")]
    [InlineData("decisions/usar sqlite.md")]
    [InlineData("_rules/commits.md")]
    [InlineData("a.md")]
    public void Aceita_caminhos_validos(string raw) => Assert.True(PagePath.TryParse(raw, out _, out _));

    [Theory]
    [InlineData("")]
    [InlineData("../fora.md")]
    [InlineData("a/../b.md")]
    [InlineData("/absoluto.md")]
    [InlineData("a\\b.md")]
    [InlineData("a//b.md")]
    [InlineData(".git/config.md")]
    [InlineData("notas.txt")]
    [InlineData("a/.oculto.md")]
    [InlineData("c:/windows.md")]
    public void Recusa_caminhos_perigosos_ou_invalidos(string raw) => Assert.False(PagePath.TryParse(raw, out _, out _));

    [Fact]
    public void Secao_e_o_primeiro_segmento() => Assert.Equal("decisions", PagePath.Parse("decisions/x.md").Section);
}

public class ScopeTests
{
    [Fact]
    public void Projeto_vira_prefixo_de_diretorio()
    {
        Assert.Equal("icrhub/projetos/eproc", Scope.ForProject("IcrHub", "EPROC").RelativeRoot);
        Assert.Equal("icrhub/areas/eproc", Scope.ForProject("IcrHub", "EPROC", ScopeCategory.Areas).RelativeRoot);
        Assert.Equal("_global/profile", Scope.Global.RelativeRoot);
    }

    [Fact]
    public void Mesmo_nome_em_tipos_diferentes_e_escopo_diferente()
    {
        var projeto = Scope.ForProject("pessoal", "rugby");
        var area = Scope.ForProject("pessoal", "rugby", ScopeCategory.Areas);
        Assert.NotEqual(projeto, area);
    }

    [Fact]
    public void Global_e_reservado()
    {
        Assert.Throws<ArgumentException>(() => Scope.ForProject("_global", "x"));
        Assert.Equal(ScopeKind.Global, Scope.Global.Kind);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData("com espaço")]
    public void Recusa_slugs_invalidos(string value) => Assert.Throws<ArgumentException>(() => Scope.ForProject("ok", value));
}

public class PageDocumentTests
{
    private static readonly Scope Project = Scope.ForProject("forte", "firc");

    [Fact]
    public void Render_e_parse_sao_inversos()
    {
        var page = new Page
        {
            Scope = Project,
            Path = PagePath.Parse("decisions/usar-sqlite.md"),
            Title = "Usar SQLite: índice derivado",
            Body = "# Decisão\n\nO markdown manda.\n",
            Tags = ["arquitetura", "sqlite"],
            Version = 3,
            UpdatedAt = new DateTimeOffset(2026, 12, 20, 16, 0, 0, TimeSpan.Zero),
        };

        var parsed = PageDocument.Parse(Project, page.Path, PageDocument.Render(page), DateTimeOffset.MinValue);

        Assert.Equal(page.Title, parsed.Title);
        Assert.Equal(page.Body.TrimEnd('\n'), parsed.Body);
        Assert.Equal(page.Tags, parsed.Tags);
        Assert.Equal(3, parsed.Version);
        Assert.Equal(page.UpdatedAt, parsed.UpdatedAt);
        Assert.Equal(page.ContentHash, parsed.ContentHash);
    }

    [Fact]
    public void Titulo_com_acentos_e_dois_pontos_fica_legivel_no_arquivo()
    {
        var path = PagePath.Parse("sessions/s1.md");
        var page = new Page { Scope = Project, Path = path, Title = "Sessão 2026-12-20 16:28 (ClaudeCode)", Body = "x", UpdatedAt = DateTimeOffset.UnixEpoch };

        var text = PageDocument.Render(page);

        Assert.Contains("Sessão", text);
        Assert.DoesNotContain("\\u00", text);
        Assert.Equal(page.Title, PageDocument.Parse(Project, path, text, DateTimeOffset.MinValue).Title);
    }

    [Fact]
    public void Arquivo_sem_frontmatter_continua_valido()
    {
        var path = PagePath.Parse("concepts/nota-do-obsidian.md");
        var fallback = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var parsed = PageDocument.Parse(Project, path, "Só texto.\r\nSegunda linha.", fallback);

        Assert.Equal("nota do obsidian", parsed.Title);
        Assert.Equal("Só texto.\nSegunda linha.", parsed.Body);
        Assert.Equal(1, parsed.Version);
        Assert.Equal(fallback, parsed.UpdatedAt);
    }

    [Fact]
    public void Corpo_com_traços_nao_e_confundido_com_frontmatter()
    {
        var path = PagePath.Parse("a.md");
        var page = new Page { Scope = Project, Path = path, Title = "T", Body = "antes\n---\ndepois", UpdatedAt = DateTimeOffset.UnixEpoch };

        var parsed = PageDocument.Parse(Project, path, PageDocument.Render(page), DateTimeOffset.MinValue);

        Assert.Equal("antes\n---\ndepois", parsed.Body);
    }

    [Fact]
    public void Tags_viram_slugs_unicos_e_ordenados() =>
        Assert.Equal(["a-b", "c"], PageDocument.NormalizeTags([" C ", "A B", "c", "", "a b"]));
}

public class SanitizerTests
{
    [Theory]
    [InlineData("chave sk-abcdefghijklmnopqrstuvwxyz123456 fim")]
    [InlineData("token ghp_abcdefghijklmnopqrstuvwxyz0123456789 fim")]
    [InlineData("AKIAABCDEFGHIJKLMNOP")]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstuvwxyz012345")]
    public void Remove_tokens_conhecidos(string input)
    {
        var clean = Sanitizer.Clean(input, 1000);
        Assert.Contains(Sanitizer.Redacted, clean);
        Assert.DoesNotContain("abcdefghijklmnop", clean);
    }

    [Fact]
    public void Remove_valor_de_senha_atribuida()
    {
        var clean = Sanitizer.Clean("password=hunter2xyz e senha: \"abc12345\"", 1000);
        Assert.DoesNotContain("hunter2xyz", clean);
        Assert.DoesNotContain("abc12345", clean);
    }

    [Fact]
    public void Remove_bloco_de_chave_privada()
    {
        var clean = Sanitizer.Clean("a\n-----BEGIN RSA PRIVATE KEY-----\nMIIE...\n-----END RSA PRIVATE KEY-----\nb", 1000);
        Assert.DoesNotContain("MIIE", clean);
        Assert.Contains("a", clean);
        Assert.Contains("b", clean);
    }

    [Fact]
    public void Remove_caracteres_de_controle_e_limita_tamanho()
    {
        Assert.Equal("ab", Sanitizer.Clean("a\0b\u001b", 100));
        var truncated = Sanitizer.Clean(new string('x', 500), 100);
        Assert.True(truncated.Length < 130);
        Assert.EndsWith("[truncado]", truncated);
    }

    [Fact]
    public void Texto_comum_passa_intacto() =>
        Assert.Equal("Usar a senha do cofre, não no código.", Sanitizer.Clean("Usar a senha do cofre, não no código.", 100));
}
