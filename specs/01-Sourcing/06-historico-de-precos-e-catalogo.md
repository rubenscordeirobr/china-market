# 01-06 — Histórico de preços e Catálogo de Fornecedores (CatalogService, página MudBlazor, ApexCharts, compressão Timescale)

| Campo | Valor |
|---|---|
| Fase | 01 — Sourcing |
| Agente | blazor-mudblazor-ui + dotnet-core-data |
| Depende de | 00-03 (`supplier_product`, `product_variant`, `seller`, `price_history` hypertable com compressão), 00-04 (shell Web, `ChinaMarketTheme`, `NavMenu`), 00-05 (Identity/policies), 00-08 (Hangfire registrar), 01-03/01-04 (dados reais de fornecedores), 01-05 (`supplier_product` populado por runs) |
| Estimativa | 3d |
| Status | done |

## Objetivo

Dar visibilidade ao que a Fase 1 coleta: um `CatalogService` no Web (com `IDbContextFactory`) que lista `supplier_product` com filtros/ordenação/paginação server-side e expõe histórico de preço agregado por `time_bucket` do TimescaleDB; a página MudBlazor **"Catálogo de Fornecedores"** (`/catalogo`) com `MudDataGrid` server-side, filtros (plataforma, categoria, grupo, faixa de preço, status, texto), painel de detalhe com variações/vendedor e gráfico de linha ApexCharts do preço (moeda original × BRL); e o job Hangfire `PriceHistoryMaintenanceJob` que verifica/aplica a política de compressão e a retenção de `price_history`. Também entrega `GetPriceHistoryAsync`, que a fase 04 reaproveita em "Detalhe do produto".

## Contexto (trechos da arquitetura relevantes)

- §1.3: padrão de serviço com `IDbContextFactory<AppDbContext>`, `AsNoTracking`, projeção para `record`; "componentes recebem DTOs/records, não entidades"; exemplo de `MudDataGrid ServerData`.
- §2.2: `price_history` hypertable `(entity_type, entity_id, price, currency, price_brl, fx_rate, sold_count, captured_at)` com índice `(entity_type, entity_id, captured_at DESC)`; 00-03: `chunk_time_interval 7 days`, `compress_segmentby = 'entity_type, entity_id'`, `add_compression_policy('price_history', INTERVAL '30 days')`.
- §7: "retenção de 30 dias de `price_history` comprimido (TimescaleDB compression)"; pg_dump diário.
- §6 tela 2 "Detalhe do produto — gráfico de histórico de preço (fornecedor × marketplace)"; §6.1: "Gráficos: ApexCharts (Blazor-ApexCharts)"; tabela de componentes: `ApexChart` linha dupla, `MudTabs` (Variações, Histórico, Matches), `MudRating` (vendedor).
- §6.1 Convenções: `@rendermode InteractiveServer`; grid recebe `Func<GridState<T>, Task<GridData<T>>>` que chama o serviço; diálogos em `Components/Dialogs/`.
- §6 tabela de serviços: `OpportunityService.GetPriceHistoryAsync(productId, days)` — aqui implementado em `CatalogService` e reutilizado.
- Agente `blazor-mudblazor-ui`: regras inegociáveis (sem `AppDbContext` em componente, MudBlazor exclusivo, `Disabled="_busy"`, `ISnackbar`).

## Escopo — dentro / fora

**Dentro**
- `Services/CatalogService.cs` + DTOs (`SupplierProductRow`, `SupplierProductDetail`, `VariantRow`, `SellerInfo`, `PricePoint`, `CatalogFilter`).
- `Components/Pages/Catalog/Index.razor` (`/catalogo`), `Components/Pages/Catalog/Detail.razor` (`/catalogo/{Id:long}`), `Components/Shared/PriceHistoryChart.razor`, `Components/Shared/PlatformChip.razor`.
- Entrada no `NavMenu`; `Policies.CanReviewMatch` (Admin/Operador) para leitura.
- `Jobs/PriceHistoryMaintenanceJob.cs` (Web) + migration `PriceHistoryRetention` (política de retenção configurável).
- Testes: serviço com Testcontainers (Timescale), bUnit para grid/gráfico.

**Fora**
- Marketplace listings e comparação fornecedor × marketplace no gráfico (fase 02/04 — o componente já aceita 2 séries). Match/oportunidade (fases 03/04). Edição de produtos. Export CSV (fase 06, se pedido).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. DTOs e filtro — `Services/Catalog/CatalogModels.cs`

