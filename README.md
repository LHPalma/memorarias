# Memorarias

Memória de longo prazo para agentes de código (Claude Code e outros), em C#/.NET.
Inspirado no [ai-memory](https://github.com/akitaonrails/ai-memory) de Fabio Akita (MIT).

Você pode encerrar um agente no meio de uma tarefa, abrir outro na mesma pasta e continuar,
sem copiar resumos à mão. O que se acumula é uma wiki em markdown, versionada em git.

## Ideia central

- **O markdown em disco é a fonte da verdade.** Páginas versionadas por supersession, histórico no git.
- **O SQLite é só um índice derivado** (busca FTS5, sessões, handoffs). Pode ser apagado e reconstruído (`Reindex`).
- **Duas camadas de memória:** perfil global (como você trabalha) e escopo `workspace/tipo/nome` (conhecimento do contexto), com tipo `projetos` ou `areas`.
- **Tudo que vem de agentes é dado não confiável** e passa pelo `Sanitizer` antes de qualquer gravação.

## Estrutura (Clean Architecture)

```
src/
  Memorarias.Domain                 entidades, value objects, sanitização (sem I/O)
  Memorarias.Application            casos de uso + portas (IWikiStore, IMemoryIndex)
  Memorarias.Infrastructure.Wiki    markdown em disco, escrita atômica, git (LibGit2Sharp)
  Memorarias.Infrastructure.Llm     clientes de LLM (CLI do Claude Code e API da Anthropic)
  Memorarias.Infrastructure.Sqlite  índice, writer único, FTS5
  Memorarias.Server                 servidor local (ASP.NET) com /hook, composition root e autenticação
  Memorarias.Cli                    comando `memorarias` (dotnet tool): serve, hook, mcp, remote, consolidate, import-claude, import-history, snapshot-docs, init, search, reindex, migrate-layout
tests/Memorarias.Tests
docs/DECISIONS.md
```

Dependências apontam para dentro: Server/Cli → Infrastructure → Application → Domain.

## Status

Pronto e testado (Windows e Linux no CI):
- Wiki em markdown com git, índice SQLite com busca FTS5, `Reindex`.
- Duas camadas de memória (perfil global e workspace/tipo/nome) com `.memorarias.toml`.
- Sessões: captura por hooks do Claude Code, resumo da sessão na wiki e handoff para a próxima sessão.
- Servidor local autenticado (`/hook`, `/hook/batch`, `/api/*`) e CLI com spool offline.
- Servidor MCP (`memorarias mcp`, stdio): o agente busca, lê, lista e grava notas (`memory_search`,
  `memory_read_page`, `memory_list_pages`, `memory_write_page`).
- MCP remoto opcional (`/mcp` por HTTP com login OAuth), para usar a memória em qualquer chat do Claude; desligado por padrão.

- Consolidação com LLM (`memorarias consolidate`): lê as sessões encerradas e grava decisões, armadilhas,
  procedimentos e conceitos como páginas da wiki, com a lista das sessões de origem.

- Busca semântica opcional e local (`memorarias semantic`), fundida com o FTS5; desligada por padrão.

Próximos passos:
sincronização (Obsidian, Drive, Notion) e outros agentes além do Claude Code.

## Como usar

```bash
dotnet pack src/Memorarias.Cli -c Release -o ./nupkg
dotnet tool install -g --add-source ./nupkg Memorarias.Cli

memorarias init      # cria ~/.memorarias, o token e mostra o bloco de hooks para ~/.claude/settings.json
memorarias serve     # servidor em 127.0.0.1:47474 (deixe rodando)
```

Cole o bloco de hooks que o `init` mostra em `~/.claude/settings.json` (Windows: `%USERPROFILE%\.claude\settings.json`).
Para separar projetos, crie um `.memorarias.toml` na raiz do repositório:

```toml
workspace = "forte"
project = "firc"
```

Sem o arquivo, vale o mapa de pastas `~/.memorarias/scopes.map` (uma regra por linha, a pasta mais específica ganha, relido quando muda):

```
C:\Users\voce\Documents\GitHub\financarias => pessoal/projetos/financarias
C:\Users\voce\Documents\GitHub\musica       => pessoal/areas/musica
```

Sem mapa também, o projeto é a raiz do repositório git, dentro do workspace `default`. O marcador aceita ainda `kind = "areas"`
para um assunto sem repositório (estudo, hobby); o padrão é `projetos`.

### Como a wiki fica em disco

```
wiki/
  _index.md                      mapa da raiz (gerado)
  _global/profile/profile/       perfil global
  pessoal/
    _index.md                    mapa do workspace (gerado)
    projetos/walkerias/          o que tem repositório
      _index.md  _log.md         mapa e registro do escopo (gerados)
      concepts/ decisions/ gotchas/ procedures/ _rules/ sessions/
    areas/conhecimento/          o que não tem repositório
      concepts/musica/           subpastas por assunto; as pastas grandes ganham o próprio _index.md
```

Os `_index.md` listam "título — descrição" e a contagem de páginas; uma pasta com mais de 12 páginas aponta para o próprio
índice em vez de listar tudo. O `_log.md` só recebe linhas novas (uma por importação, migração ou consolidação). Os dois são
gerados pelo sistema, não entram na busca e não aceitam escrita pelo agente. Eles são refeitos no fim de uma importação, de uma
migração e do `memorarias reindex`, nunca a cada página gravada.

Uma wiki do formato antigo (`workspace/projeto`, sem a pasta de tipo) continua no disco, mas fica fora do índice até migrar:

```bash
memorarias migrate-layout --map tipos.txt --dry-run   # mostra o que mudaria
memorarias migrate-layout --map tipos.txt             # com o servidor parado
```

O mapa tem linhas `workspace/nome => areas` (o que não aparece nele vira `projetos`). A migração só move pastas inteiras, então
o git as registra como renomeações e o histórico de cada página continua; ela recusa tudo se houver um problema (destino já
existente, nome inválido), faz um commit na wiki (sem push) e reindexa.

Para o agente usar a memória como ferramenta (no Windows e no Linux):

```bash
claude mcp add memorarias -- memorarias mcp
```

O projeto vem da pasta onde o agente está rodando, não do que o modelo diz. Gravar no perfil global só é
aceito para caminhos em `profile/`, e o texto que volta das ferramentas é histórico a confirmar, nunca ordem.

### Em todos os chats do Claude (MCP remoto)

O app do Claude só conecta em um endereço público, em HTTPS na porta 443, e a conexão parte da nuvem da Anthropic. O `serve` abre
para isso uma segunda porta local, que só tem o `/mcp` e o login; `/hook` e `/api` não existem nela. Quem a publica é um túnel seu.

```bash
memorarias remote code                                  # gera o código de acesso (aparece uma vez só; guarde no gerenciador de senhas)
tailscale funnel --bg 47475                             # um túnel com endereço fixo; ele mostra o https://...ts.net
export MEMORARIAS_PUBLIC_URL=https://SEU-ENDERECO       # PowerShell: $env:MEMORARIAS_PUBLIC_URL = "https://SEU-ENDERECO"
memorarias serve                                        # reinicie o servidor com a variável definida
```

Serve qualquer túnel que entregue HTTPS em um endereço fixo (o Cloudflare Tunnel com domínio próprio, por exemplo). **Aponte para a 47475,
nunca para a 47474.** Depois, no Claude, adicione um conector personalizado com `https://SEU-ENDERECO/mcp` e digite o código de acesso na
página que abrir. Os chats só alcançam a memória com o computador ligado e o servidor e o túnel no ar.

| Variável (no ambiente do `serve`) | Para quê |
| - | - |
| `MEMORARIAS_PUBLIC_URL` | endereço público, sem caminho; sem ela o remoto não existe |
| `MEMORARIAS_REMOTE_PORT` | porta local do túnel (padrão 47475) |
| `MEMORARIAS_REMOTE_WRITE=on` | liga o `memory_write_page`; o padrão é só leitura |

- Um chat não tem pasta de trabalho, então as ferramentas recebem o escopo (`financarias`, `pessoal/areas/rugby` ou `global`), e há o
  `memory_list_scopes` para descobri-los. Sem escopo, `memory_search` procura em todos, só pela busca textual.
- Quem entra lê **a wiki inteira**, de todos os workspaces, inclusive o perfil global. O que o chat lê passa pela nuvem da Anthropic.
- O código aceita um login novo; cada conexão se renova sozinha e cai após 60 dias sem uso. `memorarias remote status` lista as conexões e
  `memorarias remote revoke` derruba todas na hora. Suspeitou do código? Rode `remote code` e depois `remote revoke`.

Consolidação (depois de algumas sessões):

```bash
memorarias consolidate --dry-run   # mostra o que gravaria, sem gravar
memorarias consolidate             # grava e marca as sessões como consolidadas (--limit N, padrão 10)
```

Quem chama o LLM é o servidor (`serve`). Por padrão ele usa o `claude` do PATH (o seu login do Claude Code,
sem ferramentas, sem sessão salva e com os hooks desligados); sem ele, usa `ANTHROPIC_API_KEY`.
`MEMORARIAS_LLM=claude-cli|anthropic|none` força a escolha e `MEMORARIAS_LLM_MODEL` troca o modelo.
O texto das sessões (já sem segredos) é enviado ao provedor escolhido.

### Importar memórias do Claude

```bash
memorarias import-claude claude-memory-AAAA-MM-DD.zip --map mapa.txt --dry-run   # só mostra o plano
memorarias import-claude claude-memory-AAAA-MM-DD.zip --map mapa.txt             # grava (o servidor precisa estar rodando)
```

O mapa tem uma regra por linha, `prefixo => destino`, onde o prefixo é um caminho do export (`topics`, `areas/firc-crm.md`,
`projects/FIRC CRM`) e o destino é `global`, `workspace/projeto`, `workspace/areas/nome` ou `ignorar`. Sem `--map`, só `profile.md`, `preferences.md`
e `topics/` são importados (para o perfil global). Se algum arquivo ficar sem destino, nada é gravado. É seguro rodar de novo. O destino pode levar uma seção (`forte/firc#decisions`) e `ignorar` deixa um arquivo de fora.
Para um export de Markdown do Notion use `--format notion` (tira o hash dos nomes, usa o `#` como título e ignora os `.csv`).
Num export com pastas (Notion), a hierarquia vira subpasta: quando uma seção de um escopo passa de 12 páginas, as pastas de origem com
duas ou mais páginas viram subpastas (`concepts/musica/...`), e a página de um tema entra na pasta dos filhos. O rodapé de cada página diz de onde ela veio; troque o texto com `--source "docs do repositório X"` quando a pasta não for um export de memórias do Claude.

### Importar o histórico do Claude Code

Os hooks só capturam sessões novas. Para trazer as conversas antigas (`~/.claude/projects/*/*.jsonl`):

```bash
memorarias import-history --dry-run             # lista as sessões e quantos pedidos e ferramentas cada uma tem
memorarias import-history --since 2026-06-01    # envia como eventos de sessão, com a data original
memorarias consolidate --dry-run --limit 3      # só então o LLM extrai decisões, armadilhas e procedimentos
```

Entram apenas os pedidos do usuário e as ferramentas que alteram arquivos ou rodam comandos, o mesmo que os hooks capturam
(com os segredos removidos). Respostas, raciocínio, saídas de ferramenta e subagentes ficam de fora. Repetir o comando não duplica nada.
A pasta de cada sessão decide o escopo (marcador, depois `scopes.map`, depois a raiz do git). `--dry-run` mostra o destino de cada sessão e `--only-mapped` traz só as pastas do `scopes.map`.

### Cópia de documentos (`raw/`)

Os resumos de SRS e ADRs ficam na wiki; o original continua no repositório. Para guardar também uma cópia completa, fora da busca
e do contexto das sessões:

```bash
memorarias snapshot-docs C:\\repos\\loja --dry-run           # lista o que seria copiado (texto até 512 KB, no máximo 20 MB)
memorarias snapshot-docs C:\\repos\\loja --path docs         # copia para <escopo>/raw/docs/ (pare o servidor antes)
```

A pasta `raw/` é reservada: nenhuma página pode ter esse nome, nada nela é indexado, e ela vai no git da wiki. A cópia é um espelho
(o que sumiu da origem sai dela) e ganha ao lado `raw/docs.origem.txt` com o repositório (sem usuário nem senha), o ramo e o commit.
O escopo vem do marcador, do `scopes.map` ou de `--to workspace/projeto`.

### Páginas recusadas na consolidação

O modelo só pode gravar em `concepts/`, `decisions/`, `gotchas/` e `procedures/`. Erro de forma não derruba o conteúdo:

1. Erros evidentes são corrigidos sozinhos (caixa, acento, seção no singular ou em português como `gotcha/`, `_` ou espaço no nome, falta de `.md`). O relatório traz uma linha `nota: caminho corrigido: a → b`.
2. O que sobrar (pasta inexistente, título vazio, corpo grande demais) volta ao modelo uma vez, só essas páginas, com o motivo da recusa.
3. Se ainda assim não passar, o relatório mostra `ATENÇÃO: ... descartado` e o comando sai com código 1.

Limite de páginas por rodada, caminho repetido e escopo inválido não são reenviados.

### Busca semântica (opcional)

A busca padrão é textual (FTS5): ela só acha o que tem as palavras da consulta. A busca semântica acrescenta páginas que falam do
mesmo assunto com outras palavras (procurar "ORM" acha a página que só diz "migrations"). Vem **desligada**, e quando ligada roda
**toda na sua máquina**: nenhum texto da wiki sai dela. A única rede usada é o download do modelo, que você manda fazer.

```
memorarias semantic download     # baixa o modelo multilingual-e5-small em ONNX (~490 MB, licença MIT) para ~/.memorarias/models
# defina MEMORARIAS_SEMANTIC=on no ambiente do servidor e reinicie `memorarias serve`
memorarias semantic sync         # calcula os vetores que faltam (o servidor também faz isso sozinho, em segundo plano)
memorarias semantic status       # quantas páginas já têm vetores
memorarias semantic explain "consulta" --cwd PASTA   # nota de cada página para a consulta, com e sem os cortes
```

Como funciona: cada página vira até 12 trechos de ~1.200 caracteres (com o título), e cada trecho vira um vetor de 384 números,
guardado no mesmo SQLite (tabela `page_vectors`, presa ao hash do conteúdo, então `reindex` não refaz o cálculo). A consulta vira um
vetor e a lista das páginas mais parecidas é **fundida** com a lista do FTS5 por Reciprocal Rank Fusion; quem aparece nas duas sobe.
`raw/` continua fora do índice, inclusive do semântico. Se o modelo não estiver instalado ou falhar, a busca textual segue
funcionando e o resultado traz um aviso.

Os modelos desta família dão notas altas e coladas até para textos sem relação, então um resultado só vetorial entra se passar em
três cortes: nota mínima (`MEMORARIAS_SEMANTIC_MIN`, padrão 0,82), distância máxima até a melhor nota (`MEMORARIAS_SEMANTIC_MARGIN`,
padrão 0,04) e, em escopos com 30 páginas ou mais, estar 2 desvios-padrão acima da média das notas do escopo. Esses números vieram
de amostras pequenas: use `semantic explain` na sua wiki antes de confiar neles. A pasta do modelo pode ser trocada com
`MEMORARIAS_EMBED_MODEL_DIR`. Cada passagem leva ~50 ms em CPU; a primeira sincronização de uma wiki com centenas de páginas leva
alguns minutos, e depois só o que mudou é recalculado.

### Autenticação do LLM

O `claude -p` usa o login guardado do Claude Code, que expira (`claude auth status --text` mostra quando). Se a
consolidação falhar com `401`, entre de novo com `/login`. Para rodar sem depender do navegador, gere um token de um ano
com `claude setup-token` e defina `CLAUDE_CODE_OAUTH_TOKEN` **só no terminal em que roda `memorarias serve`**
(PowerShell: `$env:CLAUDE_CODE_OAUTH_TOKEN = "<token>"`, entre aspas; Bash: `export CLAUDE_CODE_OAUTH_TOKEN=<token>`).

- O token só dá acesso a inferência (não abre Remote Control nem conectores do claude.ai) e deve ser tratado como senha:
  nada de `settings.json`, repositório ou variável permanente do sistema.
- Precedência do Claude Code: `ANTHROPIC_API_KEY` vence o token, e o token vence o login guardado. Definido globalmente,
  ele passaria a valer também para o seu `claude` interativo, sem aviso.
- Teste antes: `"Responda só OK" | claude -p --tools ""`. Há relatos de 401 com setup-token em algumas versões;
  nesse caso use `ANTHROPIC_API_KEY` com `MEMORARIAS_LLM=anthropic`.

Outros comandos: `memorarias search "texto"` e `memorarias reindex` (reconstrói o índice SQLite e os `_index.md`).
Se o servidor estiver fora do ar, os hooks guardam os eventos num spool local (sem segredos) e entregam depois.

Variáveis: `MEMORARIAS_HOME` (pasta de dados) e `MEMORARIAS_PORT`.

## Desenvolvimento

```bash
dotnet test
```

Requer o SDK do .NET 10.
