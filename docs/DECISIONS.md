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

## 2026-12-20 — Sessões, hooks e servidor

11. **Hook nunca atrapalha o agente.** `memorarias hook` sempre termina com código 0, em poucos segundos.
    Se o servidor estiver fora do ar (ou responder 429/5xx), o evento vai para um spool em disco
    (máx. 500 arquivos, 7 dias, modo 0600, segredos removidos antes de gravar) e é entregue no próximo
    `SessionStart` ou `SessionEnd`. Erros do cliente (400/401/413) não são reenviados.
12. **Idempotência.** Cada evento tem uma chave (hash do evento e do corpo, ou o cabeçalho `Idempotency-Key`).
    Reenvio vira `duplicate`; o spool não guarda o mesmo evento duas vezes.
13. **Captura mínima.** Entram prompts, edições (`Edit`, `Write`, `MultiEdit`, `NotebookEdit`) e comandos `Bash`,
    sempre sanitizados e curtos. `Read`, `Grep` e afins são ignorados (ruído e risco de vazar conteúdo de arquivos).
    Caminhos de arquivo são gravados relativos à pasta do projeto.
14. **Sessões e handoffs vivem no SQLite.** São estado operacional, não derivado da wiki. O que importa de uma
    sessão encerrada já está em `sessions/<id>.md` (wiki + git). Perder o banco perde só handoffs ainda não
    entregues e observações de sessões em andamento; o `Reindex` não mexe nessas tabelas.
15. **Fim de sessão em duas etapas.** Primeiro grava a página (wiki, índice, git); depois, numa única transação,
    marca a sessão como encerrada (só se ainda aberta) e grava o handoff. Repetir o `SessionEnd` converge sem
    duplicar página nem handoff. Sessão sem prompt nem edição não gera página nem handoff.
16. **Handoff é oferta, não ordem.** Entregue uma única vez, sempre rotulado como histórico a confirmar com o usuário.
    Uma sessão retomada (mesmo `session_id`) não recebe o próprio handoff e, ao terminar de novo, atualiza página e handoff.
17. **Servidor local e fechado.** Escuta só em 127.0.0.1; `/hook` exige `Authorization: Bearer` com token de arquivo
    (modo 0600 no Linux); corpo máximo de 1 MB; no máximo 8 requisições simultâneas, o resto leva 429 (sem fila).
18. **Escopo por pasta.** O marcador `.memorarias.toml` mais próximo vence; sem ele, a raiz do repositório git vira
    projeto do workspace `default`; sem nada, `default/geral`. Marcador inválido é ignorado, nunca derruba o hook.
19. **Distribuição.** A CLI é um `dotnet tool` (`memorarias`), igual em Windows e Linux. Native AOT fica para depois,
    se o tempo de partida do .NET incomodar nos hooks.
20. **MCP é cliente fino do servidor local.** O `memorarias mcp` (stdio, lançado pelo agente na pasta do projeto) não abre
    banco nem wiki: chama `/api/*` do servidor, que continua único dono do SQLite e do git (writer único).
    O projeto é resolvido pela pasta de trabalho do agente (`cwd`), nunca por um argumento do modelo.
21. **Superfície mínima e desconfiada.** Quatro ferramentas: `memory_search`, `memory_read_page`, `memory_list_pages`,
    `memory_write_page`. Escrita no global só em `profile/`; `sessions/` é reservado ao sistema; páginas lidas são
    truncadas em 50 mil caracteres; as descrições avisam que o conteúdo é dado, não instrução. Falhas esperadas
    (servidor fora, sem `init`, token errado) viram resultado de erro com o comando que resolve.
22. **stdout é só do protocolo.** Logs do processo MCP vão para stderr.
23. **Consolidação é um comando, não um hook.** `memorarias consolidate` chama o servidor (`/api/consolidate`), que continua
    único dono de banco e wiki. Só pega sessões encerradas e ainda não marcadas (`consolidated_at`); sessão retomada volta a
    ficar pendente. Uma rodada por vez (a segunda recebe 409). Não é ferramenta MCP: o agente não dispara sozinho.
24. **O LLM só propõe; o sistema decide.** A resposta é JSON validado: só `decisions/`, `gotchas/`, `procedures/` e `concepts/`
    (escopo projeto) e `profile/` (global, até 2 por rodada), nomes em kebab-case, até 8 páginas e 8 mil caracteres.
    `sessions/`, `_rules/`, `..` e o resto são rejeitados e listados no relatório.