```csharp
namespace ChinaMarket.Web.Services.Catalog;

public sealed record CatalogFilter(
    PlatformCode? Platform = null, int? CategoryId = null, CategoryGroup? Group = null, ProductStatus? Status = null,
    string? Text = null, decimal? MinPriceBrl = null, decimal? MaxPriceBrl = null, int? MaxMoq = null,
    bool OnlyWithWeight = false, DateTimeOffset? ScrapedAfter = null);

public sealed record SupplierProductRow(
    long Id, PlatformCode Platform, string? Category, string Title, string? ImageUrl, string Url,
    decimal PriceOrig, Currency Currency, decimal? PriceBrl, int Moq, decimal? WeightKg, int VariantCount,
    string? SellerName, decimal? SellerRating, ProductStatus Status, DateTimeOffset? LastScrapedAt,
    decimal? PriceChange7dPct);                                  // variação % vs. 7 dias atrás (null se sem histórico)

public sealed record SupplierProductDetail(
    long Id, PlatformCode Platform, string? Category, string Title, string TitleNormalized, string Url, IReadOnlyList<string> Images,
    decimal PriceOrig, Currency Currency, int Moq, decimal? WeightKg, decimal? ShippingEstimateBrl, ProductStatus Status,
    JsonElement Attributes, SellerInfo? Seller, IReadOnlyList<VariantRow> Variants, DateTimeOffset? LastScrapedAt);

public sealed record VariantRow(long Id, string Sku, IReadOnlyDictionary<string, string> Options, decimal? PriceOrig, int? Stock, string? SelectorHint);
public sealed record SellerInfo(long Id, string ExternalId, string? Name, decimal? Rating, int ReviewsCount, int SalesCount, decimal? Score);
public sealed record PricePoint(DateTimeOffset Bucket, decimal Min, decimal Avg, decimal Max, decimal? AvgBrl, int Samples);
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total);
```

### 2. `Services/Catalog/CatalogService.cs`

