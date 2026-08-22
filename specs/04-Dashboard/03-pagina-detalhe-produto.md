# 04-03 — Página de Detalhe do Produto (`/produtos/{id}`)

| Campo | Valor |
|---|---|
| Fase | 04 — Dashboard |
| Agente | blazor-mudblazor-ui |
| Depende de | 04-01 (tema/componentes), 04-02 (link a partir do grid), 01-* (`price_history` hypertable, `product_variant`), 03-* (`MatchReviewService.ConfirmAsync/RejectAsync`) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Página de detalhe de um `supplier_product` com `MudTabs`: **Resumo** (imagem, atributos, melhor oportunidade), **Variações** (`product_variant`), **Histórico de preço** (ApexChart linha dupla fornecedor × marketplace, agregado com `time_bucket` do TimescaleDB), **Matches/anúncios** (tabela de anúncios correlatos com link externo e ações Confirmar/Rejeitar) e **Vendedor** (`seller` com `MudRating`).

## Contexto (trechos da arquitetura relevantes)

- §6 tela 2: "gráfico de histórico de preço (fornecedor × marketplace), distribuição de vendedores, link para todos os anúncios correlatos, botão Confirmar/Rejeitar match".
- §6.1 mapa: "`MudGrid`/`MudPaper`, `ApexChart` (linha dupla fornecedor × marketplace), `MudTable` de anúncios correlatos, `MudRating` (vendedor), `MudTabs` (Variações, Histórico, Matches)". Pacote `Blazor-ApexCharts 3.x`.
- §6.1 serviços: `OpportunityService.GetDetailAsync(id)`, `GetPriceHistoryAsync(productId, days)`; `MatchReviewService.ConfirmAsync(id, userId)`, `RejectAsync(id, userId)`.
- §2.2: `price_history (entity_type, entity_id, price_brl, captured_at)` é hypertable com índice `(entity_type, entity_id, captured_at DESC)`.
- §3.2 estágio 6: "Cada confirmação/rejeição humana no dashboard vira exemplo rotulado" — as ações daqui reutilizam o serviço da Fase 3.

## Escopo

**Dentro**
- `Services/ProductDetailService.cs` (`GetAsync`, `GetVariantsAsync`, `GetMatchesAsync`, `GetSellerAsync`) com DTOs records.
- `Services/PriceHistoryService.cs` com `GetSeriesAsync` usando `time_bucket` via `SqlQuery<T>`.
- `Components/Pages/ProductDetail.razor` + sub-componentes `Components/Shared/PriceHistoryChart.razor` e `Components/Shared/MatchesTable.razor`.
- Ações confirmar/rejeitar chamando `MatchReviewService` existente; recálculo da tab após ação.

**Fora**
- Fila de revisão lado a lado (já existe da Fase 3).
- Edição de atributos do produto.
- Gráfico de distribuição de vendedores por faixa de preço (nice-to-have, Fase 6).

## Tarefas

### 1. DTOs — `Services/Products/ProductDetailModels.cs`

```csharp
public sealed record ProductDetailDto(long Id, string Platform, string ExternalId, string Url, string TitleRaw, string TitleNormalized,
    string? ImageUrl, int Moq, decimal CurrentPriceOrig, string Currency, decimal? ShippingEstimateBrl, decimal? WeightKg,
    string Status, DateTimeOffset? LastScrapedAt, string? CategoryName, string? Group, IReadOnlyDictionary<string, string> Attributes,
    BestOpportunityDto? Best);
public sealed record BestOpportunityDto(long OpportunityId, decimal LandedCostBrl, decimal SellPriceBrl, decimal NetMarginBrl, decimal MarginPct, decimal? Score);
public sealed record VariantDto(long Id, string? Sku, string OptionsJson, decimal PriceOrig, int? Stock);
public sealed record MatchRowDto(long MatchId, long ListingId, string Platform, string Title, string Url, string? ImageUrl,
    decimal PriceBrl, int? SoldCount, decimal? Rating, bool FreeShipping, decimal Similarity, decimal? Confidence, string Status,
    string? RationaleJson, decimal? MarginPct);
public sealed record SellerDto(long Id, string Platform, string? Name, decimal? Rating, int ReviewsCount, int SalesCount, decimal? Score, DateTimeOffset UpdatedAt);
public sealed record PricePoint(DateTimeOffset Bucket, decimal AvgPriceBrl, decimal MinPriceBrl, decimal MaxPriceBrl);
public sealed record PriceSeries(IReadOnlyList<PricePoint> Supplier, IReadOnlyList<PricePoint> Marketplace);
```

