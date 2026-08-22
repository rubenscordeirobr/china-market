# 02-07 — Oportunidades preliminares: `OpportunityRecalcJob`, matches manuais e telas de Taxas/Câmbio

| Campo | Valor |
|---|---|
| Fase | 02 — Benchmark |
| Agente | blazor-mudblazor-ui |
| Depende de | 00-05 (Hangfire), 00-06 (Web shell, Identity, MudBlazor), 01-05 (supplier_product populado), 02-04 (marketplace_listing populado), 02-05 (seller.score), 02-06 (`MarginCalculator`, `RuleSetProvider`, `IFxRateProvider`, `tax_rule`/`fee_rule`) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Fechar o ciclo da Fase 2 tornando a margem visível: (1) `OpportunityRecalcJob` recalcula `opportunity` para todo `product_match` com status `confirmed` ou `auto`; (2) tela simples de **Match manual** para o operador ligar um `supplier_product` a um `marketplace_listing` enquanto o motor de IA (Fase 3) não existe; (3) página **Configurações de Taxas** para versionar `tax_rule`/`fee_rule`; (4) página **Câmbio** com cotação atual e histórico.

## Contexto

- `docs/arquitetura.md` §2.1/§2.2: `product_match` (`status auto|confirmed|rejected|review`, `method manual`), `opportunity` (1 por match, `computed_at`).
- §2.3: fórmula e nota de versionamento de `tax_rule`/`fee_rule`.
- §1.3: serviços de aplicação com `IDbContextFactory`, `AsNoTracking`, DTOs `record`; componentes nunca tocam o `DbContext`.
- §6.1: MudBlazor (`MudDataGrid` ServerData, `MudDialog`, `MudSnackbar`, `MudForm` + FluentValidation), ApexCharts para gráficos.
- Agente `blazor-mudblazor-ui`: páginas em `Components/Pages/`, diálogos em `Components/Dialogs/`, `[Authorize]`, botões `Disabled="_busy"`.

## Escopo

**Dentro**
- `OpportunityService.RecalculateAsync(matchId)` e `OpportunityRecalcJob` (Hangfire, a cada 6 h após seller score, e sob demanda).
- `ManualMatchService` + página `/matches/manual` (busca listing por título/URL, seleciona supplier product, cria match `confirmed/manual`).
- `PricingRulesService` + página `/config/taxas` (grids de `tax_rule` e `fee_rule`, diálogo "Nova versão").
- `FxService` + página `/config/cambio` (cotação atual USD/CNY, fonte, idade, gráfico 30 dias, botão "Atualizar agora").
- Listagem mínima `/oportunidades` (tabela só-leitura com colunas principais) — a versão completa é da Fase 4.

**Fora**
- Match automático, fila de revisão (Fase 3), botão Comprar (Fase 5), edição de categorias/keywords.

## Tarefas

### 1. `OpportunityService` (Web/Services)