```csharp
public sealed class CatalogService(IDbContextFactory<AppDbContext> factory, IFxRateProvider fx)
{
    public async Task<PagedResult<SupplierProductRow>> SearchAsync(CatalogFilter f, int page, int pageSize, string? sortBy, bool desc, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.SupplierProducts.AsNoTracking().AsQueryable();
        if (f.Platform is { } p)   q = q.Where(x => x.Platform.Code == p);
        if (f.CategoryId is { } c) q = q.Where(x => x.CategoryId == c);
        if (f.Group is { } g)      q = q.Where(x => x.Category!.Group == g);
        if (f.Status is { } s)     q = q.Where(x => x.Status == s);
        if (f.MaxMoq is { } m)     q = q.Where(x => x.Moq <= m);
        if (f.OnlyWithWeight)      q = q.Where(x => x.WeightKg != null);
        if (f.ScrapedAfter is { } a) q = q.Where(x => x.LastScrapedAt >= a);
        if (!string.IsNullOrWhiteSpace(f.Text))
            q = q.Where(x => EF.Functions.ILike(x.TitleNormalized, $"%{TitleNormalizerLite.Normalize(f.Text)}%") || x.ExternalId == f.Text);

        // Preço em BRL calculado na query com a cotação atual (Redis) — evita coluna redundante
        var usd = await SafeRate(Currency.USD, ct); var cny = await SafeRate(Currency.CNY, ct);
        var projected = q.Select(x => new
        {
            x, PriceBrl = x.Currency == Currency.BRL ? x.CurrentPriceOrig : x.Currency == Currency.USD ? x.CurrentPriceOrig * usd : x.CurrentPriceOrig * cny,
            VariantCount = x.Variants.Count,
            // último preço de 7 dias atrás via price_history (subquery correlacionada; índice (entity_type, entity_id, captured_at desc))
            Old = db.PriceHistory.Where(h => h.EntityType == PriceEntityType.SupplierProduct && h.EntityId == x.Id && h.CapturedAt <= DateTimeOffset.UtcNow.AddDays(-7))
                    .OrderByDescending(h => h.CapturedAt).Select(h => (decimal?)h.Price).FirstOrDefault(),
        });
        if (f.MinPriceBrl is { } min) projected = projected.Where(r => r.PriceBrl >= min);
        if (f.MaxPriceBrl is { } max) projected = projected.Where(r => r.PriceBrl <= max);

        projected = (sortBy, desc) switch
        {
            ("PriceBrl", false) => projected.OrderBy(r => r.PriceBrl),        ("PriceBrl", true) => projected.OrderByDescending(r => r.PriceBrl),
            ("Title", false)    => projected.OrderBy(r => r.x.TitleRaw),       ("Title", true)    => projected.OrderByDescending(r => r.x.TitleRaw),
            ("Moq", false)      => projected.OrderBy(r => r.x.Moq),            ("Moq", true)      => projected.OrderByDescending(r => r.x.Moq),
            ("LastScrapedAt", false) => projected.OrderBy(r => r.x.LastScrapedAt), _ => projected.OrderByDescending(r => r.x.LastScrapedAt),
        };

        var total = await projected.CountAsync(ct);
        var rows = await projected.Skip(page * pageSize).Take(pageSize).Select(r => new SupplierProductRow(
            r.x.Id, r.x.Platform.Code, r.x.Category!.Name, r.x.TitleRaw, r.x.ImageUrl, r.x.Url, r.x.CurrentPriceOrig, r.x.Currency, r.PriceBrl,
            r.x.Moq, r.x.WeightKg, r.VariantCount, r.x.Seller!.Name, r.x.Seller.Rating, r.x.Status, r.x.LastScrapedAt,
            r.Old == null || r.Old == 0 ? null : decimal.Round((r.x.CurrentPriceOrig - r.Old.Value) / r.Old.Value * 100, 1))).ToListAsync(ct);
        return new(rows, total);
    }

    public async Task<SupplierProductDetail?> GetDetailAsync(long id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.SupplierProducts.AsNoTracking().Where(x => x.Id == id).Select(x => new SupplierProductDetail(
            x.Id, x.Platform.Code, x.Category!.Name, x.TitleRaw, x.TitleNormalized, x.Url,
            x.Attributes.RootElement.TryGetProperty("images", out var _) ? new List<string>() : new List<string>(),   // preenchido em memória abaixo
            x.CurrentPriceOrig, x.Currency, x.Moq, x.WeightKg, x.ShippingEstimateBrl, x.Status, x.Attributes.RootElement,
            x.Seller == null ? null : new SellerInfo(x.Seller.Id, x.Seller.ExternalId, x.Seller.Name, x.Seller.Rating, x.Seller.ReviewsCount, x.Seller.SalesCount, x.Seller.Score),
            x.Variants.Select(v => new VariantRow(v.Id, v.Sku, v.Options.RootElement.Deserialize<Dictionary<string, string>>()!, v.PriceOrig, v.Stock, v.SelectorHint)).ToList(),
            x.LastScrapedAt)).FirstOrDefaultAsync(ct) is { } d
            ? d with { Images = d.Attributes.TryGetProperty("images", out var imgs) ? imgs.EnumerateArray().Select(i => i.GetString()!).ToList() : [] }
            : null;
    }

    /// <summary>Série agregada por time_bucket (Timescale). Reutilizado pela fase 04 (Detalhe do produto).</summary>
    public async Task<IReadOnlyList<PricePoint>> GetPriceHistoryAsync(PriceEntityType type, long entityId, int days, CancellationToken ct)
    {
        var bucket = days <= 14 ? "1 hour" : days <= 90 ? "6 hours" : "1 day";
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Database.SqlQuery<PricePoint>($"""
            SELECT time_bucket({bucket}::interval, captured_at) AS "Bucket",
                   min(price) AS "Min", avg(price) AS "Avg", max(price) AS "Max", avg(price_brl) AS "AvgBrl", count(*)::int AS "Samples"
            FROM price_history
            WHERE entity_type = {type.ToString()} AND entity_id = {entityId} AND captured_at >= now() - ({days} || ' days')::interval
            GROUP BY 1 ORDER BY 1
            """).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<(int Id, string Name, CategoryGroup Group)>> GetCategoriesAsync(CancellationToken ct) { /* AsNoTracking, ordenado por nome */ }
    private async Task<decimal> SafeRate(Currency c, CancellationToken ct) { try { return (await fx.GetAsync(c, ct)).Rate; } catch (FxRateUnavailableException) { return 0m; } }
}
```
Registro: `builder.Services.AddScoped<CatalogService>();`. Se `SafeRate` devolver 0 (sem câmbio), `PriceBrl` vem 0 e a UI mostra "—" com tooltip "sem cotação" (nunca mente um preço).