### 2. `Services/ProductDetailService.cs`

```csharp
public sealed class ProductDetailService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<ProductDetailDto?> GetAsync(long id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var p = await db.SupplierProducts.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new
            {
                x.Id, Platform = x.Platform.Code, x.ExternalId, x.Url, x.TitleRaw, x.TitleNormalized, x.ImageUrl, x.Moq,
                x.CurrentPriceOrig, x.Currency, x.ShippingEstimateBrl, x.WeightKg, x.Status, x.LastScrapedAt,
                CategoryName = x.Category != null ? x.Category.Name : null, Group = x.Category != null ? x.Category.Group : null,
                x.Attributes,
                Best = db.Opportunities.Where(o => o.Match.SupplierProductId == x.Id && o.Match.Status != "rejected")
                        .OrderByDescending(o => o.OpportunityScore)
                        .Select(o => new BestOpportunityDto(o.Id, o.LandedCostBrl, o.SellPriceBrl, o.NetMarginBrl, o.MarginPct, o.OpportunityScore))
                        .FirstOrDefault()
            }).FirstOrDefaultAsync(ct);
        if (p is null) return null;
        var attrs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(p.Attributes ?? "{}")?
            .ToDictionary(k => k.Key, v => v.Value.ToString()) ?? new();
        return new(p.Id, p.Platform, p.ExternalId, p.Url, p.TitleRaw, p.TitleNormalized, p.ImageUrl, p.Moq, p.CurrentPriceOrig, p.Currency,
            p.ShippingEstimateBrl, p.WeightKg, p.Status, p.LastScrapedAt, p.CategoryName, p.Group, attrs, p.Best);
    }

    public async Task<IReadOnlyList<VariantDto>> GetVariantsAsync(long productId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ProductVariants.AsNoTracking().Where(v => v.SupplierProductId == productId)
            .OrderBy(v => v.Sku)
            .Select(v => new VariantDto(v.Id, v.Sku, v.Options ?? "{}", v.PriceOrig, v.Stock)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MatchRowDto>> GetMatchesAsync(long productId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ProductMatches.AsNoTracking().Where(m => m.SupplierProductId == productId)
            .OrderByDescending(m => m.Status == "confirmed").ThenByDescending(m => m.LlmConfidence).ThenByDescending(m => m.SimilarityScore)
            .Select(m => new MatchRowDto(m.Id, m.MarketplaceListingId, m.MarketplaceListing.Platform.Code, m.MarketplaceListing.TitleRaw,
                m.MarketplaceListing.Url, m.MarketplaceListing.ImageUrl, m.MarketplaceListing.CurrentPriceBrl, m.MarketplaceListing.SoldCount,
                m.MarketplaceListing.Rating, m.MarketplaceListing.FreeShipping, m.SimilarityScore, m.LlmConfidence, m.Status, m.LlmRationale,
                db.Opportunities.Where(o => o.ProductMatchId == m.Id).Select(o => (decimal?)o.MarginPct).FirstOrDefault()))
            .ToListAsync(ct);
    }

    public async Task<SellerDto?> GetSellerAsync(long productId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.SupplierProducts.AsNoTracking().Where(p => p.Id == productId && p.Seller != null)
            .Select(p => new SellerDto(p.Seller!.Id, p.Seller.Platform.Code, p.Seller.Name, p.Seller.Rating, p.Seller.ReviewsCount,
                p.Seller.SalesCount, p.Seller.Score, p.Seller.UpdatedAt)).FirstOrDefaultAsync(ct);
    }
}
```

### 3. `Services/PriceHistoryService.cs` — `time_bucket`

