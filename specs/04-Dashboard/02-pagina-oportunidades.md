# 04-02 — Página de Oportunidades (`/oportunidades`)

| Campo | Valor |
|---|---|
| Fase | 04 — Dashboard |
| Agente | blazor-mudblazor-ui |
| Depende de | 04-01 (tema e componentes compartilhados), 02-* (`MarginCalculator`, `IFxRateProvider`, `opportunity` calculada), 03-* (`product_match` com `llm_confidence`) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Entregar a tela principal do sistema: grid server-side de oportunidades com filtros (grupo, plataforma fornecedor, plataforma marketplace, margem mínima, score mínimo, vendidos/30d, busca textual), colunas de custo/preço/margem/score/confiança, campo **Qtd desejada** validado por MOQ e botão **Comprar** que abre `BuyConfirmDialog` com total estimado e câmbio atual. Nesta fase, Comprar cria o `purchase_order` via `OrderService.CreateAsync` e navega para `/pedidos/{id}`; o worker só consome a fila na Fase 5. Filtros persistem na query string.

## Contexto (trechos da arquitetura relevantes)

- §6 tela 1: "tabela com filtros (grupo, plataforma, margem mínima, score, vendidos/30d), colunas: imagem, título fornecedor, título ML/Shopee, custo landed, preço venda, margem R$/%, score, confiança do match, Qtd desejada (input numérico com validação de MOQ) e botão Comprar (abre modal de confirmação com total estimado e câmbio travado)".
- §1.3: esqueleto de `OpportunityService.SearchAsync` com `IDbContextFactory`, `AsNoTracking`, `Select` para `OpportunityRow`, e de `OrderService.CreateAsync` (idempotência, validação de MOQ, `fx_rate_locked`, publica `PurchaseRequested`).
- §6.1: "componentes de grid recebem `Func<GridState<T>, Task<GridData<T>>>` que chama o serviço de aplicação — nunca o `DbContext` direto no `.razor`"; "Diálogos são componentes separados em `Components/Dialogs/` e retornam `DialogResult`"; botão desabilitado enquanto `_busy`.
- §4.3 Idempotência: `idempotency_key` por (usuário, oportunidade, minuto); botão desabilitado durante o `await`.
- §2.3: `opportunity_score = 0.45·norm(margin_pct) + 0.35·norm(sold_count_30d) + 0.20·seller_score`.

## Escopo

**Dentro**
- `Services/OpportunityService.cs` (`SearchAsync`, `GetBuyPreviewAsync`), `OpportunityFilter`, `OpportunityRow`, `PagedResult<T>`.
- `Components/Pages/Opportunities.razor` com `MudDataGrid ServerData`, painel de filtros, sincronização com query string.
- `Components/Dialogs/BuyConfirmDialog.razor`.
- Uso de `OrderService.CreateAsync` já existente em `Services/OrderService.cs` (ajustar assinatura se necessário; o publish na fila permanece — a mensagem fica na fila até a Fase 5 ligar o consumidor, ou usa `IPublishEndpoint` com feature flag `Purchase:PublishEnabled=false`).
- Link do título para `/produtos/{supplierProductId}` (spec 04-03).

**Fora**
- Timeline do pedido (04-05), detalhe do produto (04-03).
- Exportação CSV, filtros salvos por usuário.
- Edição de regras fiscais/comissões.

## Tarefas

### 1. DTOs e filtro — `Services/Opportunities/OpportunityModels.cs`

