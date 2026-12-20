using Memorarias.Application.Indexing;
using Memorarias.Application.Pages;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;
using Memorarias.Infrastructure.Wiki;

namespace Memorarias.Tests.Indexing;

public sealed class WikiMapsTests : IDisposable
{
    private static readonly Scope Conhecimento = Scope.ForProject("pessoal", "conhecimento", ScopeCategory.Areas);
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private Task Write(Scope scope, string path, string title, string body) =>
        _h.WritePage.ExecuteAsync(new WritePageCommand(scope, path, title, body));

    private string Wiki(params string[] parts) => _h.Dir.Combine(["wiki", .. parts]);

    private async Task Fill(string folder, int count)
    {
        for (var i = 1; i <= count; i++) await Write(Conhecimento, $"concepts/{folder}/p{i:00}.md", $"Página {i:00}", $"Texto da página {i}.");
    }

    [Fact]
    public async Task Indice_do_escopo_lista_pastas_pequenas_e_aponta_para_o_indice_das_grandes()
    {
        await Fill("musica", 3);
        await Fill("indice", WikiIndexBuilder.InlineLimit + 1);
        await Write(Conhecimento, "concepts/solta.md", "Solta", "Uma página solta.");

        var result = await _h.Rebuild.ExecuteAsync();

        var scopeIndex = await File.ReadAllTextAsync(Wiki("pessoal", "areas", "conhecimento", "_index.md"));
        Assert.Contains("# pessoal/areas/conhecimento", scopeIndex);
        Assert.Contains("- [Página 01](concepts/musica/p01.md) — Texto da página 1.", scopeIndex);
        Assert.Contains("[concepts/indice/](concepts/indice/_index.md) — 13 páginas", scopeIndex);
        Assert.DoesNotContain("concepts/indice/p05.md", scopeIndex);

        var folderIndex = await File.ReadAllTextAsync(Wiki("pessoal", "areas", "conhecimento", "concepts", "indice", "_index.md"));
        Assert.Contains("- [Página 05](p05.md)", folderIndex);
        Assert.Contains("](../../_index.md)", folderIndex);
        Assert.Equal(1, result.Scopes);
    }

    [Fact]
    public async Task Indices_de_workspace_e_da_raiz_contam_projetos_areas_e_paginas()
    {
        await Write(Conhecimento, "concepts/a.md", "A", "x");
        await Write(Scope.ForProject("pessoal", "walkerias"), "concepts/b.md", "B", "y");
        await Write(Scope.Global, "profile/c.md", "C", "z");

        await _h.Rebuild.ExecuteAsync();

        var workspace = await File.ReadAllTextAsync(Wiki("pessoal", "_index.md"));
        Assert.Contains("## projetos (1)", workspace);
        Assert.Contains("- [walkerias](projetos/walkerias/_index.md) — 1 página", workspace);
        Assert.Contains("## areas (1)", workspace);
        var root = await File.ReadAllTextAsync(Wiki("_index.md"));
        Assert.Contains("[Perfil global](_global/profile/_index.md) — 1 página", root);
        Assert.Contains("[pessoal](pessoal/_index.md) — 1 projeto, 1 área, 2 páginas", root);
    }

    [Fact]
    public async Task Refazer_sem_mudancas_nao_grava_nem_cria_commit()
    {
        await Write(Conhecimento, "concepts/a.md", "A", "x");
        await _h.Rebuild.ExecuteAsync();
        var head = Head();

        var second = await _h.Rebuild.ExecuteAsync();

        Assert.Equal(0, second.Written);
        Assert.Equal(head, Head());
    }

    [Fact]
    public async Task Indice_de_pasta_que_encolheu_e_removido()
    {
        await Fill("indice", WikiIndexBuilder.InlineLimit + 1);
        await _h.Rebuild.ExecuteAsync();
        var folderIndex = Wiki("pessoal", "areas", "conhecimento", "concepts", "indice", "_index.md");
        Assert.True(File.Exists(folderIndex));

        File.Delete(Wiki("pessoal", "areas", "conhecimento", "concepts", "indice", "p01.md"));
        File.Delete(Wiki("pessoal", "areas", "conhecimento", "concepts", "indice", "p02.md"));
        var result = await _h.Rebuild.ExecuteAsync();

        Assert.False(File.Exists(folderIndex));
        Assert.Equal(1, result.Removed);
    }