```csharp
public sealed class PriceHistoryService(IDbContextFactory<AppDbContext> factory)
{
    private sealed record BucketRow(DateTime Bucket, decimal Avg, decimal Min, decimal Max);

    public async Task<PriceSeries> GetSeriesAsync(long supplierProductId, long? listingId, int days, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var bucket = days <= 14 ? "1 hour" : days <= 90 ? "1 day" : "1 week";
        var since = DateTimeOffset.UtcNow.AddDays(-days);

        var supplier = await QueryAsync(db, "supplier_product", supplierProductId, bucket, since, ct);
        var marketplace = listingId is null ? [] : await QueryAsync(db, "marketplace_listing", listingId.Value, bucket, since, ct);
        return new(supplier, marketplace);
    }

    private static async Task<IReadOnlyList<PricePoint>> QueryAsync(AppDbContext db, string entityType, long entityId, string bucket, DateTimeOffset since, CancellationToken ct)
    {
        // bucket é escolhido de uma lista fechada acima — seguro interpolar; os demais valores vão parametrizados
        var rows = await db.Database.SqlQuery<BucketRow>($"""
            SELECT time_bucket({bucket}::interval, captured_at) AS "Bucket",
                   avg(price_brl)::numeric(12,2) AS "Avg", min(price_brl)::numeric(12,2) AS "Min", max(price_brl)::numeric(12,2) AS "Max"
            FROM price_history
            WHERE entity_type = {entityType} AND entity_id = {entityId} AND captured_at >= {since}
            GROUP BY 1 ORDER BY 1
            """).ToListAsync(ct);
        return rows.Select(r => new PricePoint(new DateTimeOffset(DateTime.SpecifyKind(r.Bucket, DateTimeKind.Utc)), r.Avg, r.Min, r.Max)).ToList();
    }
}
```

`SqlQuery` com string interpolada gera parâmetros (`$1..$4`) — sem injeção. Verificar no log que `bucket` foi parametrizado como `text` e o cast `::interval` aplicado.

### 4. `Components/Shared/PriceHistoryChart.razor`

```razor
@using ApexCharts
<ApexChart @ref="_chart" TItem="PricePoint" Title="" Options="_opts" Height="320">
    <ApexPointSeries TItem="PricePoint" Items="Series.Supplier" Name="Fornecedor (landed R$)" SeriesType="SeriesType.Line"
                     XValue="@(p => p.Bucket.ToLocalTime())" YValue="@(p => p.AvgPriceBrl)" />
    <ApexPointSeries TItem="PricePoint" Items="Series.Marketplace" Name="Marketplace (R$)" SeriesType="SeriesType.Line"
                     XValue="@(p => p.Bucket.ToLocalTime())" YValue="@(p => p.AvgPriceBrl)" />
</ApexChart>

@code {
    [Parameter, EditorRequired] public PriceSeries Series { get; set; } = new([], []);
    private ApexChart<PricePoint>? _chart;
    private readonly ApexChartOptions<PricePoint> _opts = new()
    {
        Chart = new Chart { Toolbar = new Toolbar { Show = false }, Animations = new Animations { Enabled = false }, Background = "transparent" },
        Colors = [ChinaMarket.Web.Theme.ChinaMarketTheme.MarginLow, ChinaMarket.Web.Theme.ChinaMarketTheme.MarginHigh],
        Stroke = new Stroke { Curve = Curve.Smooth, Width = 2 },
        Xaxis = new XAxis { Type = XAxisType.Datetime, Labels = new XAxisLabels { DatetimeUTC = false } },
        Yaxis = [new YAxis { Labels = new YAxisLabels { Formatter = "function(v){return 'R$ ' + v.toLocaleString('pt-BR',{minimumFractionDigits:2});}" } }],
        Tooltip = new Tooltip { X = new TooltipX { Format = "dd/MM HH:mm" }, Shared = true },
        Legend = new Legend { Position = LegendPosition.Top },
        Theme = new Theme { Mode = Mode.Light }, // MainLayout injeta a cor via CascadingValue<bool> IsDark → reconfigura
    };

    protected override async Task OnParametersSetAsync()
    {
        if (_chart is not null) await _chart.UpdateSeriesAsync(true);
    }
}
```

> Dark mode: `MainLayout` expõe `<CascadingValue Value="_dark" Name="IsDark">`; o chart lê `[CascadingParameter(Name="IsDark")] bool IsDark` e ajusta `_opts.Theme.Mode` + `UpdateOptionsAsync`. Detalhar no 04-01 se ainda não houver.

### 5. `Components/Pages/ProductDetail.razor`