```csharp
namespace ChinaMarket.Web.Services;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total);

public sealed record OpportunityFilter(
    string? Group = null,              // mobile_acc | hot_electronics
    string? SupplierPlatform = null,   // RAKUMART | ALIEXPRESS
    string? MarketplacePlatform = null,// MERCADOLIVRE | SHOPEE
    decimal MinMarginPct = 0m,
    decimal MinScore = 0m,
    int MinSold30d = 0,
    string? Text = null,
    string SortBy = "score",           // score | margin_pct | margin_brl | sold | landed | price | computed_at
    bool SortDesc = true,
    int Page = 0,
    int Size = 25);

public sealed record OpportunityRow(
    long Id,
    long SupplierProductId,
    long ListingId,
    string SupplierPlatform,
    string MarketplacePlatform,
    string? ImageUrl,
    string SupplierTitle,
    string ListingTitle,
    string ListingUrl,
    int Moq,
    decimal LandedCostBrl,
    decimal SellPriceBrl,
    decimal NetMarginBrl,
    decimal MarginPct,
    decimal? OpportunityScore,
    int? SoldCount,
    decimal? Confidence,
    string MatchStatus,
    DateTimeOffset ComputedAt);

public sealed record BuyPreview(
    long OpportunityId, string SupplierTitle, string Currency, decimal UnitPriceOrig,
    decimal FxRate, decimal LandedCostBrl, decimal SellPriceBrl, int Moq, string SupplierPlatform);
```

### 2. `Services/OpportunityService.cs`

```csharp
public sealed class OpportunityService(IDbContextFactory<AppDbContext> factory, IFxRateProvider fx)
{
    public async Task<PagedResult<OpportunityRow>> SearchAsync(OpportunityFilter f, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var q = db.Opportunities.AsNoTracking()
            .Where(o => o.Match.Status != "rejected")
            .Where(o => o.MarginPct >= f.MinMarginPct);

        if (f.MinScore > 0) q = q.Where(o => o.OpportunityScore >= f.MinScore);
        if (f.MinSold30d > 0) q = q.Where(o => o.Match.MarketplaceListing.SoldCount >= f.MinSold30d);
        if (f.Group is not null) q = q.Where(o => o.Match.SupplierProduct.Category!.Group == f.Group);
        if (f.SupplierPlatform is not null) q = q.Where(o => o.Match.SupplierProduct.Platform.Code == f.SupplierPlatform);
        if (f.MarketplacePlatform is not null) q = q.Where(o => o.Match.MarketplaceListing.Platform.Code == f.MarketplacePlatform);
        if (!string.IsNullOrWhiteSpace(f.Text))
        {
            var t = $"%{f.Text.Trim()}%";
            q = q.Where(o => EF.Functions.ILike(o.Match.SupplierProduct.TitleNormalized, t)
                          || EF.Functions.ILike(o.Match.MarketplaceListing.TitleNormalized, t));
        }

        var total = await q.CountAsync(ct);

        q = (f.SortBy, f.SortDesc) switch
        {
            ("margin_pct", true)  => q.OrderByDescending(o => o.MarginPct),
            ("margin_pct", false) => q.OrderBy(o => o.MarginPct),
            ("margin_brl", true)  => q.OrderByDescending(o => o.NetMarginBrl),
            ("margin_brl", false) => q.OrderBy(o => o.NetMarginBrl),
            ("sold", true)        => q.OrderByDescending(o => o.Match.MarketplaceListing.SoldCount),
            ("sold", false)       => q.OrderBy(o => o.Match.MarketplaceListing.SoldCount),
            ("landed", true)      => q.OrderByDescending(o => o.LandedCostBrl),
            ("landed", false)     => q.OrderBy(o => o.LandedCostBrl),
            ("price", true)       => q.OrderByDescending(o => o.SellPriceBrl),
            ("price", false)      => q.OrderBy(o => o.SellPriceBrl),
            ("computed_at", true) => q.OrderByDescending(o => o.ComputedAt),
            ("computed_at", false)=> q.OrderBy(o => o.ComputedAt),
            (_, false)            => q.OrderBy(o => o.OpportunityScore),
            _                     => q.OrderByDescending(o => o.OpportunityScore),
        };
        // desempate determinístico para paginação estável
        q = ((IOrderedQueryable<Opportunity>)q).ThenByDescending(o => o.Id);

        var items = await q.Skip(f.Page * f.Size).Take(f.Size)
            .Select(o => new OpportunityRow(
                o.Id,
                o.Match.SupplierProductId,
                o.Match.MarketplaceListingId,
                o.Match.SupplierProduct.Platform.Code,
                o.Match.MarketplaceListing.Platform.Code,
                o.Match.SupplierProduct.ImageUrl,
                o.Match.SupplierProduct.TitleRaw,
                o.Match.MarketplaceListing.TitleRaw,
                o.Match.MarketplaceListing.Url,
                o.Match.SupplierProduct.Moq,
                o.LandedCostBrl, o.SellPriceBrl, o.NetMarginBrl, o.MarginPct, o.OpportunityScore,
                o.Match.MarketplaceListing.SoldCount,
                o.Match.LlmConfidence,
                o.Match.Status,
                o.ComputedAt))
            .ToListAsync(ct);

        return new(items, total);
    }

    public async Task<BuyPreview?> GetBuyPreviewAsync(long opportunityId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var p = await db.Opportunities.AsNoTracking()
            .Where(o => o.Id == opportunityId)
            .Select(o => new
            {
                o.Id, o.Match.SupplierProduct.TitleRaw, o.Match.SupplierProduct.Currency,
                o.Match.SupplierProduct.CurrentPriceOrig, o.LandedCostBrl, o.SellPriceBrl,
                o.Match.SupplierProduct.Moq, Platform = o.Match.SupplierProduct.Platform.Code
            }).FirstOrDefaultAsync(ct);
        if (p is null) return null;
        var rate = await fx.GetAsync(p.Currency, ct);     // Redis, TTL 15 min (§2.3)
        return new(p.Id, p.TitleRaw, p.Currency, p.CurrentPriceOrig, rate, p.LandedCostBrl, p.SellPriceBrl, p.Moq, p.Platform);
    }
}
```

