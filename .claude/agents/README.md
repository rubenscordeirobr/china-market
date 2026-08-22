# Agentes de Implementação — ChinaMarket

Agentes do Claude Code especializados por área da arquitetura. Cada agente conhece
`docs/arquitetura.md` e os specs da pasta `specs/`. Use-os a partir do Claude Code na raiz do repositório:

| Agente | Quando usar | Projetos que toca |
|---|---|---|
| `chinamarket-orchestrator` | Planejar/executar uma fase inteira do roadmap, distribuir specs aos demais agentes | todos (somente leitura + delegação) |
| `dotnet-core-data` | Entidades EF Core, `AppDbContext`, migrations, mensagens da fila, `MarginCalculator` | `ChinaMarket.Core` |
| `blazor-mudblazor-ui` | Páginas, componentes, diálogos, serviços de aplicação, SignalR hubs | `ChinaMarket.Web` |
| `playwright-scraper` | Scrapers Rakumart/AliExpress/ML/Shopee, parsers, SessionManager, anti-bot | `ChinaMarket.Scraping.Core`, `Worker.Supplier`, `Worker.Marketplace` |
| `matching-ai` | Normalizador, embeddings, pgvector, LLM juiz, fila de revisão | `ChinaMarket.Matching` |
| `purchase-bot` | Pipeline de compra, máquina de estados, evidências, Redis Pub/Sub → SignalR | `Worker.Purchase`, `ChinaMarket.Web/Hubs` |
| `devops-infra` | Docker Compose, Hangfire, Redis, RabbitMQ, observabilidade, CI | raiz, `docker-compose.yml`, `.github/` |
| `qa-reviewer` | Revisão de PR, testes unitários/fixtures HAR, checklist de DoD de cada spec | `tests/` |

Fluxo recomendado por spec:

1. `chinamarket-orchestrator` lê o spec, confirma dependências (`Depende de:`) concluídas e delega.
2. O agente especialista implementa seguindo a seção **Tarefas** e **Critérios de aceite**.
3. `qa-reviewer` valida o **Definition of Done** e roda `dotnet build && dotnet test`.