### 3. Página `/catalogo` — `Components/Pages/Catalog/Index.razor`

```razor
@page "/catalogo"
@rendermode InteractiveServer
@attribute [Authorize(Policy = Policies.CanReviewMatch)]
@inject CatalogService Catalog
@inject NavigationManager Nav

<PageTitle>ChinaMarket — Catálogo de Fornecedores</PageTitle>
<MudText Typo="Typo.h5" Class="mb-2">Catálogo de Fornecedores</MudText>

<MudPaper Class="pa-3 mb-3" Elevation="1">
  <MudGrid Spacing="2" AlignItems="AlignItems.Center">
    <MudItem xs="12" md="3"><MudTextField T="string" @bind-Value="_text" Label="Buscar título / id" Immediate="false" DebounceInterval="400" OnDebounceIntervalElapsed="Reload" Adornment="Adornment.Start" AdornmentIcon="@Icons.Material.Filled.Search" /></MudItem>
    <MudItem xs="6" md="2"><MudSelect T="PlatformCode?" @bind-Value="_platform" Label="Plataforma" Clearable="true" SelectedValuesChanged="_ => Reload()"><MudSelectItem T="PlatformCode?" Value="PlatformCode.Rakumart">Rakumart</MudSelectItem><MudSelectItem T="PlatformCode?" Value="PlatformCode.AliExpress">AliExpress</MudSelectItem></MudSelect></MudItem>
    <MudItem xs="6" md="2"><MudSelect T="int?" @bind-Value="_categoryId" Label="Categoria" Clearable="true" SelectedValuesChanged="_ => Reload()">@foreach (var c in _categories) { <MudSelectItem T="int?" Value="c.Id">@c.Name</MudSelectItem> }</MudSelect></MudItem>
    <MudItem xs="6" md="2"><MudSelect T="ProductStatus?" @bind-Value="_status" Label="Status" Clearable="true" SelectedValuesChanged="_ => Reload()">@foreach (ProductStatus s in Enum.GetValues<ProductStatus>()) { <MudSelectItem T="ProductStatus?" Value="s">@s</MudSelectItem> }</MudSelect></MudItem>
    <MudItem xs="6" md="2"><MudNumericField T="decimal?" @bind-Value="_maxPriceBrl" Label="Preço máx. (R$)" Format="N2" OnBlur="Reload" /></MudItem>
    <MudItem xs="12" md="1"><MudSwitch T="bool" @bind-Value="_onlyWeight" Label="Com peso" Color="Color.Primary" @bind-Value:after="Reload" /></MudItem>
  </MudGrid>
</MudPaper>

<MudDataGrid @ref="_grid" T="SupplierProductRow" ServerData="LoadAsync" SortMode="SortMode.Single" RowsPerPage="25" Dense="true" Hover="true"
             RowClick="@(e => Nav.NavigateTo($"/catalogo/{e.Item.Id}"))" Striped="true">
  <Columns>
    <TemplateColumn Title="" Sortable="false" CellStyle="width:64px"><CellTemplate><MudImage Src="@context.Item.ImageUrl" Width="48" Height="48" ObjectFit="ObjectFit.Cover" Class="rounded" /></CellTemplate></TemplateColumn>
    <TemplateColumn Title="Plataforma" Sortable="false"><CellTemplate><PlatformChip Code="context.Item.Platform" /></CellTemplate></TemplateColumn>
    <PropertyColumn Property="x => x.Title" Title="Título" SortBy="x => x.Title"><CellTemplate><MudText Typo="Typo.body2" Style="max-width:420px" Class="text-truncate" title="@context.Item.Title">@context.Item.Title</MudText></CellTemplate></PropertyColumn>
    <PropertyColumn Property="x => x.Category" Title="Categoria" Sortable="false" />
    <TemplateColumn Title="Preço" SortBy="x => x.PriceBrl"><CellTemplate>
        <MudStack Spacing="0"><MudText Typo="Typo.body2"><b>@FormatBrl(context.Item.PriceBrl)</b></MudText><MudText Typo="Typo.caption">@context.Item.PriceOrig.ToString("N2") @context.Item.Currency</MudText></MudStack></CellTemplate></TemplateColumn>
    <TemplateColumn Title="Δ 7d" Sortable="false"><CellTemplate>@if (context.Item.PriceChange7dPct is { } d) { <MudChip T="string" Size="Size.Small" Color="@(d > 0 ? Color.Error : d < 0 ? Color.Success : Color.Default)">@($"{d:+0.0;-0.0;0}%")</MudChip> }</CellTemplate></TemplateColumn>
    <PropertyColumn Property="x => x.Moq" Title="MOQ" />
    <PropertyColumn Property="x => x.WeightKg" Title="Peso (kg)" Format="N3" Sortable="false" />
    <PropertyColumn Property="x => x.VariantCount" Title="Var." Sortable="false" />
    <TemplateColumn Title="Vendedor" Sortable="false"><CellTemplate><MudStack Row="true" AlignItems="AlignItems.Center" Spacing="1"><MudText Typo="Typo.caption">@context.Item.SellerName</MudText>@if (context.Item.SellerRating is { } r) { <MudRating ReadOnly="true" SelectedValue="(int)Math.Round(r)" Size="Size.Small" /> }</MudStack></CellTemplate></TemplateColumn>
    <TemplateColumn Title="Status" Sortable="false"><CellTemplate><MudChip T="string" Size="Size.Small" Color="@(context.Item.Status == ProductStatus.Active ? Color.Success : Color.Warning)">@context.Item.Status</MudChip></CellTemplate></TemplateColumn>
    <PropertyColumn Property="x => x.LastScrapedAt" Title="Coletado" Format="dd/MM HH:mm" SortBy="x => x.LastScrapedAt" />
  </Columns>
  <PagerContent><MudDataGridPager T="SupplierProductRow" PageSizeOptions="new[]{25,50,100}" /></PagerContent>
  <NoRecordsContent><MudAlert Severity="Severity.Info">Nenhum produto coletado com esses filtros. Dispare um scrape em <MudLink Href="operacoes">Operações</MudLink>.</MudAlert></NoRecordsContent>
</MudDataGrid>

@code {
    private MudDataGrid<SupplierProductRow>? _grid;
    private string? _text; private PlatformCode? _platform; private int? _categoryId; private ProductStatus? _status; private decimal? _maxPriceBrl; private bool _onlyWeight;
    private IReadOnlyList<(int Id, string Name, CategoryGroup Group)> _categories = [];

    protected override async Task OnInitializedAsync() => _categories = await Catalog.GetCategoriesAsync(CancellationToken.None);

    private async Task<GridData<SupplierProductRow>> LoadAsync(GridState<SupplierProductRow> state)
    {
        var sort = state.SortDefinitions.FirstOrDefault();
        var filter = new CatalogFilter(_platform, _categoryId, null, _status, _text, null, _maxPriceBrl, null, _onlyWeight);
        var result = await Catalog.SearchAsync(filter, state.Page, state.PageSize, sort?.SortBy, sort?.Descending ?? true, CancellationToken.None);
        return new() { Items = result.Items, TotalItems = result.Total };
    }
    private Task Reload() => _grid?.ReloadServerData() ?? Task.CompletedTask;
    private static string FormatBrl(decimal? v) => v is null or 0 ? "—" : v.Value.ToString("C2", new System.Globalization.CultureInfo("pt-BR"));
}
```
`SortBy` expõe nomes (`"PriceBrl"`, `"Title"`, `"Moq"`, `"LastScrapedAt"`) que o serviço reconhece; usar `SortDefinition.SortBy` (string do membro) — em MudBlazor 8 é `state.SortDefinitions[0].SortBy`.