    [Fact]
    public async Task Log_so_acrescenta_e_indices_e_log_ficam_fora_da_busca()
    {
        await Write(Conhecimento, "concepts/a.md", "Alfa", "conteudo");
        await _h.Rebuild.ExecuteAsync([new LogEntry(Conhecimento, "importação de teste: 1 página")]);
        await _h.Rebuild.ExecuteAsync([new LogEntry(Conhecimento, "segunda linha")]);

        var log = await File.ReadAllTextAsync(Wiki("pessoal", "areas", "conhecimento", "_log.md"));
        Assert.Contains("- 2026-12-20 16:00 UTC — importação de teste: 1 página", log);
        Assert.True(log.IndexOf("importação de teste", StringComparison.Ordinal) < log.IndexOf("segunda linha", StringComparison.Ordinal));
        Assert.StartsWith("# Registro de pessoal/areas/conhecimento", log);
        Assert.Contains("Memorarias._\n\n- 2026-12-20", log); // lista separada do cabeçalho por linha em branco
        Assert.Contains("1 página\n- 2026-12-20 16:00 UTC — segunda linha", log); // itens seguintes colados

        var reindex = await _h.Reindex.ExecuteAsync();
        Assert.Equal(1, reindex.Pages); // só a página; _index.md e _log.md não são memória
        Assert.Empty((await _h.Search.ExecuteAsync("Registro", Conhecimento)).ProjectHits);
        Assert.Empty((await _h.Search.ExecuteAsync("Mapa gerado", Conhecimento)).ProjectHits);
    }

    [Theory]
    [InlineData("_index.md")]
    [InlineData("concepts/_log.md")]
    [InlineData("concepts/_INDEX.md")]
    public async Task Ninguem_grava_arquivo_gerado_como_pagina(string path) =>
        await Assert.ThrowsAsync<ArgumentException>(() => Write(Conhecimento, path, "x", "y"));

    [Fact]
    public async Task Sessoes_aparecem_so_como_contagem()
    {
        await Write(Conhecimento, "concepts/a.md", "A", "x");
        await Write(Conhecimento, "sessions/s1.md", "Sessão 1", "histórico");

        await _h.Rebuild.ExecuteAsync();

        var index = await File.ReadAllTextAsync(Wiki("pessoal", "areas", "conhecimento", "_index.md"));
        Assert.Contains("1 página de conhecimento; 1 sessão em `sessions/`.", index);
        Assert.DoesNotContain("s1.md", index);
    }

    [Fact]
    public async Task Gerador_recusa_caminho_que_nao_e_indice_ou_log_e_fuga_da_raiz()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _h.Wiki.WriteGeneratedAsync("pessoal/a.md", "x", default));
        await Assert.ThrowsAsync<ArgumentException>(() => _h.Wiki.WriteGeneratedAsync("../_index.md", "x", default));
        await Assert.ThrowsAsync<ArgumentException>(() => _h.Wiki.WriteGeneratedAsync("/etc/_index.md", "x", default));
    }

    [Theory]
    [InlineData("_Texto em itálico e `código`._", "Texto em itálico e código.")]
    [InlineData("# Título\n\nPrimeira linha **forte** com [link](http://x).", "Primeira linha forte com link.")]
    [InlineData("Categoria: Música\nResumo: Faixa de abertura do álbum.\n", "Faixa de abertura do álbum.")]
    [InlineData("> citação\n| tabela |\n\nCorpo de verdade", "Corpo de verdade")]
    [InlineData("", "")]
    public void Descricao_e_uma_linha_limpa(string body, string expected) =>
        Assert.Equal(expected, WikiIndexBuilder.Describe(body));

    [Fact]
    public void Descricao_longa_e_cortada_em_palavra()
    {
        var text = WikiIndexBuilder.Describe(string.Join(' ', Enumerable.Repeat("palavra", 40)));

        Assert.True(text.Length <= 112);
        Assert.EndsWith("…", text);
    }

    private string Head()
    {
        using var repo = new LibGit2Sharp.Repository(Wiki());
        return repo.Head.Tip.Sha;
    }
}