```razor
@page "/produtos/{Id:long}"
@rendermode InteractiveServer
@attribute [Authorize]
@inject ProductDetailService Products
@inject PriceHistoryService Prices
@inject MatchReviewService Review
@inject ISnackbar Snackbar
@inject AuthenticationStateProvider Auth

<PageTitle>@(_p?.TitleRaw ?? "Produto") — ChinaMarket</PageTitle>

@if (_p is null)
{
    @if (_notFound) { <MudAlert Severity="Severity.Warning">Produto não encontrado.</MudAlert> }
    else { <MudProgressLinear Indeterminate="true" Color="Color.Primary" /> }
    return;
}

<PageHeader Title="@_p.TitleRaw" Subtitle="@($"{_p.CategoryName} · MOQ {_p.Moq} · atualizado {_p.LastScrapedAt?.ToLocalTime():dd/MM HH:mm}")">
    <Actions>
        <PlatformIcon Code="@_p.Platform" />
        <MudButton Href="@_p.Url" Target="_blank" Variant="Variant.Outlined" EndIcon="@Icons.Material.Filled.OpenInNew">Abrir no fornecedor</MudButton>
        @if (_p.Best is not null)
        {
            <MudButton Href="@($"/oportunidades?q={Uri.EscapeDataString(_p.TitleNormalized[..Math.Min(40, _p.TitleNormalized.Length)])}")" Variant="Variant.Filled" Color="Color.Primary">Ver oportunidade</MudButton>
        }
    </Actions>
</PageHeader>

<MudTabs Elevation="1" Rounded="true" ApplyEffectsToContainer="true" PanelClass="pa-4" @bind-ActivePanelIndex="_tab">
    <MudTabPanel Text="Resumo" Icon="@Icons.Material.Filled.Info">
        <MudGrid>
            <MudItem xs="12" md="4">
                <MudImage Src="@(_p.ImageUrl ?? "/img/placeholder.png")" Fluid="true" Class="rounded" Alt="@_p.TitleRaw" />
            </MudItem>
            <MudItem xs="12" md="4">
                <MudText Typo="Typo.h6" Class="mb-2">Dados do fornecedor</MudText>
                <MudSimpleTable Dense="true" Elevation="0"><tbody>
                    <tr><td>Preço</td><td class="text-right"><MoneyText Value="_p.CurrentPriceOrig" Currency="@_p.Currency" Decimals="4" /></td></tr>
                    <tr><td>Frete estimado</td><td class="text-right"><MoneyText Value="_p.ShippingEstimateBrl" /></td></tr>
                    <tr><td>Peso</td><td class="text-right">@(_p.WeightKg?.ToString("N3")) kg</td></tr>
                    <tr><td>Status</td><td class="text-right"><MudChip T="string" Size="Size.Small" Color="@(_p.Status == "active" ? Color.Success : Color.Default)">@_p.Status</MudChip></td></tr>
                </tbody></MudSimpleTable>
                <MudText Typo="Typo.h6" Class="mt-4 mb-2">Atributos extraídos</MudText>
                <MudChipSet T="string" ReadOnly="true">
                    @foreach (var a in _p.Attributes) { <MudChip T="string" Size="Size.Small" Variant="Variant.Outlined">@a.Key: @a.Value</MudChip> }
                </MudChipSet>
            </MudItem>
            <MudItem xs="12" md="4">
                <MudPaper Elevation="0" Outlined="true" Class="pa-3">
                    <MudText Typo="Typo.h6" Class="mb-2">Melhor oportunidade</MudText>
                    @if (_p.Best is null) { <MudText Class="mud-text-secondary">Sem oportunidade calculada.</MudText> }
                    else
                    {
                        <MudStack Spacing="1">
                            <MudStack Row="true" Justify="Justify.SpaceBetween"><span>Custo landed</span><MoneyText Value="_p.Best.LandedCostBrl" /></MudStack>
                            <MudStack Row="true" Justify="Justify.SpaceBetween"><span>Preço de venda</span><MoneyText Value="_p.Best.SellPriceBrl" /></MudStack>
                            <MudStack Row="true" Justify="Justify.SpaceBetween"><span>Margem</span><span><MoneyText Value="_p.Best.NetMarginBrl" /> <MarginChip MarginPct="_p.Best.MarginPct" /></span></MudStack>
                            <MudStack Row="true" Justify="Justify.SpaceBetween"><span>Score</span><b>@_p.Best.Score?.ToString("N0")</b></MudStack>
                        </MudStack>
                    }
                </MudPaper>
            </MudItem>
        </MudGrid>
    </MudTabPanel>

    <MudTabPanel Text="Variações" Icon="@Icons.Material.Filled.Tune" BadgeData="_variants?.Count">
        <MudTable Items="_variants" Dense="true" Hover="true" Loading="_variants is null" Elevation="0">
            <HeaderContent><MudTh>SKU</MudTh><MudTh>Opções</MudTh><MudTh Style="text-align:right">Preço</MudTh><MudTh Style="text-align:right">Estoque</MudTh></HeaderContent>
            <RowTemplate>
                <MudTd>@context.Sku</MudTd>
                <MudTd><code>@context.OptionsJson</code></MudTd>
                <MudTd Style="text-align:right"><MoneyText Value="context.PriceOrig" Currency="@_p.Currency" Decimals="4" /></MudTd>
                <MudTd Style="text-align:right">@(context.Stock?.ToString() ?? "—")</MudTd>
            </RowTemplate>
        </MudTable>
    </MudTabPanel>

    <MudTabPanel Text="Histórico de preço" Icon="@Icons.Material.Filled.ShowChart">
        <MudStack Row="true" AlignItems="AlignItems.Center" Class="mb-2">
            <MudSelect T="int" Value="_days" ValueChanged="OnDaysChanged" Label="Período" Dense="true" Style="max-width:160px">
                <MudSelectItem Value="7">7 dias</MudSelectItem><MudSelectItem Value="30">30 dias</MudSelectItem>
                <MudSelectItem Value="90">90 dias</MudSelectItem><MudSelectItem Value="365">1 ano</MudSelectItem>
            </MudSelect>
            <MudSelect T="long?" Value="_listingId" ValueChanged="OnListingChanged" Label="Comparar com anúncio" Dense="true" Clearable="true" Style="max-width:420px">
                @foreach (var m in _matches ?? []) { <MudSelectItem T="long?" Value="@m.ListingId">@m.Platform · @m.Title</MudSelectItem> }
            </MudSelect>
        </MudStack>
        @if (_series is null) { <MudSkeleton Height="320px" /> } else { <PriceHistoryChart Series="_series" /> }
    </MudTabPanel>

    <MudTabPanel Text="Matches / anúncios" Icon="@Icons.Material.Filled.Link" BadgeData="_matches?.Count">
        <MatchesTable Items="_matches" Busy="_busy" OnConfirm="ConfirmAsync" OnReject="RejectAsync" />
    </MudTabPanel>

    <MudTabPanel Text="Vendedor" Icon="@Icons.Material.Filled.Storefront">
        @if (_seller is null) { <MudText Class="mud-text-secondary">Vendedor não identificado.</MudText> }
        else
        {
            <MudStack Spacing="1">
                <MudText Typo="Typo.h6">@_seller.Name <PlatformIcon Code="@_seller.Platform" /></MudText>
                <MudRating SelectedValue="@((int)Math.Round(_seller.Rating ?? 0))" ReadOnly="true" /> <MudText Typo="Typo.caption">@_seller.Rating?.ToString("N2") · @_seller.ReviewsCount avaliações · @_seller.SalesCount vendas</MudText>
                <MudText>Score composto (§2.4): <b>@_seller.Score?.ToString("N2")</b></MudText>
            </MudStack>
        }
    </MudTabPanel>
</MudTabs>

@code {
    [Parameter] public long Id { get; set; }
    private ProductDetailDto? _p; private bool _notFound, _busy;
    private IReadOnlyList<VariantDto>? _variants; private IReadOnlyList<MatchRowDto>? _matches; private SellerDto? _seller;
    private PriceSeries? _series; private int _days = 30; private long? _listingId; private int _tab;

    protected override async Task OnParametersSetAsync()
    {
        _p = await Products.GetAsync(Id, CancellationToken.None);
        if (_p is null) { _notFound = true; return; }
        // tabs secundárias em paralelo — cada chamada abre o próprio DbContext (factory), então é seguro
        var tVar = Products.GetVariantsAsync(Id, CancellationToken.None);
        var tMatch = Products.GetMatchesAsync(Id, CancellationToken.None);
        var tSeller = Products.GetSellerAsync(Id, CancellationToken.None);
        await Task.WhenAll(tVar, tMatch, tSeller);
        (_variants, _matches, _seller) = (tVar.Result, tMatch.Result, tSeller.Result);
        _listingId = _matches.FirstOrDefault(m => m.Status is "confirmed" or "auto")?.ListingId;
        await LoadSeriesAsync();
    }

    private async Task LoadSeriesAsync() { _series = null; _series = await Prices.GetSeriesAsync(Id, _listingId, _days, CancellationToken.None); }
    private Task OnDaysChanged(int d) { _days = d; return LoadSeriesAsync(); }
    private Task OnListingChanged(long? l) { _listingId = l; return LoadSeriesAsync(); }

    private Task ConfirmAsync(long matchId) => ReviewAsync(matchId, true);
    private Task RejectAsync(long matchId) => ReviewAsync(matchId, false);
    private async Task ReviewAsync(long matchId, bool confirm)
    {
        _busy = true;
        try
        {
            var user = Guid.Parse((await Auth.GetAuthenticationStateAsync()).User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            if (confirm) await Review.ConfirmAsync(matchId, user, CancellationToken.None); else await Review.RejectAsync(matchId, user, CancellationToken.None);
            Snackbar.Add(confirm ? "Match confirmado." : "Match rejeitado.", Severity.Success);
            _matches = await Products.GetMatchesAsync(Id, CancellationToken.None);
        }
        catch (Exception) { Snackbar.Add("Não foi possível atualizar o match.", Severity.Error); throw; }
        finally { _busy = false; }
    }
}
```