### 4. Detalhe — `Components/Pages/Catalog/Detail.razor` e `Components/Shared/PriceHistoryChart.razor`

`Detail.razor` (`/catalogo/{Id:long}`): `MudGrid` com `MudCarousel` de imagens (esq.), ficha (título, link externo `MudLink Target=_blank`, `PlatformChip`, preço original + BRL, MOQ, peso, frete estimado, status, `LastScrapedAt`), `MudTabs`: **Variações** (`MudTable<VariantRow>` com opções como `MudChipSet`, preço, estoque, `SelectorHint` em `MudText Typo.caption`), **Histórico** (`<PriceHistoryChart EntityType="PriceEntityType.SupplierProduct" EntityId="Id" />`), **Atributos** (`MudSimpleTable` iterando `Attributes.EnumerateObject()`; `priceTiers` como tabela própria), **Vendedor** (`MudRating`, reviews, vendas, `score`). Botão "Ver no site" e "Coletar agora" (fase 06 — desabilitado com tooltip).

```razor
@* Components/Shared/PriceHistoryChart.razor *@
@inject CatalogService Catalog
<MudPaper Class="pa-2" Elevation="0">
  <MudStack Row="true" AlignItems="AlignItems.Center" Class="mb-2">
    <MudText Typo="Typo.subtitle2">Histórico de preço</MudText><MudSpacer />
    <MudToggleGroup T="int" @bind-Value="_days" @bind-Value:after="LoadAsync" Size="Size.Small"><MudToggleItem Value="7">7d</MudToggleItem><MudToggleItem Value="30">30d</MudToggleItem><MudToggleItem Value="90">90d</MudToggleItem></MudToggleGroup>
  </MudStack>
  @if (_points.Count == 0) { <MudAlert Severity="Severity.Info" Dense="true">Sem histórico no período.</MudAlert> }
  else
  {
    <ApexChart TItem="PricePoint" Title="" Options="_options" Height="280" @ref="_chart">
      <ApexPointSeries TItem="PricePoint" Items="_points" Name="@($"Preço ({Currency})")" SeriesType="SeriesType.Line" XValue="p => p.Bucket.LocalDateTime" YValue="p => p.Avg" />
      @if (Currency != Currency.BRL) { <ApexPointSeries TItem="PricePoint" Items="_points" Name="Preço (BRL)" SeriesType="SeriesType.Line" XValue="p => p.Bucket.LocalDateTime" YValue="p => p.AvgBrl ?? 0" /> }
      @if (Secondary is not null) { <ApexPointSeries TItem="PricePoint" Items="Secondary" Name="@SecondaryName" SeriesType="SeriesType.Line" XValue="p => p.Bucket.LocalDateTime" YValue="p => p.Avg" /> }
    </ApexChart>
  }
</MudPaper>
@code {
    [Parameter, EditorRequired] public PriceEntityType EntityType { get; set; }
    [Parameter, EditorRequired] public long EntityId { get; set; }
    [Parameter] public Currency Currency { get; set; } = Currency.CNY;
    [Parameter] public IReadOnlyList<PricePoint>? Secondary { get; set; }     // fase 02/04: série do marketplace
    [Parameter] public string SecondaryName { get; set; } = "Marketplace";
    private int _days = 30; private IReadOnlyList<PricePoint> _points = []; private ApexChart<PricePoint>? _chart;
    private readonly ApexChartOptions<PricePoint> _options = new()
    {
        Chart = new() { Toolbar = new() { Show = false }, Zoom = new() { Enabled = false }, Animations = new() { Enabled = false } },
        Stroke = new() { Curve = Curve.Smooth, Width = 2 }, Xaxis = new() { Type = XAxisType.Datetime, Labels = new() { DatetimeUTC = false } },
        Yaxis = [new() { Labels = new() { Formatter = "function (v) { return v.toFixed(2); }" } }],
        Tooltip = new() { X = new() { Format = "dd/MM HH:mm" } }, Theme = new() { Mode = Mode.Light },
    };
    protected override Task OnParametersSetAsync() => LoadAsync();
    private async Task LoadAsync() { _points = await Catalog.GetPriceHistoryAsync(EntityType, EntityId, _days, CancellationToken.None); if (_chart is not null) await _chart.UpdateSeriesAsync(true); }
}
```
Tema: `Theme.Mode` segue `MudThemeProvider.IsDarkMode` via parâmetro em cascata (`[CascadingParameter] bool IsDark`) — ajuste em `MainLayout` (00-04) para expor `CascadingValue`.