```csharp
public sealed record OpportunityRow(long Id, long MatchId, string SupplierTitle, string ListingTitle, PlatformCode Marketplace,
    decimal LandedCostBrl, decimal SellPriceBrl, decimal NetMarginBrl, decimal MarginPct, decimal OpportunityScore, DateTimeOffset ComputedAt);

public sealed class OpportunityService(IDbContextFactory<AppDbContext> factory, MarginCalculator calc, RuleSetProvider rules,
                                       IFxRateProvider fx, IOptions<PricingOptions> pricing, TimeProvider clock)
{
    public async Task<int> RecalculateAllAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var ids = await db.ProductMatches.AsNoTracking()
            .Where(m => m.Status == MatchStatus.Confirmed || m.Status == MatchStatus.Auto).Select(m => m.Id).ToListAsync(ct);
        var n = 0;
        foreach (var id in ids) { if (await RecalculateAsync(id, ct)) n++; }
        return n;
    }

    public async Task<bool> RecalculateAsync(long matchId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var m = await db.ProductMatches.AsNoTracking()
            .Where(x => x.Id == matchId)
            .Select(x => new
            {
                x.Id, x.SupplierProductId, x.MarketplaceListingId,
                Sp = new { x.SupplierProduct.CurrentPriceOrig, x.SupplierProduct.Currency, x.SupplierProduct.ShippingEstimateBrl, x.SupplierProduct.Moq },
                L  = new { x.MarketplaceListing.CurrentPriceBrl, x.MarketplaceListing.ListingType, x.MarketplaceListing.SoldCount,
                           Platform = x.MarketplaceListing.Platform.Code, SellerScore = x.MarketplaceListing.Seller!.Score ?? 0m }
            }).FirstOrDefaultAsync(ct);
        if (m is null) return false;

        var quote = await fx.GetAsync(m.Sp.Currency, ct);
        var usd   = m.Sp.Currency == "USD" ? quote : await fx.GetAsync("USD", ct);
        var rate  = quote.Rate * (1 + pricing.Value.FxSpreadPct);                       // spread cartão/remessa
        var sold30 = await SoldLast30dAsync(db, m.MarketplaceListingId, m.L.SoldCount, ct);

        var input = new MarginInput(m.Sp.CurrentPriceOrig, m.Sp.Currency, rate, usd.Rate * (1 + pricing.Value.FxSpreadPct),
            m.Sp.ShippingEstimateBrl ?? pricing.Value.DefaultInboundShippingBrl, Math.Max(m.Sp.Moq, 1),
            m.L.CurrentPriceBrl, m.L.Platform, m.L.ListingType,
            m.L.Platform == PlatformCode.MercadoLivre && m.L.CurrentPriceBrl >= 79m ? pricing.Value.DefaultOutboundShippingBrl : 0m,
            sold30, m.L.SellerScore);

        var r = calc.Calculate(input, await rules.GetAsync(DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), ct));

        var opp = await db.Opportunities.FirstOrDefaultAsync(o => o.ProductMatchId == matchId, ct) ?? db.Opportunities.Add(new Opportunity { ProductMatchId = matchId }).Entity;
        opp.CostUnitBrl = r.CostUnitBrl; opp.LandedCostBrl = r.LandedCostBrl; opp.SellPriceBrl = m.L.CurrentPriceBrl;
        opp.MarketplaceFeeBrl = r.MarketplaceFeeBrl; opp.NetMarginBrl = r.NetMarginBrl; opp.MarginPct = Math.Round(r.MarginPct * 100, 2);
        opp.DemandScore = r.DemandScore; opp.OpportunityScore = r.OpportunityScore; opp.ComputedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return true;
    }

    // sold_30d = sold_count atual − sold_count mais antigo dentro de 30 dias no price_history (fallback: 0 se só há 1 captura)
    private static async Task<int> SoldLast30dAsync(AppDbContext db, long listingId, int? soldNow, CancellationToken ct)
    {
        if (soldNow is null) return 0;
        var since = DateTimeOffset.UtcNow.AddDays(-30);
        var oldest = await db.PriceHistories.AsNoTracking()
            .Where(p => p.EntityType == "marketplace_listing" && p.EntityId == listingId && p.CapturedAt >= since && p.SoldCount != null)
            .OrderBy(p => p.CapturedAt).Select(p => p.SoldCount).FirstOrDefaultAsync(ct);
        return oldest is null ? 0 : Math.Max(soldNow.Value - oldest.Value, 0);
    }

    public async Task<GridData<OpportunityRow>> SearchAsync(GridState<OpportunityRow> state, CancellationToken ct) { /* AsNoTracking + Select + OrderByDescending(OpportunityScore) + Skip/Take */ }
}
```
`PricingOptions` (`appsettings`): `FxSpreadPct=0.04`, `DefaultOutboundShippingBrl=22`, `DefaultInboundShippingBrl=15`.

### 2. Job