### 6. `Components/Shared/MatchesTable.razor`

```razor
<MudTable Items="Items" Dense="true" Hover="true" Loading="Items is null" Elevation="0">
    <HeaderContent>
        <MudTh></MudTh><MudTh>Anúncio</MudTh><MudTh Style="text-align:right">Preço</MudTh><MudTh Style="text-align:right">Vendidos</MudTh>
        <MudTh>Similaridade</MudTh><MudTh>Confiança</MudTh><MudTh>Margem</MudTh><MudTh>Ações</MudTh>
    </HeaderContent>
    <RowTemplate>
        <MudTd><MudImage Src="@(context.ImageUrl ?? "/img/placeholder.png")" Width="40" Height="40" ObjectFit="ObjectFit.Cover" Class="rounded" /></MudTd>
        <MudTd><PlatformIcon Code="@context.Platform" /> <MudLink Href="@context.Url" Target="_blank">@context.Title <MudIcon Icon="@Icons.Material.Filled.OpenInNew" Size="Size.Small" /></MudLink>
            @if (context.FreeShipping) { <MudChip T="string" Size="Size.Small" Color="Color.Info" Variant="Variant.Text">frete grátis</MudChip> }</MudTd>
        <MudTd Style="text-align:right"><MoneyText Value="context.PriceBrl" /></MudTd>
        <MudTd Style="text-align:right">@context.SoldCount</MudTd>
        <MudTd>@context.Similarity.ToString("P1")</MudTd>
        <MudTd><ConfidenceBadge Confidence="@(context.Confidence ?? 0)" Status="@context.Status" />
            @if (context.RationaleJson is not null) { <MudTooltip Text="@context.RationaleJson"><MudIcon Icon="@Icons.Material.Outlined.Psychology" Size="Size.Small" /></MudTooltip> }</MudTd>
        <MudTd>@if (context.MarginPct is { } m) { <MarginChip MarginPct="m" /> }</MudTd>
        <MudTd>
            <MudButtonGroup Size="Size.Small" Variant="Variant.Outlined">
                <MudButton Color="Color.Success" Disabled="@(Busy || context.Status == "confirmed")" OnClick="() => OnConfirm.InvokeAsync(context.MatchId)" StartIcon="@Icons.Material.Filled.Check">Confirmar</MudButton>
                <MudButton Color="Color.Error" Disabled="@(Busy || context.Status == "rejected")" OnClick="() => OnReject.InvokeAsync(context.MatchId)" StartIcon="@Icons.Material.Filled.Close">Rejeitar</MudButton>
            </MudButtonGroup>
        </MudTd>
    </RowTemplate>
    <NoRecordsContent><MudText Class="pa-4">Nenhum anúncio correlato ainda.</MudText></NoRecordsContent>
</MudTable>

@code {
    [Parameter] public IReadOnlyList<MatchRowDto>? Items { get; set; }
    [Parameter] public bool Busy { get; set; }
    [Parameter] public EventCallback<long> OnConfirm { get; set; }
    [Parameter] public EventCallback<long> OnReject { get; set; }
}
```