### 5. Job de manutenção Timescale — `Jobs/PriceHistoryMaintenanceJob.cs`

```csharp
public sealed class PriceHistoryMaintenanceJob(IDbContextFactory<AppDbContext> factory, IOptions<RetentionOptions> opt, ILogger<PriceHistoryMaintenanceJob> log)
{
    public const string JobId = "price-history-maintenance";

    [DisableConcurrentExecution(600)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // 1) garante políticas (idempotente) — compressão 30 d (00-03) e retenção configurável (padrão 365 d; §7 fala de 30 d comprimidos, mantemos 1 ano comprimido = barato)
        await db.Database.ExecuteSqlRawAsync("SELECT add_compression_policy('price_history', INTERVAL '30 days', if_not_exists => TRUE);", ct);
        await db.Database.ExecuteSqlRawAsync($"SELECT add_retention_policy('price_history', INTERVAL '{opt.Value.PriceHistoryRetentionDays} days', if_not_exists => TRUE);", ct);
        // 2) comprime manualmente chunks elegíveis que o policy ainda não pegou (útil após import/backfill)
        var compressed = await db.Database.SqlQuery<string>($"""
            SELECT compress_chunk(c, if_not_compressed => TRUE)::text AS "Value"
            FROM show_chunks('price_history', older_than => INTERVAL '30 days') c
            """).ToListAsync(ct);
        // 3) estatísticas para log/Operações
        var stats = await db.Database.SqlQuery<CompressionStat>($"""
            SELECT pg_size_pretty(before_compression_total_bytes) AS "Before", pg_size_pretty(after_compression_total_bytes) AS "After",
                   total_chunks AS "Chunks", number_compressed_chunks AS "Compressed"
            FROM hypertable_compression_stats('price_history')
            """).FirstOrDefaultAsync(ct);
        log.LogInformation("price_history: {Compressed} chunks comprimidos agora; total {Chunks} ({CompressedChunks} comprimidos) {Before} → {After}",
            compressed.Count, stats?.Chunks, stats?.Compressed, stats?.Before, stats?.After);
    }
}
public sealed record CompressionStat(string? Before, string? After, long Chunks, long Compressed);
public sealed class RetentionOptions { public const string Section = "Retention"; public int PriceHistoryRetentionDays { get; init; } = 365; }
```
Registro no `HangfireJobsRegistrar` (00-08): `jobs.AddOrUpdate<PriceHistoryMaintenanceJob>(PriceHistoryMaintenanceJob.JobId, "default", j => j.ExecuteAsync(CancellationToken.None), "30 3 * * *", opts);` (03:30 BRT). Migration `PriceHistoryRetention` só documenta a política (`add_retention_policy` no `Up`, `remove_retention_policy` no `Down`) para ambientes que não rodam o job.