`src/ChinaMarket.Web/Jobs/OpportunityRecalcJob.cs`: `[DisableConcurrentExecution(900)] RunAsync` → `OpportunityService.RecalculateAllAsync`; `RecurringJob.AddOrUpdate("opportunity-recalc", ..., "0 */6 * * *")` — corre 30 min antes do `seller-score-recalc` (`30 */6`)? **Não**: deve correr depois. Registrar `"15 1,7,13,19 * * *"` (seller score em `30 0,6,12,18`). Também disparado em `BackgroundJob.Enqueue` quando uma regra de taxa é versionada ou um match manual é criado (só o match: `RecalculateAsync(id)`).

### 3. Match manual

`Services/ManualMatchService.cs`
```csharp
public sealed record ListingPick(long Id, string Title, decimal PriceBrl, PlatformCode Platform, string Url, int? SoldCount);
public sealed record SupplierPick(long Id, string Title, decimal PriceOrig, string Currency, int Moq, string Url);

public sealed class ManualMatchService(IDbContextFactory<AppDbContext> factory, IBackgroundJobClient jobs)
{
    public async Task<IReadOnlyList<ListingPick>> SearchListingsAsync(string term, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var t = term.Trim();
        return await db.MarketplaceListings.AsNoTracking()
            .Where(l => l.Url == t || l.ExternalId == t || EF.Functions.ILike(l.TitleRaw, $"%{t}%"))
            .OrderByDescending(l => l.SoldCount).Take(20)
            .Select(l => new ListingPick(l.Id, l.TitleRaw, l.CurrentPriceBrl, l.Platform.Code, l.Url, l.SoldCount)).ToListAsync(ct);
    }

    public async Task<long> CreateAsync(long supplierProductId, long listingId, Guid userId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var existing = await db.ProductMatches.FirstOrDefaultAsync(m => m.SupplierProductId == supplierProductId && m.MarketplaceListingId == listingId, ct);
        if (existing is not null)
        {
            if (existing.Status == MatchStatus.Confirmed) return existing.Id;
            existing.Status = MatchStatus.Confirmed; existing.ReviewedBy = userId;          // reabilita rejeitado/review
        }
        else
        {
            existing = new ProductMatch { SupplierProductId = supplierProductId, MarketplaceListingId = listingId, SimilarityScore = 1m,
                                          Status = MatchStatus.Confirmed, Method = "manual", ReviewedBy = userId, CreatedAt = DateTimeOffset.UtcNow };
            db.ProductMatches.Add(existing);
        }
        await db.SaveChangesAsync(ct);
        jobs.Enqueue<OpportunityService>(s => s.RecalculateAsync(existing.Id, CancellationToken.None));
        return existing.Id;
    }
}
```
`Components/Pages/Matches/ManualMatch.razor` (`@page "/matches/manual"`, `[Authorize]`): `MudAutocomplete<SupplierPick>` (busca por título) + `MudTextField` para termo/URL do listing → `MudTable<ListingPick>` com botão "Vincular" → `MudDialog` de confirmação mostrando os dois títulos, preços e câmbio atual → `ISnackbar` "Match criado; oportunidade será recalculada".

### 4. Configurações de Taxas

`Services/PricingRulesService.cs`: `GetTaxRulesAsync(bool onlyActive)`, `GetFeeRulesAsync(bool onlyActive)`, `CreateTaxRuleVersionAsync(TaxRuleEdit)`, `CreateFeeRuleVersionAsync(FeeRuleEdit)`. Regra de versionamento: nova linha com `ValidFrom = edit.ValidFrom`; a linha vigente anterior com mesma chave (`Code+Uf` ou `Platform+ListingType+faixa`) recebe `ValidTo = edit.ValidFrom.AddDays(-1)`; **nunca** `UPDATE` de `Rate`/`CommissionPct`. Após salvar, `jobs.Enqueue<OpportunityRecalcJob>(j => j.RunAsync(default))` e `IMemoryCache.Remove("rules:*")` (usar `CancellationChangeToken` no `RuleSetProvider`).

