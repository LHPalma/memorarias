# Decisões de design

Registro curto do que foi decidido e por quê. Cada item pode ser revisto, mas com data e motivo.

## 2026-12-20 — Decisões iniciais

1. **Markdown manda, SQLite deriva.** A wiki em disco (repositório git) é a fonte da verdade.
   O índice é reconstruível com `Reindex`; por isso não entra em backup nem no git.
2. **Writer único.** Toda mutação do SQLite passa por uma thread dedicada (`SqliteDatabase.WriteAsync`).
   Leituras usam conexões próprias (modo WAL).
3. **Ordem de escrita:** arquivo → índice → checkpoint git. Conteúdo idêntico não cria versão.
4. **Duas camadas de memória.** `_global/profile` (como o usuário trabalha) e `<workspace>/<projeto>`.
   Precedência: pedido na conversa > regras do repositório > memória do projeto > perfil global.
   O perfil global só recebe entradas por pedido explícito.
5. **Um usuário.** Modo equipe fica para depois (autorização entra como camada de Application).
6. **Clean Architecture.** Sem MediatR, CQRS completo, repositório genérico ou AutoMapper.
   Interface só onde há variação real (LLM, sincronização, wiki, índice).
7. **Onde mora cada interface.** Portas consumidas pelo Application e implementadas na Infrastructure
   ficam no Application (para não inverter a dependência). Interface com uma única implementação
   no mesmo projeto fica no mesmo arquivo da classe.
8. **Segurança de entrada.** `PagePath` valida todo caminho (sem `..`, absoluto, oculto ou `\`); a wiki
   confina escrita à raiz e recusa link simbólico; o `Sanitizer` remove segredos e caracteres de controle;
   a busca FTS5 monta a consulta com termos entre aspas, sem operadores vindos do usuário.
9. **Formato da página.** Frontmatter simples (`title`, `version`, `updated`, `tags`), legível no Obsidian.
   Arquivos sem frontmatter (editados à mão) continuam válidos.
10. **Backup e portabilidade.** O repositório git da wiki é enviado a um remoto privado.
    No outro PC: clonar e rodar `Reindex`.