Projeção `Select` com navegações gera um único `SELECT` com `JOIN`s — sem `Include`, sem N+1. Índices recomendados (migration em `dotnet-core-data`): `opportunity (margin_pct DESC)`, `opportunity (opportunity_score DESC, id DESC)`, `product_match (status)`.

### 3. `Components/Pages/Opportunities.razor`

```razor
@page "/oportunidades"
@rendermode InteractiveServer
@attribute [Authorize]
@inject OpportunityService Opportunities
@inject OrderService Orders
@inject NavigationManager Nav
@inject IDialogService Dialogs
@inject ISnackbar Snackbar
@inject AuthenticationStateProvider Auth
@implements IDisposable

<PageTitle>Oportunidades — ChinaMarket</PageTitle>
<PageHeader Title="Oportunidades" Subtitle="Produtos de fornecedores chineses com margem estimada no Mercado Livre e na Shopee">
    <Actions>
        <MudButton Variant="Variant.Outlined" StartIcon="@Icons.Material.Filled.FilterAltOff" OnClick="ClearFilters">Limpar filtros</MudButton>
    </Actions>
</PageHeader>

<MudPaper Elevation="1" Class="pa-3 mb-3">
    <MudGrid Spacing="2" AlignItems="Center">
        <MudItem xs="12" md="3">
            <MudTextField T="string" Value="_text" ValueChanged="OnTextChanged" Label="Buscar título" Immediate="true"
                          DebounceInterval="400" Adornment="Adornment.Start" AdornmentIcon="@Icons.Material.Filled.Search" Clearable="true" />
        </MudItem>
        <MudItem xs="6" md="2">
            <MudSelect T="string" Value="_group" ValueChanged="v => SetAndReload(() => _group = v)" Label="Grupo" Clearable="true">
                <MudSelectItem T="string" Value="@("mobile_acc")">Acessórios Mobile</MudSelectItem>
                <MudSelectItem T="string" Value="@("hot_electronics")">Eletrônicos em Alta</MudSelectItem>
            </MudSelect>
        </MudItem>
        <MudItem xs="6" md="2">
            <MudSelect T="string" Value="_supplier" ValueChanged="v => SetAndReload(() => _supplier = v)" Label="Fornecedor" Clearable="true">
                <MudSelectItem T="string" Value="@("RAKUMART")">Rakumart</MudSelectItem>
                <MudSelectItem T="string" Value="@("ALIEXPRESS")">AliExpress</MudSelectItem>
            </MudSelect>
        </MudItem>
        <MudItem xs="6" md="2">
            <MudSelect T="string" Value="_marketplace" ValueChanged="v => SetAndReload(() => _marketplace = v)" Label="Marketplace" Clearable="true">
                <MudSelectItem T="string" Value="@("MERCADOLIVRE")">Mercado Livre</MudSelectItem>
                <MudSelectItem T="string" Value="@("SHOPEE")">Shopee</MudSelectItem>
            </MudSelect>
        </MudItem>
        <MudItem xs="4" md="1">
            <MudNumericField T="decimal" Value="_minMargin" ValueChanged="v => SetAndReload(() => _minMargin = v)" Label="Margem ≥ %" Min="0" Max="500" Step="5" />
        </MudItem>
        <MudItem xs="4" md="1">
            <MudNumericField T="decimal" Value="_minScore" ValueChanged="v => SetAndReload(() => _minScore = v)" Label="Score ≥" Min="0" Max="100" Step="5" />
        </MudItem>
        <MudItem xs="4" md="1">
            <MudNumericField T="int" Value="_minSold" ValueChanged="v => SetAndReload(() => _minSold = v)" Label="Vend./30d ≥" Min="0" Step="10" />
        </MudItem>
    </MudGrid>
</MudPaper>

<MudDataGrid @ref="_grid" T="OpportunityRow" ServerData="LoadAsync" Dense="true" Hover="true" FixedHeader="true"
             Height="calc(100vh - 330px)" SortMode="SortMode.Single" RowsPerPage="_size" Virtualize="false"
             Loading="_loading" LoadingProgressColor="Color.Primary">
    <Columns>
        <TemplateColumn Title="" Sortable="false" CellStyle="width:64px">
            <CellTemplate>
                <MudImage Src="@(context.Item.ImageUrl ?? "/img/placeholder.png")" Width="48" Height="48" ObjectFit="ObjectFit.Cover" Class="rounded" Alt="@context.Item.SupplierTitle" loading="lazy" />
            </CellTemplate>
        </TemplateColumn>
        <TemplateColumn Title="Fornecedor" Sortable="false">
            <CellTemplate>
                <MudStack Row="true" AlignItems="AlignItems.Center" Spacing="1">
                    <PlatformIcon Code="@context.Item.SupplierPlatform" />
                    <MudLink Href="@($"/produtos/{context.Item.SupplierProductId}")" Typo="Typo.body2" Class="text-truncate" Style="max-width:280px" title="@context.Item.SupplierTitle">@context.Item.SupplierTitle</MudLink>
                </MudStack>
                <MudText Typo="Typo.caption" Class="mud-text-secondary">MOQ @context.Item.Moq</MudText>
            </CellTemplate>
        </TemplateColumn>
        <TemplateColumn Title="Anúncio" Sortable="false">
            <CellTemplate>
                <MudStack Row="true" AlignItems="AlignItems.Center" Spacing="1">
                    <PlatformIcon Code="@context.Item.MarketplacePlatform" />
                    <MudLink Href="@context.Item.ListingUrl" Target="_blank" Typo="Typo.body2" Class="text-truncate" Style="max-width:280px" title="@context.Item.ListingTitle">@context.Item.ListingTitle</MudLink>
                </MudStack>
            </CellTemplate>
        </TemplateColumn>
        <PropertyColumn Property="x => x.LandedCostBrl" Title="Custo landed" SortBy="x => x.LandedCostBrl" CellClass="text-right" HeaderClass="text-right">
            <CellTemplate><MoneyText Value="context.Item.LandedCostBrl" /></CellTemplate>
        </PropertyColumn>
        <PropertyColumn Property="x => x.SellPriceBrl" Title="Preço venda" CellClass="text-right" HeaderClass="text-right">
            <CellTemplate><MoneyText Value="context.Item.SellPriceBrl" /></CellTemplate>
        </PropertyColumn>
        <PropertyColumn Property="x => x.NetMarginBrl" Title="Margem R$" CellClass="text-right" HeaderClass="text-right">
            <CellTemplate><MoneyText Value="context.Item.NetMarginBrl" Color="@MarginRules.ToHex(MarginRules.Classify(context.Item.MarginPct))" /></CellTemplate>
        </PropertyColumn>
        <PropertyColumn Property="x => x.MarginPct" Title="Margem %">
            <CellTemplate><MarginChip MarginPct="context.Item.MarginPct" MarginBrl="context.Item.NetMarginBrl" /></CellTemplate>
        </PropertyColumn>
        <PropertyColumn Property="x => x.SoldCount" Title="Vend./30d" CellClass="text-right" />
        <PropertyColumn Property="x => x.OpportunityScore" Title="Score">
            <CellTemplate>
                <MudProgressLinear Color="Color.Primary" Value="@((double)(context.Item.OpportunityScore ?? 0))" Max="100" Rounded="true" Size="Size.Medium" Style="width:80px">
                    <MudText Typo="Typo.caption">@context.Item.OpportunityScore?.ToString("N0")</MudText>
                </MudProgressLinear>
            </CellTemplate>
        </PropertyColumn>
        <TemplateColumn Title="Confiança" Sortable="false">
            <CellTemplate><ConfidenceBadge Confidence="@(context.Item.Confidence ?? 0)" Status="@context.Item.MatchStatus" /></CellTemplate>
        </TemplateColumn>
        <TemplateColumn Title="Qtd desejada" Sortable="false" CellStyle="width:120px">
            <CellTemplate>
                <MudNumericField T="int" Value="GetQty(context.Item)" ValueChanged="v => _qty[context.Item.Id] = v"
                                 Min="context.Item.Moq" Max="10000" Step="1" Margin="Margin.Dense" Variant="Variant.Outlined" HideSpinButtons="false"
                                 aria-label="@($"Quantidade desejada, mínimo {context.Item.Moq}")" />
            </CellTemplate>
        </TemplateColumn>
        <TemplateColumn Title="" Sortable="false" CellStyle="width:120px">
            <CellTemplate>
                <MudButton Variant="Variant.Filled" Color="Color.Primary" Size="Size.Small" StartIcon="@Icons.Material.Filled.ShoppingCart"
                           Disabled="@(_busyId == context.Item.Id || context.Item.MatchStatus == "rejected")" OnClick="() => BuyAsync(context.Item)">Comprar</MudButton>
            </CellTemplate>
        </TemplateColumn>
    </Columns>
    <NoRecordsContent><MudText Class="pa-6">Nenhuma oportunidade com esses filtros.</MudText></NoRecordsContent>
    <PagerContent><MudDataGridPager T="OpportunityRow" PageSizeOptions="new[] { 25, 50, 100 }" /></PagerContent>
</MudDataGrid>

@code {
    private MudDataGrid<OpportunityRow>? _grid;
    private readonly Dictionary<long, int> _qty = new();
    private CancellationTokenSource _cts = new();
    private bool _loading;
    private long? _busyId;

    // filtros (espelhados na query string)
    private string? _text, _group, _supplier, _marketplace;
    private decimal _minMargin, _minScore;
    private int _minSold, _size = 25;

    protected override void OnInitialized()
    {
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(Nav.Uri).Query);
        _text = q["q"]; _group = q["grupo"]; _supplier = q["forn"]; _marketplace = q["mkt"];
        decimal.TryParse(q["margem"], System.Globalization.CultureInfo.InvariantCulture, out _minMargin);
        decimal.TryParse(q["score"], System.Globalization.CultureInfo.InvariantCulture, out _minScore);
        int.TryParse(q["vend"], out _minSold);
        if (int.TryParse(q["size"], out var s) && s is 25 or 50 or 100) _size = s;
    }

    private async Task<GridData<OpportunityRow>> LoadAsync(GridState<OpportunityRow> state)
    {
        _cts.Cancel(); _cts.Dispose(); _cts = new CancellationTokenSource();   // cancela busca anterior
        var ct = _cts.Token;
        _loading = true;
        try
        {
            var sort = state.SortDefinitions.FirstOrDefault();
            var filter = new OpportunityFilter(_group, _supplier, _marketplace, _minMargin, _minScore, _minSold, _text,
                SortBy: MapSort(sort?.SortBy), SortDesc: sort?.Descending ?? true, Page: state.Page, Size: state.PageSize);
            UpdateUrl(filter);
            var result = await Opportunities.SearchAsync(filter, ct);
            return new GridData<OpportunityRow> { Items = result.Items, TotalItems = result.Total };
        }
        catch (OperationCanceledException) { return new GridData<OpportunityRow> { Items = [], TotalItems = 0 }; }
        finally { _loading = false; }
    }

    private static string MapSort(string? prop) => prop switch
    {
        nameof(OpportunityRow.MarginPct) => "margin_pct", nameof(OpportunityRow.NetMarginBrl) => "margin_brl",
        nameof(OpportunityRow.SoldCount) => "sold", nameof(OpportunityRow.LandedCostBrl) => "landed",
        nameof(OpportunityRow.SellPriceBrl) => "price", nameof(OpportunityRow.ComputedAt) => "computed_at", _ => "score" };

    private void UpdateUrl(OpportunityFilter f)
    {
        var url = Nav.GetUriWithQueryParameters("/oportunidades", new Dictionary<string, object?>
        {
            ["q"] = string.IsNullOrWhiteSpace(f.Text) ? null : f.Text, ["grupo"] = f.Group, ["forn"] = f.SupplierPlatform, ["mkt"] = f.MarketplacePlatform,
            ["margem"] = f.MinMarginPct == 0 ? null : f.MinMarginPct, ["score"] = f.MinScore == 0 ? null : f.MinScore,
            ["vend"] = f.MinSold30d == 0 ? null : f.MinSold30d, ["size"] = f.Size == 25 ? null : f.Size,
        });
        Nav.NavigateTo(url, replace: true);   // não recria o componente: mesma rota, só query string
    }

    private Task OnTextChanged(string v) => SetAndReload(() => _text = v);
    private async Task SetAndReload(Action set) { set(); if (_grid is not null) await _grid.ReloadServerData(); }
    private Task ClearFilters() => SetAndReload(() => { _text = _group = _supplier = _marketplace = null; _minMargin = _minScore = 0; _minSold = 0; });
    private int GetQty(OpportunityRow r) => _qty.TryGetValue(r.Id, out var q) ? Math.Max(q, r.Moq) : r.Moq;

    private async Task BuyAsync(OpportunityRow row)
    {
        var qty = GetQty(row);
        if (qty < row.Moq) { Snackbar.Add($"Quantidade mínima para este produto: {row.Moq}", Severity.Warning); return; }

        var preview = await Opportunities.GetBuyPreviewAsync(row.Id, CancellationToken.None);
        if (preview is null) { Snackbar.Add("Oportunidade não encontrada (pode ter sido recalculada).", Severity.Error); return; }

        var dialog = await Dialogs.ShowAsync<BuyConfirmDialog>("Confirmar compra",
            new DialogParameters<BuyConfirmDialog> { { d => d.Preview, preview }, { d => d.Qty, qty } },
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true, CloseOnEscapeKey = true });
        var result = await dialog.Result;
        if (result is null || result.Canceled) return;

        _busyId = row.Id;
        try
        {
            var state = await Auth.GetAuthenticationStateAsync();
            var userId = Guid.Parse(state.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
            var idemKey = $"{userId:N}:{row.Id}:{DateTimeOffset.UtcNow:yyyyMMddHHmm}"; // §4.3: usuário+oportunidade+minuto
            var orderId = await Orders.CreateAsync(row.Id, qty, userId, idemKey, CancellationToken.None);
            Snackbar.Add("Pedido criado. Acompanhe a execução na timeline.", Severity.Success);
            Nav.NavigateTo($"/pedidos/{orderId}");
        }
        catch (DomainException ex) { Snackbar.Add(ex.Message, Severity.Warning); }
        catch (Exception) { Snackbar.Add("Falha ao criar o pedido. Tente novamente.", Severity.Error); throw; }
        finally { _busyId = null; }
    }

    public void Dispose() { _cts.Cancel(); _cts.Dispose(); }
}
```