> **Importante**: chunks comprimidos são *append-only* com restrições de `UPDATE/DELETE`; como `price_history` só recebe `INSERT` com `captured_at = now()`, nunca escrevemos em chunk comprimido. Testes do 01-03 que inserem `CapturedAt` antigo devem usar datas < 30 dias ou rodar antes da compressão.

### 6. Navegação e autorização

`NavMenu.razor` (00-04): adicionar `<MudNavLink Href="catalogo" Icon="@Icons.Material.Filled.Inventory2">Catálogo</MudNavLink>` entre "Início" e "Oportunidades". `Home.razor`: card "Última varredura" passa a mostrar `CatalogService.GetLastScrapeSummaryAsync()` (contagem de produtos e `max(last_scraped_at)`).

## Critérios de aceite (Given/When/Then)

1. **Given** 1 200 `supplier_product` (600 Rakumart CNY, 600 AliExpress BRL) no banco, **When** `/catalogo` abre, **Then** grid mostra 25 linhas, total 1 200 no pager, ordenado por `LastScrapedAt desc`; a query de listagem executa em < 300 ms (log EF) e faz **1** `SELECT` de página + **1** `COUNT` (sem N+1).
2. **Given** filtro Plataforma = Rakumart e texto "tws", **When** aplicado, **Then** só linhas Rakumart cujo `title_normalized` contém "tws" (`ILIKE`), `total` coerente.
3. **Given** câmbio CNY = 0,75 no Redis, **When** produto CNY 10,00, **Then** coluna Preço exibe `R$ 7,50` e abaixo `10,00 CNY`; sem câmbio → "—".
4. **Given** produto com `price_history` há 8 dias = 10 e hoje = 12, **Then** `Δ 7d` = `+20,0%` em chip vermelho; sem histórico antigo → chip ausente.
5. **Given** ordenação por Preço asc, **Then** ordem por `PriceBrl` calculado (CNY convertido comparável com BRL).
6. **Given** `price_history` com 500 pontos em 30 dias, **When** `GetPriceHistoryAsync(SupplierProduct, id, 30)`, **Then** retorna buckets de 6 h (≤ 120 pontos) com `Min ≤ Avg ≤ Max` e `Samples` somando 500; para 7 dias, buckets de 1 h.
7. **Given** `/catalogo/{id}`, **Then** aba Variações lista `product_variant` com `Options` como chips; aba Histórico renderiza `ApexChart` com 2 séries para CNY (orig + BRL) e 1 série para BRL; alternar 7d/30d/90d recarrega sem reload da página.
8. **Given** `PriceHistoryMaintenanceJob` executado em banco com chunks > 30 dias, **Then** `hypertable_compression_stats` mostra `number_compressed_chunks > 0`; job é idempotente (2ª execução não erra por policy duplicada).
9. **Given** usuário sem role, **When** acessa `/catalogo`, **Then** redireciona para AccessDenied (policy `CanReviewMatch`).
10. **Given** nenhum produto, **Then** `NoRecordsContent` com link para Operações.