Registrar `ProductDetailService` e `PriceHistoryService` como `Scoped` em `Program.cs`; adicionar `builder.Services.AddApexCharts()` se o pacote exigir (v3 usa `ApexChart` direto, confirmar no README do pacote).

## Critérios de aceite (Given/When/Then)

- **Given** produto existente, **When** abro `/produtos/{id}`, **Then** a aba Resumo renderiza imagem, preço na moeda original, atributos como chips e a melhor oportunidade com `MarginChip`.
- **Given** produto inexistente, **Then** `MudAlert` "Produto não encontrado" sem exceção no circuito.
- **Given** 30 dias e `price_history` com 2.000 pontos, **When** abro a aba Histórico, **Then** a query usa `time_bucket('1 day')`, devolve ≤ 31 pontos por série e o gráfico mostra duas linhas com eixo em R$ pt-BR.
- **Given** troco o período para 7 dias, **Then** o bucket passa a `1 hour` e o gráfico atualiza sem recarregar a página.
- **Given** match `review`, **When** clico Confirmar, **Then** `product_match.status='confirmed'`, `reviewed_by` = usuário, Snackbar de sucesso e a linha reflete o novo status; botão Confirmar fica desabilitado.
- **Given** ação em andamento, **Then** ambos os botões da tabela ficam `Disabled`.
- **Given** tab Variações, **Then** lista ordenada por SKU com estoque `—` quando nulo.

