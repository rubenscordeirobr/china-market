# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## O que é este repositório

Repositório de **planejamento** do ChinaMarket (plataforma de arbitragem China → Brasil). Hoje contém
apenas `docs/`, `specs/` e `.claude/agents/` — **nenhum código .NET existe ainda**, e não é um repositório git.

A solução `ChinaMarket.slnx` com `src/` e `tests/` será criada **na raiz deste repositório** pelo spec
`specs/00-Fundacao/01-solucao-e-projetos.md`. (O `mkdir -p chinamarket && cd chinamarket` do passo 2 daquele
spec é resquício: `docker-compose.yml`, os Dockerfiles e o `.dockerignore` dos specs seguintes assumem a
solução na raiz, ao lado de `docs/` e `specs/`.)

Fonte de verdade arquitetural: [docs/arquitetura.md](docs/arquitetura.md) (v1.2). Cada spec cita as seções que
o embasam; a §10 (ADRs) explica os *porquês* das restrições abaixo.

Idioma: docs, specs e comentários em pt-BR; identificadores de código em inglês.

## Fluxo de trabalho orientado a specs

55 specs em `specs/FF-Fase/NN-nome.md`, todos com `Status: todo`. O cabeçalho de cada um traz
`Fase`, `Agente`, `Depende de` (ids `FF-NN`, ex.: `00-03`), `Estimativa` e `Status`.

1. `chinamarket-orchestrator` lê o spec, confirma que as dependências estão `done` e delega pelo campo `Agente`.
2. O agente especialista implementa seguindo as seções **Tarefas** e **Critérios de aceite**.
3. `qa-reviewer` valida o **Definition of Done** e roda build/testes.
4. O `Status` no cabeçalho do spec é atualizado para `done`.