## Testes

- `tests/ChinaMarket.UnitTests/Web/Catalog/CatalogServiceTests.cs` (`[Trait("Category","Data")]`, Testcontainers Timescale, seed de 50 produtos + histórico sintético): cenários 1 (contagem de queries via `DbContextOptions.LogTo` + asserção de 2 comandos), 2, 3, 4, 5, 6, `GetDetail_inclui_variantes_e_imagens`.
- `PriceHistoryMaintenanceJobTests` (`Category=Data`): cenário 8 com chunks antigos inseridos **antes** de aplicar policy (usar `captured_at` 45 dias atrás).
- `tests/ChinaMarket.UnitTests/Web/Catalog/CatalogPageTests.cs` (bUnit, `[Trait("Category","Web")]`): `CatalogService` substituído por fake (classe não selada? → extrair `ICatalogService` para testes de UI); grid renderiza linhas, filtro dispara `ReloadServerData`, clique navega para `/catalogo/{id}`; `PriceHistoryChart` mostra alerta quando vazio e 2 séries para CNY (`JSInterop.Mode = Loose` para ApexCharts).

## Definition of Done (checklist)

- [ ] `CatalogService` (`SearchAsync`, `GetDetailAsync`, `GetPriceHistoryAsync`, `GetCategoriesAsync`, `GetLastScrapeSummaryAsync`) + `ICatalogService` para bUnit; registrado `AddScoped`
- [ ] DTOs em `Services/Catalog/CatalogModels.cs`; nenhum componente recebe entidade EF
- [ ] `/catalogo` com `MudDataGrid ServerData`, filtros com debounce, ordenação server-side, pager, `NoRecordsContent`
- [ ] `/catalogo/{id}` com `MudTabs` (Variações, Histórico, Atributos, Vendedor) e `PriceHistoryChart` (ApexCharts, 7/30/90 d, 2ª série opcional para a fase 02/04)
- [ ] `PlatformChip` compartilhado; `NavMenu` e `Home` atualizados; policy aplicada
- [ ] `PriceHistoryMaintenanceJob` registrado (03:30 BRT), `RetentionOptions`, migration `PriceHistoryRetention`
- [ ] Testes `Data` e `Web` verdes; `dotnet build -warnaserror`; smoke manual: abrir `/catalogo` após um run real do 01-05 e ver os produtos

## Riscos e observações

- **Subquery correlacionada de Δ7d** em cada linha: é barata com o índice `(entity_type, entity_id, captured_at desc)` e `LIMIT 1`, mas o `ORDER BY PriceBrl` força materializar a projeção inteira antes de paginar. Com > 50 k produtos, trocar por coluna `price_7d_ago` atualizada pelo upsert ou por *continuous aggregate* do Timescale (fase 06).
- **Preço BRL calculado com a cotação do momento** muda entre recargas do grid — é o comportamento desejado (§2.3), mas o `price_brl` do histórico é o da captura; o gráfico deixa isso explícito no nome da série.
- **ApexCharts + Blazor Server**: cada `UpdateSeriesAsync` é uma chamada JS; evitar re-render em loop (`Animations.Enabled=false`, carregar só na troca de período). Em circuito lento, usar `MudOverlay` durante o `LoadAsync`.
- **`SqlQuery<T>` com `time_bucket`**: os aliases entre aspas devem bater com os nomes das propriedades do `record` (case-sensitive). Testar o SQL no CI com Timescale real — SQLite in-memory não serve.
- **Retenção**: `add_retention_policy` apaga chunks inteiros (7 dias) — perda de dados antigos é irreversível; `PriceHistoryRetentionDays` padrão 365 e alteração só por Admin.