25. **Nada é sobrescrito às cegas.** Página existente só é atualizada se o modelo recebeu o corpo inteiro dela (até 4 mil
    caracteres, dentro de um orçamento); senão a proposta é rejeitada. Falha do LLM ou resposta que não é JSON não grava nada
    e deixa as sessões pendentes (rodar de novo é seguro e idempotente).
26. **Sessões e páginas entram no prompt como dado.** Conteúdo escapado (`<`, `&`, `"`), regra explícita de que nada ali é
    instrução, segredos já removidos na captura. O rodapé `> Fontes: sessions/<id>.md` é escrito e mantido pelo sistema
    (o do modelo é descartado) e as páginas ganham a tag `consolidado`.
27. **Provedores.** `claude -p` (login do usuário; `--tools ""`, sem persistência de sessão, sem MCP, pasta temporária,
    prompt de sistema em arquivo, `MEMORARIAS_DISABLE_HOOKS=1` para a chamada não ser capturada como sessão) ou API da
    Anthropic (`ANTHROPIC_API_KEY`, uma nova tentativa em 429/5xx). Sem nenhum, o erro diz o que configurar.

28. **Falha de login do `claude` vira instrução.** Erro com 401 ou "authenticat" no `claude -p` acrescenta como conferir
    (`claude auth status --text`) e como evitar (`claude setup-token` + `CLAUDE_CODE_OAUTH_TOKEN` só no processo do servidor).
    O memorarias nunca lê, guarda nem repassa esse token: ele só é herdado do ambiente pelo processo filho.

29. **Importação do export de memórias do Claude (`import-claude`).** Lê uma pasta ou `.zip` (tratado como dado: sem executar
    nada, sem links simbólicos, zip com caminho fora da pasta é recusado) e grava via `/api/import`, que usa o mesmo
    `WritePage` (sanitização, versão, git) e as mesmas travas do `/api/write` (só `profile/` no global, `sessions/` reservado).
    O destino de cada arquivo vem de um **mapa** (`prefixo => global | workspace/projeto | ignorar`, prefixo mais longo vence);
    sem destino ou com colisão, nada é gravado. Páginas de projeto vão para `concepts/`, `decisions/` ou `_rules/` conforme o
    nome (assim entram na lista de títulos do contexto da sessão); o perfil e os tópicos viram `profile/`. Rodar de novo não
    altera nada. Cada página termina com a fonte (`> Fonte: export ... arquivo`) e ganha a tag `importado-claude`.

30. **Import do Notion e de memórias do Claude Code.** O mesmo `import-claude` lê também o export de Markdown do Notion
    (`--format notion`): remove o hash de 32 caracteres dos nomes, usa o primeiro `#` como título, ignora as tabelas `.csv`
    e remove as pastas que todo arquivo tem em comum. O mapa ganhou `#seção` no destino (`forte/firc#decisions`) e as memórias
    do Claude Code com `type: feedback` vão para `_rules/`. Nomes de página perdem acentos e emoji (`historia-da-europa-...`).

31. **Escopo com tipo: `workspace/tipo/nome`.** A wiki deixou de ser plana: dentro de cada workspace há `projetos/` (tem repositório;
    os hooks resolvem pela pasta de trabalho) e `areas/` (estudo, hobby, conhecimento). O tipo faz parte da identidade do escopo
    (`pessoal/projetos/rugby` e `pessoal/areas/rugby` são escopos diferentes), vem do `.memorarias.toml` (`kind`, padrão `projetos`)
    e entra nas tabelas do SQLite (migration v4: `pages` foi reconstruída preservando ids, histórico e o FTS; `sessions` e
    `handoffs` ganharam a coluna com o padrão `projetos`). O perfil global continua em `_global/profile`. Uma pasta no formato antigo
    não é indexada e o `reindex` avisa; `migrate-layout` move as pastas inteiras (renomeações no git) e recusa tudo se houver problema.

32. **Mapas e registro gerados, fora da busca.** Cada escopo tem `_index.md` ("título — descrição" e contagem; pastas com mais de 12
    páginas diretas ganham o próprio índice e o do escopo só aponta para elas), cada workspace e a raiz também, e cada escopo tem um
    `_log.md` só de acréscimos (uma linha por importação ou migração). Ideia tirada do padrão de wiki mantida por LLM (índices
    gerados por script e uma escada do geral para o específico). São gerados no fim de importação, migração e `reindex`, não a cada
    página, para não dobrar os commits; conteúdo igual não é regravado. Nomes `_index.md` e `_log.md` são reservados: nenhuma
    escrita do agente, do import ou do MCP os aceita, e o `Reindex` os ignora. Ficou de fora, de propósito, a cópia imutável
    `raw/` das fontes: a página importada já é a memória, o git guarda cada versão e a cópia duplicaria dado sensível.

