# Reconhecimento — Rakumart (`rakumart.com.br`)

> **Status: PENDENTE — o reconhecimento ao vivo (tarefa 1 do spec `01-03`) ainda NÃO foi executado.**
> Esta execução do spec foi feita **sem acesso ao site real** (sem proxy configurado, smoke gated,
> política de não navegar sites de terceiros por padrão). Tudo neste documento e nos artefatos
> derivados é **HIPÓTESE** herdada do spec, não validada contra o site.

## O que é hipótese (e onde vive)

| Artefato | Estado |
|---|---|
| `src/ChinaMarket.Scraping.Core/Selectors/rakumart.selectors.json` (v `2026-08-21.1`) | Seletores-HIPÓTESE do spec 01-03, expandidos com sub-seletores de tier/SKU. **Nenhum validado.** |
| `tests/ChinaMarket.ScraperTests/Fixtures/rakumart/*` | Fixtures **SINTÉTICAS**, escritas para casar com os seletores-hipótese (cada arquivo carrega um comentário avisando). Não são capturas reais. |
| Interceptação XHR (`**/api/**/search**`, jsonPath `$.data.result`; `**/goods/detail**`) | Chute plausível para um agente que espelha 1688/Taobao. |
| Estado embutido (`window.__NUXT__`/`__INITIAL_STATE__`, estrutura `goodsDetail`) | Chute; ver `RakumartParser.TryParseProductJson`. |
| Moeda | `RakumartOptions.DefaultCurrency = CNY`. Se o site exibir só BRL convertido, trocar para BRL — o parser passa a gravar `attributes.priceNote = "brl_converted_by_site"`. |

## Checklist do dia 1 (a executar com browser headed + rede)

1. Abrir `https://www.rakumart.com.br` via `SelectorProbe --headed --record` (grava HAR/trace em
   `tests/ChinaMarket.ScraperTests/Fixtures/rakumart/raw/`).
2. Buscar **"fone tws"**; DevTools → Network → Fetch/XHR; anotar endpoint(s) de listagem JSON
   (candidatos: `/api/.../search`, `/goods/search`, `/keywordSearchProduct`) e o shape da resposta.
3. Abrir 3 produtos (com variações, com faixas de preço, simples); anotar: formato do id
   (`/product/{id}` vs `?goods_id=`), moeda exibida (CNY? BRL? ambos?), MOQ, tabela de faixas,
   peso, vendedor, avaliações, estimativa de frete, existência de `__NUXT__`/`__INITIAL_STATE__`.
4. Verificar se preço/estoque exigem **login** → se sim, criar `platform_account`,
   `RequiresAccount=true` (01-02) e gravar `storageState` manualmente via `SelectorProbe --login`.
5. Atualizar `rakumart.selectors.json` (**incrementar `version`**), rodar `SelectorProbe --assert`
   (todo seletor `required` com `count > 0`) e colar a saída no PR.
6. **Substituir as fixtures sintéticas por capturas reais** (mesmos nomes de arquivo) e ajustar
   `RakumartParser`/testes ao que o site realmente devolve.
7. Confirmar/ajustar `RakumartOptions.DefaultCurrency` e registrar aqui a decisão final.
8. Avaliar contato comercial para API/planilha de catálogo (§5.2 — se existir, este scraper vira
   fallback; vira spec na fase 06).

## Decisões já tomadas em código (independem do dia 1)

- Navegação orgânica home → busca → produto; toda navegação via `PageVisit` (throttle + delay
  humano + `BlockDetector`); `BlockedException` sobe, `ParseException` conta em `items_failed` e
  grava html + screenshot em `TraceDir/{runId}/`.
- Interceptação JSON preferida, DOM como fallback (`LoadSearchPageAsync`).
- `current_price_orig` = preço do **menor tier** (MOQ); faixas completas em
  `attributes.priceTiers[]` (a fase 02 usa para custo na quantidade desejada).
- Upsert por `(platform_id, external_id)`; variantes por `sku` (ausentes → `stock=0`, nunca
  deletadas); 1 linha de `price_history` por captura com `price_brl` via `IFxRateProvider`
  (sem câmbio fresco → `price_brl = price` + warning).
- `weight_kg` ausente é preservado do scrape anterior; fallback por categoria é tarefa do 02-06.