`Components/Pages/Config/PricingRules.razor` (`@page "/config/taxas"`, `[Authorize(Roles="Admin")]`):
```razor
<MudTabs>
  <MudTabPanel Text="Impostos">
    <MudSwitch @bind-Value="_onlyActiveTax" Label="Somente vigentes" />
    <MudDataGrid T="TaxRuleRow" Items="_taxRules" Dense="true">
      <Columns>
        <PropertyColumn Property="x => x.Code" /> <PropertyColumn Property="x => x.Uf" Title="UF" />
        <PropertyColumn Property="x => x.Rate" Format="P2" Title="Alíquota" /> <PropertyColumn Property="x => x.BaseMode" />
        <PropertyColumn Property="x => x.ThresholdMinUsd" Title="> US$" /> <PropertyColumn Property="x => x.ThresholdMaxUsd" Title="≤ US$" />
        <PropertyColumn Property="x => x.DeductionUsd" Title="Dedução US$" />
        <PropertyColumn Property="x => x.ValidFrom" Format="dd/MM/yyyy" /> <PropertyColumn Property="x => x.ValidTo" Format="dd/MM/yyyy" />
        <TemplateColumn><CellTemplate><MudIconButton Icon="@Icons.Material.Filled.ContentCopy" Title="Nova versão" OnClick="() => NewTaxVersion(context.Item)" Disabled="_busy" /></CellTemplate></TemplateColumn>
      </Columns>
    </MudDataGrid>
  </MudTabPanel>
  <MudTabPanel Text="Comissões"> @* grid análogo para FeeRuleRow *@ </MudTabPanel>
</MudTabs>
```
`Components/Dialogs/TaxRuleVersionDialog.razor` / `FeeRuleVersionDialog.razor`: `MudForm` com `TaxRuleEditValidator` (FluentValidation: `Rate` entre 0 e 1; `ValidFrom >= hoje`; `ThresholdMin < ThresholdMax`; `CommissionPct` 0..0.5; `FixedFeeBrl >= 0`). Exibe um **preview**: "Exemplo A (fone TWS) com estas regras → landed R$ X, margem Y%" chamando `MarginCalculator` com o `RuleSet` proposto em memória.

### 5. Câmbio

`Services/FxService.cs`: `GetCurrentAsync()` → `IReadOnlyList<FxQuote>` (USD, CNY via `IFxRateProvider`), `GetHistoryAsync(pair, days)` → `List<(DateTimeOffset At, decimal Rate, string Source)>` de `fx_rate`, `RefreshNowAsync()` → remove chaves `fx:*` do Redis e chama `GetAsync` para cada moeda.

`Components/Pages/Config/FxRates.razor` (`@page "/config/cambio"`):
- 2 `MudPaper` com `MudText Typo.h4` da cotação, `MudChip` com fonte e "há N min" (`MudChip Color="Warning"` se `Stale`), spread aplicado (`PricingOptions.FxSpreadPct`) e taxa efetiva.
- `ApexChart<FxPoint>` linha USD e CNY (eixo duplo) últimos 30 dias; `MudSelect` de período (7/30/90).
- `MudButton` "Atualizar agora" (`Disabled="_busy"`) → `FxService.RefreshNowAsync` → `Snackbar`.

### 6. Oportunidades (mínima)

`Components/Pages/Opportunities.razor` (`@page "/oportunidades"`): `MudDataGrid<OpportunityRow>` ServerData → `OpportunityService.SearchAsync`, colunas: títulos, marketplace (`MudChip`), landed, venda, margem R$, margem % (`MudProgressLinear` verde ≥ 30%, amarelo 10–30, vermelho < 10), score, `ComputedAt`. Filtro `MinMargin` (`MudSlider`). Sem botão Comprar (Fase 5).

## Critérios de aceite

