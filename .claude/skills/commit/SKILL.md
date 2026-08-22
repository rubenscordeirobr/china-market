---
name: commit
description: Cria commits pequenos e coesos, agrupando as mudanças por contexto (um assunto por commit) em vez de commitar tudo de uma vez. Use quando o usuário pedir para commitar, "faz o commit", "commita as mudanças", "quebra em commits", ou ao final de um spec/feature com muitos arquivos alterados.
allowed-tools: Bash, Read, Grep, Glob
---

# Commit granular

Objetivo: **histórico legível**. Cada commit responde uma única pergunta ("o que mudou e por quê")
e pode ser revertido sozinho. `git add -A && git commit -m "updates"` é o que este skill existe para evitar.

## Regra de ouro

> Se a mensagem do commit precisa da palavra **"e"** para descrever mudanças não relacionadas,
> são dois commits.

## Procedimento

### 1. Levantar o estado
```bash
git status --porcelain
git diff --stat
git diff --stat --cached
```
Se houver algo já em stage que não pertence ao primeiro commit planejado, rode `git reset` para
limpar o índice antes de começar (isso não altera os arquivos).

### 2. Entender o conteúdo, não só os nomes
Leia o diff real dos arquivos antes de agrupar — nome de arquivo não revela intenção:
```bash
git diff -- <caminho>            # arquivos rastreados
git diff --stat -- <caminho>
```
Para arquivos novos (`??`), leia o arquivo (`cat`/`sed -n '1,80p'`) para saber o que ele é.

### 3. Agrupar por contexto
Monte **antes de commitar** um plano: lista de commits, cada um com os arquivos e a mensagem.
Critérios de agrupamento, na ordem:

1. **Unidade funcional** — a mudança e o que ela exige para compilar/rodar
   (entidade + sua `IEntityTypeConfiguration` + a migration; componente `.razor` + o serviço que ele injeta).
2. **Camada/projeto** — `src/ChinaMarket.Core`, `src/ChinaMarket.Web`, `tests/…`, `infra/`, `docs/`.
3. **Tipo de mudança** — feat, fix, refactor, chore, docs, test, build, ci.

Separe **sempre** em commits próprios:
- infraestrutura/tooling (`.gitignore`, `.editorconfig`, `Directory.*.props`, `docker-compose.yml`, `.github/`);
- documentação e specs (`docs/`, `specs/`, `README.md`, `CLAUDE.md`);
- formatação/rename em massa (não misture com mudança de comportamento — o diff fica ilegível);
- correções de bug (revert isolado é o motivo de existirem sozinhas).

Testes ficam **junto** com o código que testam, não em um commit "adiciona testes" no fim.

Tamanho alvo: 1–8 arquivos por commit. Mais que isso, justifique — normalmente é o scaffolding
inicial de um projeto (`dotnet new`), que é aceitável commitar inteiro.

### 4. Commitar, um grupo por vez
```bash
git add <arquivos exatos do grupo>
git status --short          # confira: só o que você quer está em stage
git commit -m "<mensagem>"
```
Nunca `git add -A`, nunca `git add .`, nunca `git commit -a`. Liste os caminhos.
Repita para o próximo grupo. Ao final, `git status` deve estar limpo (ou só com o que
foi deliberadamente deixado de fora — e nesse caso avise o usuário).

### 5. Conferir o resultado
```bash
git log --oneline -n 10
```

## Mensagem

Conventional Commits, **assunto em inglês** (identificadores e histórico são em inglês;
docs/specs são pt-BR):

```
<tipo>(<escopo>): <assunto no imperativo, minúsculo, sem ponto final, ≤ 72 chars>

<corpo opcional, em pt-BR: o PORQUÊ, não o o-quê — o diff já mostra o quê>
```

- **tipo**: `feat`, `fix`, `refactor`, `perf`, `test`, `docs`, `build`, `ci`, `chore`.
- **escopo**: o projeto ou área — `core`, `web`, `matching`, `scraping`, `worker.purchase`,
  `infra`, `ci`, `docs`, ou o id do spec (`00-03`) quando o commit fecha um spec.
- **assunto**: imperativo ("add", "fix", "extract"), não gerúndio nem passado.

Corpo quando: a decisão não é óbvia pelo diff, há trade-off, ou o commit fecha um spec
(cite `specs/00-Fundacao/01-solucao-e-projetos.md`).

Bons:
```
feat(core): add opportunity entity with margin fields
fix(scraping): retry rakumart list page on transient 503
build: enable central package management
docs(specs): mark 00-03 as done
```
Ruins: `update files`, `wip`, `fixes`, `feat: various changes`, `commit inicial de tudo`.

## Regras deste repositório

- **Nunca** commite `.env`, segredos, `appsettings*.Development.json` com credenciais, `app.db`,
  `bin/`, `obj/`, `node_modules/`. Se aparecerem em `git status`, o `.gitignore` está errado —
  avise em vez de commitar.
- **Nunca** commite nada de `_to_delete/`.
- **Não** faça `git push` a menos que o usuário peça explicitamente.
- Se estiver na branch default e o usuário pedir push, crie uma branch antes.
- Não use `--no-verify`; se um hook falhar, corrija a causa.
- Rode `dotnet build -c Release -warnaserror` antes da série de commits quando houver mudança em
  `src/` — não commite código que não compila. (Se o usuário pediu commit de trabalho parcial,
  respeite e diga que não validou o build.)
- Termine toda mensagem de commit com:
  ```
  Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>
  ```

## Repositório sem commits ainda

Estado atual deste repo. Ordem sugerida para o primeiro histórico (um commit cada):
`.gitignore` → `.editorconfig`/`Directory.Build.props`/`Directory.Packages.props`/`global.json` →
`CLAUDE.md`/`README.md` → `docs/` → `specs/` → `.claude/` → `docker-compose.yml`/`infra/`/Dockerfiles →
`.github/` → `ChinaMarket.slnx` + `src/` (por projeto) → `tests/` (por projeto) → `scripts/`/`tools/`.

## Mensagens longas no PowerShell

Assunto simples: `git commit -m "feat(core): add opportunity entity"`.
Com corpo, use here-string **single-quoted** com `'@` na coluna 0:
```powershell
git commit -m @'
feat(core): add opportunity entity with margin fields

Margem é calculada na escrita para permitir índice e ordenação
sem recomputar a cada consulta.

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>
'@
```