### 4. `Components/Dialogs/BuyConfirmDialog.razor`

```razor
@using System.Globalization
<MudDialog>
    <DialogContent>
        <MudText Typo="Typo.subtitle2" Class="mb-2">@Preview.SupplierTitle</MudText>
        <MudSimpleTable Dense="true" Elevation="0">
            <tbody>
                <tr><td>Fornecedor</td><td class="text-right"><PlatformIcon Code="@Preview.SupplierPlatform" /></td></tr>
                <tr><td>Quantidade</td><td class="text-right"><b>@Qty</b> (MOQ @Preview.Moq)</td></tr>
                <tr><td>Preço unitário</td><td class="text-right"><MoneyText Value="Preview.UnitPriceOrig" Currency="@Preview.Currency" Decimals="4" /></td></tr>
                <tr><td>Câmbio atual (@Preview.Currency→BRL)</td><td class="text-right">@Preview.FxRate.ToString("N4", PtBr) <MudText Typo="Typo.caption" Inline="true" Class="mud-text-secondary">será travado no pedido</MudText></td></tr>
                <tr><td>Custo landed unitário</td><td class="text-right"><MoneyText Value="Preview.LandedCostBrl" /></td></tr>
                <tr><td>Preço de venda de referência</td><td class="text-right"><MoneyText Value="Preview.SellPriceBrl" /></td></tr>
                <tr class="mud-theme-primary"><td><b>Total estimado (landed × qtd)</b></td><td class="text-right"><b><MoneyText Value="@(Preview.LandedCostBrl * Qty)" /></b></td></tr>
            </tbody>
        </MudSimpleTable>
        <MudAlert Severity="Severity.Info" Dense="true" Class="mt-3">
            O robô adiciona ao carrinho e <b>para antes do pagamento</b>. Você aprova o checkout na página do pedido.
        </MudAlert>
    </DialogContent>
    <DialogActions>
        <MudButton OnClick="() => Dialog.Cancel()">Cancelar</MudButton>
        <MudButton Color="Color.Primary" Variant="Variant.Filled" OnClick="() => Dialog.Close(DialogResult.Ok(true))" StartIcon="@Icons.Material.Filled.Check">Confirmar compra</MudButton>
    </DialogActions>
</MudDialog>

@code {
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    [CascadingParameter] private IMudDialogInstance Dialog { get; set; } = default!;
    [Parameter, EditorRequired] public BuyPreview Preview { get; set; } = default!;
    [Parameter, EditorRequired] public int Qty { get; set; }
}
```