Nunca inicie um spec cujas dependências não estejam concluídas. Os specs trazem **código de referência pronto**
(arquivos `.csproj`, YAML, C#, SQL) — siga-os literalmente em vez de reinventar.
Versões de pacote existem em **um só lugar**: `Directory.Packages.props` (Central Package Management);
nenhum `PackageReference` pode ter atributo `Version`.

Agentes disponíveis e o que cada um toca: [.claude/agents/README.md](.claude/agents/README.md).

## Arquitetura em uma tela

App **interna**, sem API REST. Um único projeto compartilhado (`ChinaMarket.Core`) com entidades,
`AppDbContext` e contratos de mensagens; tudo o mais depende dele.

```
ChinaMarket.Web (Blazor Interactive Server + MudBlazor)
  └─ hospeda: Serviços de Aplicação · SignalR Hubs · Hangfire Server · Identity
ChinaMarket.Matching        motor de match IA (usado por Web e Worker)
ChinaMarket.Scraping.Core   Playwright, SessionManager, AntiBot, BlockDetector
ChinaMarket.Worker.{Supplier,Marketplace,Purchase}   Worker Services independentes
```

Fluxo de dados: scrapers coletam fornecedor (Rakumart/AliExpress) e marketplace (ML/Shopee) →
funil de match (normalização → pgvector cos ≥ 0.80 → filtro determinístico → LLM juiz) → `opportunity`
com margem calculada → usuário clica "Comprar" → `PurchaseRequested` na fila → Purchase Worker
adiciona ao carrinho e **para para aprovação humana**.

Comunicação Web ↔ Workers, apenas por dois canais:
- **RabbitMQ (MassTransit)** para comandos: filas `scrape.supplier`, `scrape.marketplace`, `match`, `purchase`.
- **Redis Pub/Sub** (`orders:progress`) para eventos de progresso; um `BackgroundService` no Web repassa
  ao `IHubContext<OrderHub>` (grupo `order:{id}`). Workers não falam SignalR diretamente.

Banco: PostgreSQL 17 com **pgvector** (embeddings de título) e **TimescaleDB** (`price_history` é hypertable).

## Restrições inegociáveis

Violação = reprovação automática no `qa-reviewer` (e no job "Checagens arquiteturais" do CI):

- **Sem API REST**, sem Controller/Minimal API de negócio. Sem `*Repository`, sem MediatR — EF Core já é UoW.
- Componentes `.razor` **nunca** injetam `AppDbContext`. Eles injetam serviços de `Services/`, que usam
  `IDbContextFactory<AppDbContext>` e criam um contexto curto por método
  (`await using var db = await factory.CreateDbContextAsync(ct)`). Leitura sempre `AsNoTracking()` + projeção
  para `record` DTO; componentes nunca guardam entidades.
- **SQLite é proibido em qualquer contexto**, inclusive testes. Testes de dados usam Testcontainers com
  `timescale/timescaledb-ha:pg17`.
- UI exclusivamente **MudBlazor** (sem Bootstrap, sem React/WASM); `@rendermode InteractiveServer` nas páginas interativas.
- Seletores de scraping vivem em `Selectors/{site}.selectors.json` — **nenhum seletor hard-coded em C#**;
  XPath absoluto proibido; prefira interceptar XHR/JSON a parsear DOM.
- O bot de compra **nunca** clica em pagar. Duas paradas humanas: aprovar checkout após `AddedToCart`,
  e `AwaitingPayment` antes do pagamento.
- Entidades: configuração via `IEntityTypeConfiguration<T>` em `Data/Configurations/`, nunca DataAnnotations;
  enums persistidos como `string` (`HasConversion<string>()`); tabelas/colunas snake_case via `EFCore.NamingConventions`.
- Segredos nunca em `appsettings*.json`: `.env` (gitignored) + `dotnet user-secrets` em dev.
- Thresholds, tolerâncias, alíquotas e comissões vêm de `IOptions`/tabelas versionadas — nunca constantes hard-coded.
- `TreatWarningsAsErrors` e `csharp_style_namespace_declarations = file_scoped:error`: warning e namespace em bloco quebram o build.

## Comandos

Válidos a partir da conclusão da fase `00-Fundacao`.

```bash
docker compose --profile infra up -d      # postgres + redis + rabbitmq + seq
docker compose ps                          # todos devem ficar healthy
docker compose --profile app up -d         # web (espera a infra ficar healthy)
docker compose --profile workers up -d
```

```bash
dotnet build -c Release -warnaserror
dotnet test
dotnet build src/ChinaMarket.Web           # build de um projeto só
```

Um teste ou grupo específico (todos os testes carregam `[Trait("Category", …)]`):

```bash
dotnet test tests/ChinaMarket.UnitTests --filter Category=Purchase
dotnet test tests/ChinaMarket.UnitTests --filter "FullyQualifiedName~OrderStateMachineTests.Nome_Do_Teste"
dotnet test tests/ChinaMarket.ScraperTests --filter "Category!=Smoke"
```

Categorias em uso: `Data`, `Web`, `WebIntegration`, `Matching`, `Purchase`, `Parser`, `ScrapingCore`,
`Sessions`, `Browser`, `Messaging`, `Pipeline`, `Pricing`, `Fx`, `Integration`, `Detector`, `Ops`.
Duas nunca rodam por padrão: **`Smoke`** (abre página real; exige `SCRAPER_SMOKE=1`) e **`Live`**
(chama LLM real; exige `OPENAI_API_KEY`).

Migrations (o projeto de startup é sempre o Web):

```bash
dotnet ef migrations add <Nome> -p src/ChinaMarket.Core -s src/ChinaMarket.Web -o Migrations
dotnet ef migrations script -p src/ChinaMarket.Core -s src/ChinaMarket.Web --idempotent -o check.sql
dotnet ef migrations has-pending-model-changes -p src/ChinaMarket.Core -s src/ChinaMarket.Web
```

Nunca edite uma migration já aplicada — crie outra.

URLs de dev: Web `http://localhost:8080` · Hangfire `/hangfire` · RabbitMQ `http://localhost:15672` ·
Seq `http://localhost:8081`.

## Armadilhas conhecidas

- **Playwright**: a versão de `Microsoft.Playwright` no CPM tem de ser idêntica à tag da imagem
  `mcr.microsoft.com/playwright/dotnet:v<versão>-jammy` em `src/Worker.Dockerfile`. O CI compara as duas com
  `grep`; divergência só aparece em runtime como "Executable doesn't exist".
- **Template Blazor**: `dotnet new blazor --auth Individual` gera Identity com SQLite. Remover
  `Data/ApplicationDbContext.cs`, `Data/Migrations/` e `app.db`; o Identity real vai para o `AppDbContext` em `00-05`.
- **MudBlazor 8.x**: a API de `MudDataGrid` mudou em relação à 7.x — não copiar exemplos antigos.
- **Projetos fora do grafo inicial**: fases posteriores introduzem `ChinaMarket.Worker.Matching` (`03-06`),
  `tests/ChinaMarket.WebTests` (`04-08`) e `tests/ChinaMarket.PurchaseTests` (`05-08`), que não constam da
  tabela de referências do `00-01`. Ao chegar nesses specs, acrescente-os ao `.slnx`, ao CI e aos Dockerfiles.
- **`_to_delete/`**: cópia antiga do plano (nome anterior "arbihub"). Não leia nem edite; os specs válidos
  estão em `specs/`.
