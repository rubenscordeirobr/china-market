# Reconhecimento — AliExpress (`pt.aliexpress.com`)

> **Status: PENDENTE — o reconhecimento ao vivo (tarefa 1 do spec `01-04`) ainda NÃO foi executado.**
> Esta execução do spec foi feita **sem acesso ao site real** (sem proxy residencial BR configurado,
> smoke gated, política de não navegar sites de terceiros por padrão). Tudo neste documento e nos
> artefatos derivados é **HIPÓTESE** herdada do spec, não validada contra o site.

## O que é hipótese (e onde vive)

| Artefato | Estado |
|---|---|
| **Nome do objeto global** (`runParams` / `_d_c_.DCData` / `__AER_DATA__` / `_dida_config_`) | HIPÓTESE. Lista ordenada em `embedded.globals` de `src/ChinaMarket.Scraping.Core/Selectors/aliexpress.selectors.json` (v `2026-08-21.1`); tentada em ordem por `EmbeddedJsonExtractor`, com fallback por regex no HTML SSR. Quando o site renomear, o conserto é editar o JSON — não código. |
| **Endpoint XHR de busca** (`/fn/search-pc/index`, JSON `mods.itemList.content[]`) | HIPÓTESE (`intercept.urlGlob` da página `search`). Se existir, interceptar essa resposta é mais estável que o objeto global. |
| **Endpoint mtop de SKU/ships-from** (`mtop.aliexpress.pdp.pc.query` ao trocar "Enviar de") | HIPÓTESE (`intercept.urlGlob` da página `product`). O scraper clica na opção preferida e intercepta o recálculo em vez de reparsear o DOM. |
| **Formato do cookie `aep_usuc_f`** (`site=bra&c_tp=BRL&region=BR&b_locale=pt_BR&ups_d=1\|1\|1\|1&ups_u_t=<ms>`) | HIPÓTESE baseada no formato conhecido (`AliExpressLocale.Cookies`). Verificação de runtime: `DetectCurrency == BRL`, senão `LocaleMismatchException` (o run falha cedo). |
| **HTML do slider CAPTCHA** (`iframe punish?x5secdata`, `#baxia-dialog`, `#nc_1_n1z`) | HIPÓTESE montada dos marcadores conhecidos do anti-bot Alibaba (já presentes no `BlockDetectorOptions.CaptchaMarkers` desde o 01-01). Fixture `captcha_slider.html` é sintética. |
| **Caminhos do JSON de produto** (`productInfoComponent.subject`, `priceComponent.discountPrice.minActivityAmount`, `skuComponent.productSKUPropertyList` × `priceComponent.skuPriceList`, `sellerComponent.storeNum`, `tradeComponent.formatTradeCount`, `webGeneralFreightCalculateComponent…bizData`, `imageComponent.imagePathList`) | HIPÓTESE (tabela do spec 01-04, campos `?` podem variar); implementados em `AliExpressParser`. |
| `tests/ChinaMarket.ScraperTests/Fixtures/aliexpress/*` | Fixtures **SINTÉTICAS** escritas para casar com as hipóteses acima (cada arquivo carrega `_fixtureNote`/comentário avisando). Não são capturas reais. |

## Checklist do dia 1 (a executar com proxy residencial BR + browser headed)

1. Com o cookie fixado, abrir `https://pt.aliexpress.com/w/wholesale-fone-tws.html` e
   `https://pt.aliexpress.com/item/{id}.html` em `SelectorProbe --headed --record`.
2. No console: `Object.keys(window).filter(k => /run|dida|AER|_d_c_|__INIT/i.test(k))` → anotar qual
   objeto contém `data.root.fields` (produto) e `mods.itemList.content` (busca). Salvar
   `JSON.stringify(window[chave])` como fixture (mesmos nomes de arquivo).
3. Na busca, confirmar se a listagem também vem em XHR (`/fn/search-pc/index`) — se vier, priorizar
   a interceptação (mais estável que o objeto global).
4. Na página de produto: confirmar o seletor do grupo "Enviar de" (`data-sku-col`,
   `div[class*='sku-item']`, texto "Enviar de") e que trocar para "Brasil" dispara
   `mtop.aliexpress.pdp.pc.query`; capturar a resposta real para `mtop_shipsfrom_brasil.json`.
5. No rodapé, escolher "Brasil / BRL / Português" e **ler o cookie que o site grava** → corrigir
   `AliExpressLocale.Cookies` se o formato divergir.
6. Provocar o slider: abrir 15 páginas seguidas sem delay → capturar HTML/URL do desafio
   (`punish?x5secdata=…`, iframe `baxia-dialog`, `#nc_1_n1z`) para `captcha_slider.html` e conferir
   os marcadores do `BlockDetector` e o `CaptchaOptions.ChallengeCss`.
7. Atualizar `aliexpress.selectors.json` (**incrementar `version`**), substituir as fixtures
   sintéticas por capturas reais, rodar o smoke (`SCRAPER_SMOKE=1`) e colar prints/saída aqui.
8. Habilitar o `scrape_job` id 2 (seed 00-08, `enabled=false`) na tela de Operações só depois do
   smoke passar.

## Decisões já tomadas em código (independem do dia 1)

- **Locale antes de navegar**: `AliExpressLocale.EnsureAsync` no início de `ScrapeAsync` (idempotente);
  moeda verificada em runtime a cada busca/produto (`LocaleMismatchException` se ≠ BRL). Preços
  gravados em BRL (fx = 1 no `SupplierUpsertService`).
- **JSON embutido preferido ao DOM** (§9): busca via XHR com fallback `embedded.globals`; produto só
  via JSON embutido; ships-from via clique + interceptação mtop.
- **Preço gravado = preço base** (`minActivityAmount`, promocional vigente para todos), sem cupom e
  sem "preço para novos usuários"; `Moq = 1` (AliExpress vende por item, §2.3).
- **"Enviar de"**: default `China` (comparável com Rakumart); opção em `attributes.shipsFrom` +
  `attributes.shipsFromOptions`; "Brasil" dispensa Remessa Conforme — nota para o 02-06 usar
  `attributes.shipsFrom` no imposto. `attributes.deliveryDaysMax` gravado para a fase 02.
- **Slider CAPTCHA**: `BlockedException(Captcha)` → `SliderCaptchaHandler` (screenshot → solvers de
  API → fila humana `captcha_request` + evento Redis `captcha:requested`); sem solução, o bloqueio
  sobe e o circuit breaker pausa o domínio. Solver de API real (CapSolver) e `SliderDragSolver`
  (arrasto com trajetória humana) ficam para a fase 06 — meta operacional `captcha_rate < 2%`;
  acima disso o problema é sessão/proxy (01-02), não solver.
- **Estáticos abortados** via `RouteAsync` (`png/jpg/webp/gif/woff/woff2/mp4`): páginas de 3–6 MB
  caem para ~400 KB — custo de proxy residencial (§5.3).
- Variantes truncadas em `AliExpressOptions.MaxSkuPerProduct` (60) com `attributes.skuTruncated`.