### 5. Registro e navegação

- `Program.cs`: `AddScoped<OpportunityService>()` (já existe desde a fase 0; confirmar) e `AddScoped<OrderService>()`.
- `NavMenu.razor`: item "Oportunidades" (`Icons.Material.Filled.Insights`) apontando para `/oportunidades`.
- `Services/OrderService.cs`: manter como §1.3; adicionar `IOptions<PurchaseOptions>` com `PublishEnabled` (padrão `false` até a Fase 5) — quando `false`, não publica `PurchaseRequested` e o pedido fica em `Created`.

## Critérios de aceite (Given/When/Then)

- **Given** 10.000 oportunidades no banco, **When** abro `/oportunidades`, **Then** o grid mostra 25 linhas ordenadas por score desc, `TotalItems` correto, em < 500 ms (1 `COUNT` + 1 `SELECT` com `LIMIT/OFFSET`, verificados via log EF).
- **Given** filtro grupo = `mobile_acc` e margem ≥ 40, **When** aplico, **Then** URL vira `/oportunidades?grupo=mobile_acc&margem=40`; ao recarregar a aba os filtros e resultados são os mesmos.
- **Given** busca textual "fone tws", **When** digito, **Then** a consulta só dispara após 400 ms de inatividade e a anterior é cancelada.
- **Given** linha com MOQ 10 e Qtd = 10 (padrão), **When** tento digitar 3, **Then** o campo não aceita valor < 10 e Comprar usa 10.
- **Given** clico Comprar, **When** o diálogo abre, **Then** exibe total = landed × qtd, câmbio atual com 4 casas e aviso de human-in-the-loop; Cancelar não cria pedido.
- **Given** confirmo, **When** `OrderService.CreateAsync` retorna, **Then** existe 1 linha em `purchase_order` com `status='Created'`, `fx_rate_locked` preenchido, e navego para `/pedidos/{id}`.
- **Given** duplo clique em Comprar no mesmo minuto, **Then** o botão está desabilitado durante o await e, mesmo que passe, a mesma `idempotency_key` devolve o mesmo `orderId`.
- **Given** match com status `rejected`, **Then** a linha não aparece no grid.