33. **Importação preserva a hierarquia, sem exagero.** Numa seção com mais de 12 páginas, as pastas de origem com 2 ou mais
    páginas viram subpasta (um nível só, nome curto até o " — "); a página do tema (`Tema.md` ao lado de `Tema/`) entra na pasta
    dos filhos; pastas de uma página e seções pequenas ficam soltas. Nomes iguais em pastas diferentes são desempatados pelo nome
    da pasta de origem, e só uma colisão que isso não resolve aborta a importação.

34. **Busca semântica opcional, local e atrás de uma porta.** Respondendo à issue #8: embeddings do `multilingual-e5-small` (MIT, 100
    idiomas, 384 dimensões) rodando em ONNX Runtime na CPU, sem serviço externo; o ONNX e o tokenizador `tokenizer.json` são os únicos
    arquivos do modelo. Desligada por padrão (`MEMORARIAS_SEMANTIC=on`), porque a wiki tem dados pessoais e o modelo pesa ~470 MB.
    Os vetores ficam no próprio SQLite, presos ao hash do conteúdo (não ao id da página) e comparados por força bruta: para centenas
    de páginas são milissegundos, e uma extensão nativa de vetores seria mais uma coisa para empacotar em cada sistema. A fusão com o
    FTS5 é por Reciprocal Rank Fusion, que não depende da escala das notas. O tokenizador do .NET (`Microsoft.ML.Tokenizers`) e o
    modelo foram conferidos contra a referência em Python (`tokenizers` + `onnxruntime`): mesmos ids e cosseno > 0,9995 nos vetores
    (o teste roda com `MEMORARIAS_TEST_MODEL_DIR`; sem o modelo ele passa sem fazer nada, porque o modelo não vai para o CI).
    **Limite conhecido:** os modelos E5 dão notas altas e coladas, e os cortes (nota mínima 0,82, margem 0,04, 2 desvios acima da
    média em escopos com 30+ páginas) foram calibrados em amostras pequenas, não nos números da issue #10, que ainda não existe.
    A decisão de manter ligado por padrão fica para depois dessa avaliação. A ferramenta .NET passou a levar as bibliotecas nativas
    do ONNX Runtime (as de Android, iOS e musl são cortadas no empacotamento).

35. **MCP remoto opcional, em um segundo aplicativo.** Para usar a memória nos chats do Claude (que conectam a partir da nuvem), o `serve`
    sobe um segundo aplicativo web no mesmo processo, em outra porta de 127.0.0.1, só com `/mcp` (Streamable HTTP, sem sessão) e o OAuth.
    O túnel aponta para ele, então `/hook` e `/api` não podem ser expostos por engano; os casos de uso são os mesmos objetos, e o
    writer único continua valendo. Só existe com `MEMORARIAS_PUBLIC_URL`, e nasce só leitura (`MEMORARIAS_REMOTE_WRITE=on` liga a escrita).
    Toda rota exige token, exceto as marcadas como públicas. Se a porta do remoto falhar, a memória local sobe assim mesmo.

36. **OAuth próprio e mínimo, para um usuário.** O Claude pede OAuth (cabeçalho fixo ainda é beta restrito). Em vez de um provedor
    externo, há um servidor de autorização pequeno: metadados, registro dinâmico, código com PKCE S256 e refresh com rotação. Os retornos
    aceitos são fixos (os do Claude), então o registro não grava nada e não vira porta para encher o disco. O login é um código aleatório de
    100 bits gerado por `remote code`. Em `remote-auth.json` ficam só hashes; ele é relido a cada chamada, o que faz o `remote revoke`
    valer na hora. Um refresh token já trocado vale por mais um minuto (resposta perdida); depois disso, reapresentá-lo derruba a conexão.

37. **No remoto, o escopo é argumento.** Exceção à decisão 20: um chat não tem `cwd`. O modelo informa o escopo, mas só entre os que já
    existem, então um erro de digitação vira erro, não projeto novo. A busca em todos os escopos é só textual: os cortes da semântica
    foram calibrados dentro de um escopo, e a fusão por posição não ordena bem resultados de escopos diferentes.