- **Given** match `confirmed` com supplier CNY 35 / frete 120 / MOQ 10 e listing ML clássico R$129.90 com seller.score 0.65, câmbio CNY 0.75 e spread 4% (→ 0.78) **When** `RecalculateAsync` **Then** `opportunity.landed_cost_brl = 56.82`, `net_margin_brl = 35.49`, `margin_pct = 62.46` (exemplo A do 02-06).
- **Given** match `rejected` ou `review` **Then** não gera/atualiza `opportunity`.
- **Given** mesma match recalculada 2× **Then** 1 linha em `opportunity` (update, não insert).
- **Given** operador vincula supplier X ao listing Y **Then** `product_match(status=confirmed, method=manual, reviewed_by=user)` e job de recálculo enfileirado; vincular de novo retorna o mesmo id.
- **Given** nova versão de `ICMS` com `ValidFrom = amanhã` e `Rate 0.18` **Then** linha antiga recebe `ValidTo = hoje`; cálculo de hoje continua 17%; `OpportunityRecalcJob` enfileirado.
- **Given** formulário com `Rate = 1.5` **Then** validação impede salvar e mostra mensagem.
- **Given** AwesomeAPI e BCB fora e última taxa com 3 h **Then** página Câmbio mostra chip "stale" amarelo, sem exceção.
- **Given** componente `.razor` **Then** não injeta `AppDbContext` (revisão do qa-reviewer).

## Testes

- `OpportunityServiceTests` (Testcontainers Postgres, `Category=Integration`): `RecalculatesExampleA`, `SkipsRejected`, `UpsertsSingleRow`, `SoldLast30d_UsesOldestInWindow`, `SoldLast30d_ZeroWhenSingleCapture`.
- `ManualMatchServiceTests` (Testcontainers PostgreSQL): `CreatesConfirmedManual`, `IdempotentOnDuplicate`, `ReactivatesRejected`, `EnqueuesRecalc` (fake `IBackgroundJobClient`).
- `PricingRulesServiceTests`: `NewVersionClosesPrevious`, `NeverMutatesRate`, `InvalidatesRuleCache`.
- `TaxRuleEditValidatorTests`, `FeeRuleEditValidatorTests`.
- bUnit (`Category=Web`): `PricingRules_RendersTabs`, `FxRates_ShowsStaleChip`, `Opportunities_ColorsMarginBar`.

## Definition of Done

- [ ] `OpportunityService`, `ManualMatchService`, `PricingRulesService`, `FxService` em `Services/` registrados `AddScoped` em `Program.cs`.
- [ ] `OpportunityRecalcJob` recorrente (após seller score) e sob demanda; visível no `/hangfire`.
- [ ] Páginas `/matches/manual`, `/config/taxas`, `/config/cambio`, `/oportunidades` com `[Authorize]`, MudBlazor apenas, itens no `NavMenu`.
- [ ] Versionamento de regras sem update de alíquota (teste `NeverMutatesRate`).
- [ ] Preview de margem no diálogo usando exemplo A.
- [ ] `dotnet build src/ChinaMarket.Web` limpo; `dotnet test tests/ChinaMarket.UnitTests --filter Category=Web|Category=Pricing` verde; smoke manual: criar match, ver oportunidade em < 1 min.

## Riscos e observações

- `sold_count_30d` só fica confiável após 30 dias de histórico; até lá `demand_score` tende a 0 — documentar na UI (tooltip "histórico insuficiente").
- `ShippingEstimateBrl` do fornecedor pode ser nulo (AliExpress por item vs Rakumart por lote); o default `DefaultInboundShippingBrl` é uma aproximação grosseira; tornar editável por produto na Fase 4.
- Recalcular todas as oportunidades a cada 6 h é barato agora (centenas); quando houver dezenas de milhares, recalcular apenas matches cujo preço/câmbio mudou (`price_history` recente).
- Blazor Server: todas as operações longas (`RecalculateAllAsync`) vão para Hangfire, nunca no circuito; páginas só enfileiram e mostram `Snackbar`.