## Testes

- `PriceHistoryServiceTests` (Testcontainers com imagem `timescale/timescaledb-ha:pg17`): seed 48 pontos horários → 7 dias devolve 48 buckets de 1h; 30 dias devolve 2 buckets diários com `Avg/Min/Max` corretos; `listingId=null` devolve série de marketplace vazia.
- `ProductDetailServiceTests`: `GetAsync` retorna `Best` = maior score e ignora rejeitados; `GetMatchesAsync` ordena confirmados primeiro; atributos JSON desserializados.
- bUnit `MatchesTableTests`: clique Confirmar dispara `OnConfirm` com o `MatchId`; `Busy=true` desabilita; status `confirmed` desabilita Confirmar.
- bUnit `ProductDetailPageTests` com serviços fakes: 404 mostra alerta; tabs renderizam badges com contagens.

## Definition of Done

- [ ] `ProductDetailService` e `PriceHistoryService` com `AsNoTracking`, projeções e `SqlQuery` parametrizado.
- [ ] `ProductDetail.razor` com 5 tabs, `PriceHistoryChart` e `MatchesTable`.
- [ ] Ações Confirmar/Rejeitar via `MatchReviewService` com Snackbar e `Disabled` durante `_busy`.
- [ ] Chart acompanha dark mode; eixo Y formatado em pt-BR.
- [ ] Serviços registrados em `Program.cs`; link a partir do grid de oportunidades funciona.
- [ ] Testes Testcontainers (Timescale) e bUnit verdes; build `-warnaserror`.

## Riscos e observações

- **Ciclo de vida do circuito**: `OnParametersSetAsync` roda de novo quando `Id` muda por navegação interna (`/produtos/1` → `/produtos/2`); o código recarrega tudo — zere `_series`/`_matches` antes para não exibir dados do produto anterior.
- **DbContext longo**: `Task.WhenAll` com três chamadas de serviço é seguro porque cada uma cria seu contexto; nunca compartilhar um `db` entre tarefas paralelas.
- **`StateHasChanged` fora do sync context**: não há eventos externos aqui; todas as mudanças vêm de handlers de UI.
- **ApexCharts + JS interop**: o componente só pode atualizar após `OnAfterRender`; se `UpdateSeriesAsync` for chamado antes, lança `JSException`. Renderizar o chart só quando `_series != null` contorna o problema.
- **`llm_rationale` em tooltip**: JSON pode ser longo; truncar a 300 caracteres ou abrir em `MudDialog` na Fase 6.
- **Dependência de `MatchReviewService`** (Fase 3): se a assinatura for diferente (`ConfirmAsync(long, Guid)` sem `ct`), adaptar a chamada — não duplicar a regra.
