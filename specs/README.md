# Specs de Implementação — ChinaMarket (China → Brasil)

Cada pasta corresponde a uma fase do roadmap (`docs/arquitetura.md` §8). Dentro de cada pasta os specs são numerados na ordem de execução recomendada.

| Fase | Pasta | Duração | Agente principal |
|---|---|---|---|
| 0 — Fundação | `00-Fundacao/` | 1 sem | devops-infra, dotnet-core-data |
| 1 — Sourcing | `01-Sourcing/` | 2 sem | playwright-scraper |
| 2 — Benchmark | `02-Benchmark/` | 2 sem | playwright-scraper, dotnet-core-data |
| 3 — Match IA | `03-Match-IA/` | 2 sem | matching-ai |
| 4 — Dashboard | `04-Dashboard/` | 2 sem | blazor-mudblazor-ui |
| 5 — Compra | `05-Compra/` | 3 sem | purchase-bot, blazor-mudblazor-ui |
| 6 — Hardening | `06-Hardening/` | 2 sem | devops-infra, playwright-scraper |

## Formato de cada spec

```markdown
# NN — Título

| Campo | Valor |
|---|---|
| Fase | 0N — Nome |
| Agente | nome-do-agente |
| Depende de | 00-01, 00-02 (ids de specs) |
| Estimativa | Xd |
| Status | todo / doing / done |

## Objetivo
## Contexto (trechos da arquitetura relevantes)
## Escopo — dentro / fora
## Tarefas (passo a passo, com arquivos e código de referência)
## Critérios de aceite (Given/When/Then)
## Testes
## Definition of Done (checklist)
## Riscos e observações
```

IDs de spec: `FF-NN` (fase-número), ex.: `00-03` = terceiro spec da Fundação. Use-os no campo `Depende de`.