## Testes

- `OpportunityServiceTests` (Testcontainers Postgres, seed de 3 plataformas, 2 grupos, 50 oportunidades): filtros individuais e combinados, ordenação por cada `SortBy`, paginação estável (página 2 não repete IDs da página 1), busca ILIKE acento-insensível (usar `unaccent` se disponível), match rejeitado excluído.
- `OrderServiceTests`: MOQ inferior lança `DomainException`; idempotência devolve mesmo Id; `fx_rate_locked` = taxa do `IFxRateProvider` falso.
- bUnit `BuyConfirmDialogTests`: renderiza total `R$ 1.250,00` para landed 125 × 10; botão Confirmar fecha com `DialogResult.Ok`.
- bUnit `OpportunitiesPageTests` com `OpportunityService` substituído por fake (classe não selada? — usar interface `IOpportunityQueries` fina apenas para teste, ou `virtual` nos métodos): grid renderiza 25 linhas, Comprar abre diálogo.

## Definition of Done

- [ ] `OpportunityService.SearchAsync` e `GetBuyPreviewAsync` com `AsNoTracking`, `Select` único e ordenação estável.
- [ ] `Opportunities.razor` completo: filtros, grid server-side, Qtd com `Min=MOQ`, Comprar, URL sincronizada, `IDisposable` cancelando CTS.
- [ ] `BuyConfirmDialog` em `Components/Dialogs/` retornando `DialogResult`.
- [ ] `OrderService.CreateAsync` com flag `PublishEnabled`; pedido nasce em `Created`.
- [ ] Índices de `opportunity` criados via migration.
- [ ] Testes de serviço (Testcontainers) e bUnit verdes; `dotnet build -warnaserror` verde.
- [ ] Smoke manual: filtros, ordenação por 3 colunas, compra até `/pedidos/{id}`, dark mode.

## Riscos e observações

- **Circuito longo**: `_qty` cresce com cada linha tocada; é um dicionário de `long→int` (irrelevante em memória), mas nunca armazene `OpportunityRow` em cache de página.
- **DbContext longo**: cada `LoadAsync` cria e descarta um contexto; o `CancellationToken` do CTS da página é passado ao EF para abortar queries obsoletas no Postgres (Npgsql cancela de verdade).
- **`StateHasChanged` fora do sync context**: todo código aqui roda em handlers de UI; `ReloadServerData` já sincroniza. Não usar `Task.Run`.
- **`NavigateTo` com `replace:true` na mesma rota**: não dispara `OnInitialized` de novo em .NET 10 quando a rota é a mesma; se observar recriação do componente, trocar para `[SupplyParameterFromQuery]` + `OnParametersSet`.
- **Câmbio no diálogo vs. câmbio travado**: o valor mostrado é o atual; `OrderService` trava o valor no momento da criação (pode diferir em centavos se o cache expirar entre a abertura e a confirmação — aceitável, registrado no pedido).
- **`ILike` em `title_normalized`**: para > 100k linhas, criar índice `pg_trgm` (`gin_trgm_ops`).
