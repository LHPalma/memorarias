# Memorarias

Memória de longo prazo para agentes de código (Claude Code e outros), em C#/.NET.
Inspirado no [ai-memory](https://github.com/akitaonrails/ai-memory) de Fabio Akita (MIT).

Você pode encerrar um agente no meio de uma tarefa, abrir outro na mesma pasta e continuar,
sem copiar resumos à mão. O que se acumula é uma wiki em markdown, versionada em git.

## Ideia central

- **O markdown em disco é a fonte da verdade.** Páginas versionadas por supersession, histórico no git.
- **O SQLite é só um índice derivado** (busca FTS5, sessões, handoffs). Pode ser apagado e reconstruído (`Reindex`).
- **Duas camadas de memória:** perfil global (como você trabalha) e escopo workspace/projeto (conhecimento do contexto).
- **Tudo que vem de agentes é dado não confiável** e passa pelo `Sanitizer` antes de qualquer gravação.

## Estrutura (Clean Architecture)

```
src/
  Memorarias.Domain                 entidades, value objects, sanitização (sem I/O)
  Memorarias.Application            casos de uso + portas (IWikiStore, IMemoryIndex)
  Memorarias.Infrastructure.Wiki    markdown em disco, escrita atômica, git (LibGit2Sharp)
  Memorarias.Infrastructure.Sqlite  índice, writer único, FTS5
  Memorarias.Server                 API de hooks e servidor MCP (a implementar)
  Memorarias.Cli                    comando `memorarias` e composition root (a implementar)
tests/Memorarias.Tests
docs/DECISIONS.md
```

Dependências apontam para dentro: Server/Cli → Infrastructure → Application → Domain.

## Status

Pronto e testado: Domain, portas, `WritePage`, `SearchMemory`, `Reindex`, wiki com git, índice SQLite.
Próximos passos: sessões e handoff, endpoint de hooks, servidor MCP, consolidação com LLM, sincronização (Obsidian, Drive, Notion).

## Desenvolvimento

```bash
dotnet test
```

Requer o SDK do .NET 10.
