# 04-04 — Página de Pedidos — lista (`/pedidos`)

| Campo | Valor |
|---|---|
| Fase | 04 — Dashboard |
| Agente | blazor-mudblazor-ui |
| Depende de | 04-01 (tema/componentes), 04-02 (`OrderService.CreateAsync` gerando pedidos), 00-* (`purchase_order`, `purchase_event`) |
| Estimativa | 1,5d |
| Status | todo |

## Objetivo

Listar `purchase_order` em um `MudDataGrid` server-side com status colorido por estado (`OrderStatusChip`), filtros (status, plataforma, período, "só meus pedidos", busca por título/ID) e link para o detalhe `/pedidos/{id}`. Expõe `OrderService.SearchAsync` e o componente `OrderStatusChip`, reutilizados pelo detalhe (04-05) e pela Home (04-07).

## Contexto (trechos da arquitetura relevantes)

- §6 tela 4 "Pedidos" e §6.1 serviços: `OrderService` com `CreateAsync`, `ApproveCheckoutAsync`, `CancelAsync`, `ResolveCaptchaAsync`, `GetTimelineAsync` — este spec acrescenta `SearchAsync`.
- §4.2 máquina de estados: `Created → Queued → Running → AwaitingHuman | PriceChanged | AddedToCart → CheckoutApproved → AwaitingPayment → Completed`, mais `Failed` e `Cancelled`. As cores do chip seguem esses estados.
- §2.2 `purchase_order(id uuid, user_id, opportunity_id, platform_id, status, requested_qty, est_total_brl, fx_rate_locked, created_at, updated_at)`.
- §1.3: `IDbContextFactory`, `AsNoTracking`, `Select` para records.

## Escopo

**Dentro**
- `OrderStatus` como enum em `ChinaMarket.Core` (se ainda não existir; persistido como string) + mapa de cor/ícone/rotulo pt-BR em `Components/Shared/OrderStatusChip.razor`.
- `OrderService.SearchAsync(OrderFilter)` + `OrderListRow`.
- `Components/Pages/Orders.razor` com grid, filtros e paginação; filtros na query string (mesma técnica do 04-02).
- Item de menu "Pedidos" com badge de pedidos aguardando humano (`OrderService.CountAwaitingAsync`).

**Fora**
- Detalhe/timeline (04-05), ações de aprovar/cancelar.
- Exportação e relatórios financeiros.

## Tarefas

### 1. Enum e chip de status

```csharp
// ChinaMarket.Core/Enums/OrderStatus.cs (coordenar com dotnet-core-data se não existir)
public enum OrderStatus { Created, Queued, Running, AwaitingHuman, PriceChanged, AddedToCart, CheckoutApproved, AwaitingPayment, Completed, Failed, Cancelled }
```

```razor
@* Components/Shared/OrderStatusChip.razor *@
<MudChip T="string" Size="@Size" Color="@Meta.Color" Icon="@Meta.Icon" Variant="Variant.Filled" aria-label="@($"Status {Meta.Label}")">@Meta.Label</MudChip>

@code {
    [Parameter, EditorRequired] public string Status { get; set; } = "Created";
    [Parameter] public Size Size { get; set; } = Size.Small;
    private (string Label, Color Color, string Icon) Meta => Describe(Status);

    public static (string Label, Color Color, string Icon) Describe(string s) => s switch
    {
        "Created"          => ("Criado", Color.Default, Icons.Material.Filled.FiberNew),
        "Queued"           => ("Na fila", Color.Info, Icons.Material.Filled.Schedule),
        "Running"          => ("Executando", Color.Primary, Icons.Material.Filled.PlayArrow),
        "AwaitingHuman"    => ("Aguardando humano", Color.Warning, Icons.Material.Filled.PanTool),
        "PriceChanged"     => ("Preço mudou", Color.Warning, Icons.Material.Filled.PriceChange),
        "AddedToCart"      => ("No carrinho", Color.Secondary, Icons.Material.Filled.ShoppingCart),
        "CheckoutApproved" => ("Checkout aprovado", Color.Secondary, Icons.Material.Filled.ThumbUp),
        "AwaitingPayment"  => ("Aguardando pagamento", Color.Tertiary, Icons.Material.Filled.Payments),
        "Completed"        => ("Concluído", Color.Success, Icons.Material.Filled.CheckCircle),
        "Failed"           => ("Falhou", Color.Error, Icons.Material.Filled.Error),
        "Cancelled"        => ("Cancelado", Color.Dark, Icons.Material.Filled.Cancel),
        _                  => (s, Color.Default, Icons.Material.Filled.HelpOutline),
    };

    public static readonly string[] NeedsHuman = ["AwaitingHuman", "PriceChanged", "AddedToCart", "AwaitingPayment"];
    public static readonly string[] Terminal = ["Completed", "Failed", "Cancelled"];
}
```

### 2. DTOs e `OrderService.SearchAsync` — `Services/OrderService.cs` (adicionar ao serviço existente)

```csharp
public sealed record OrderFilter(
    string[]? Statuses = null, string? Platform = null, Guid? UserId = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, string? Text = null,
    string SortBy = "created_at", bool SortDesc = true, int Page = 0, int Size = 25);

public sealed record OrderListRow(
    Guid Id, string Platform, string SupplierTitle, string? ImageUrl, long OpportunityId, long SupplierProductId,
    string Status, int RequestedQty, decimal EstTotalBrl, decimal FxRateLocked, string UserEmail,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string? LastStep, string? LastMessage);

public async Task<PagedResult<OrderListRow>> SearchAsync(OrderFilter f, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var q = db.PurchaseOrders.AsNoTracking().AsQueryable();

    if (f.Statuses is { Length: > 0 }) q = q.Where(o => f.Statuses.Contains(o.Status));
    if (f.Platform is not null) q = q.Where(o => o.Platform.Code == f.Platform);
    if (f.UserId is not null) q = q.Where(o => o.UserId == f.UserId);
    if (f.From is not null) q = q.Where(o => o.CreatedAt >= f.From);
    if (f.To is not null) q = q.Where(o => o.CreatedAt < f.To.Value.AddDays(1));
    if (!string.IsNullOrWhiteSpace(f.Text))
    {
        var t = f.Text.Trim();
        q = Guid.TryParse(t, out var id)
            ? q.Where(o => o.Id == id)
            : q.Where(o => EF.Functions.ILike(o.Opportunity.Match.SupplierProduct.TitleNormalized, $"%{t}%"));
    }

    var total = await q.CountAsync(ct);

    IOrderedQueryable<PurchaseOrder> ordered = (f.SortBy, f.SortDesc) switch
    {
        ("updated_at", true)  => q.OrderByDescending(o => o.UpdatedAt),
        ("updated_at", false) => q.OrderBy(o => o.UpdatedAt),
        ("total", true)       => q.OrderByDescending(o => o.EstTotalBrl),
        ("total", false)      => q.OrderBy(o => o.EstTotalBrl),
        ("status", true)      => q.OrderByDescending(o => o.Status),
        ("status", false)     => q.OrderBy(o => o.Status),
        (_, false)            => q.OrderBy(o => o.CreatedAt),
        _                     => q.OrderByDescending(o => o.CreatedAt),
    };

    var items = await ordered.ThenBy(o => o.Id).Skip(f.Page * f.Size).Take(f.Size)
        .Select(o => new OrderListRow(
            o.Id, o.Platform.Code,
            o.Opportunity.Match.SupplierProduct.TitleRaw, o.Opportunity.Match.SupplierProduct.ImageUrl,
            o.OpportunityId, o.Opportunity.Match.SupplierProductId,
            o.Status, o.RequestedQty, o.EstTotalBrl, o.FxRateLocked, o.User.Email!,
            o.CreatedAt, o.UpdatedAt,
            o.Events.OrderByDescending(e => e.OccurredAt).Select(e => e.Step).FirstOrDefault(),
            o.Events.OrderByDescending(e => e.OccurredAt).Select(e => e.Message).FirstOrDefault()))
        .ToListAsync(ct);

    return new(items, total);
}

public async Task<int> CountAwaitingAsync(CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    return await db.PurchaseOrders.AsNoTracking().CountAsync(o => OrderStatusChip.NeedsHuman.Contains(o.Status), ct);
}
```

As duas subconsultas de `Events` são traduzidas pelo EF para `LEFT JOIN LATERAL ... LIMIT 1` — uma única ida ao banco. Índice: `purchase_event (purchase_order_id, occurred_at DESC)` e `purchase_order (status, created_at DESC)`.

### 3. `Components/Pages/Orders.razor`

```razor
@page "/pedidos"
@rendermode InteractiveServer
@attribute [Authorize]
@inject OrderService Orders
@inject NavigationManager Nav
@inject AuthenticationStateProvider Auth
@implements IDisposable

<PageTitle>Pedidos — ChinaMarket</PageTitle>
<PageHeader Title="Pedidos" Subtitle="Compras solicitadas ao robô e seu estado atual">
    <Actions>
        <MudSwitch T="bool" Value="_onlyMine" ValueChanged="v => SetAndReload(() => _onlyMine = v)" Label="Só meus pedidos" Color="Color.Primary" />
        <MudButton Variant="Variant.Outlined" StartIcon="@Icons.Material.Filled.Refresh" OnClick="() => _grid!.ReloadServerData()">Atualizar</MudButton>
    </Actions>
</PageHeader>

<MudPaper Elevation="1" Class="pa-3 mb-3">
    <MudGrid Spacing="2" AlignItems="Center">
        <MudItem xs="12" md="3">
            <MudTextField T="string" Value="_text" ValueChanged="v => SetAndReload(() => _text = v)" Label="Buscar por título ou ID" Immediate="true" DebounceInterval="400" Clearable="true"
                          Adornment="Adornment.Start" AdornmentIcon="@Icons.Material.Filled.Search" />
        </MudItem>
        <MudItem xs="12" md="4">
            <MudSelect T="string" SelectedValues="_statuses" SelectedValuesChanged="v => SetAndReload(() => _statuses = v.ToArray())" MultiSelection="true" Label="Status" Clearable="true"
                       MultiSelectionTextFunc="@(s => s.Count == 0 ? "Todos" : $"{s.Count} selecionado(s)")">
                @foreach (var s in Enum.GetNames<OrderStatus>()) { <MudSelectItem T="string" Value="@s">@OrderStatusChip.Describe(s).Label</MudSelectItem> }
            </MudSelect>
        </MudItem>
        <MudItem xs="6" md="2">
            <MudSelect T="string" Value="_platform" ValueChanged="v => SetAndReload(() => _platform = v)" Label="Fornecedor" Clearable="true">
                <MudSelectItem T="string" Value="@("RAKUMART")">Rakumart</MudSelectItem>
                <MudSelectItem T="string" Value="@("ALIEXPRESS")">AliExpress</MudSelectItem>
            </MudSelect>
        </MudItem>
        <MudItem xs="6" md="3">
            <MudDateRangePicker DateRange="_range" DateRangeChanged="r => SetAndReload(() => _range = r)" Label="Período de criação" Clearable="true" Culture="@PtBr" DateFormat="dd/MM/yyyy" />
        </MudItem>
    </MudGrid>
</MudPaper>

<MudDataGrid @ref="_grid" T="OrderListRow" ServerData="LoadAsync" Dense="true" Hover="true" FixedHeader="true" Height="calc(100vh - 330px)"
             SortMode="SortMode.Single" RowsPerPage="25" RowClick="@(e => Nav.NavigateTo($"/pedidos/{e.Item.Id}"))" RowStyle="cursor:pointer">
    <Columns>
        <TemplateColumn Title="" Sortable="false" CellStyle="width:56px">
            <CellTemplate><MudImage Src="@(context.Item.ImageUrl ?? "/img/placeholder.png")" Width="40" Height="40" ObjectFit="ObjectFit.Cover" Class="rounded" /></CellTemplate>
        </TemplateColumn>
        <TemplateColumn Title="Produto" Sortable="false">
            <CellTemplate>
                <MudStack Spacing="0">
                    <MudStack Row="true" AlignItems="AlignItems.Center" Spacing="1">
                        <PlatformIcon Code="@context.Item.Platform" />
                        <MudText Typo="Typo.body2" Class="text-truncate" Style="max-width:360px" title="@context.Item.SupplierTitle">@context.Item.SupplierTitle</MudText>
                    </MudStack>
                    <MudText Typo="Typo.caption" Class="mud-text-secondary">@context.Item.Id.ToString("N")[..8] · @context.Item.UserEmail</MudText>
                </MudStack>
            </CellTemplate>
        </TemplateColumn>
        <PropertyColumn Property="x => x.Status" Title="Status">
            <CellTemplate>
                <OrderStatusChip Status="@context.Item.Status" />
                @if (context.Item.LastMessage is not null) { <MudText Typo="Typo.caption" Class="mud-text-secondary d-block text-truncate" Style="max-width:220px" title="@context.Item.LastMessage">@context.Item.LastStep: @context.Item.LastMessage</MudText> }
            </CellTemplate>
        </PropertyColumn>
        <PropertyColumn Property="x => x.RequestedQty" Title="Qtd" CellClass="text-right" Sortable="false" />
        <PropertyColumn Property="x => x.EstTotalBrl" Title="Total estimado" CellClass="text-right">
            <CellTemplate><MoneyText Value="context.Item.EstTotalBrl" /></CellTemplate>
        </PropertyColumn>
        <PropertyColumn Property="x => x.FxRateLocked" Title="Câmbio travado" Sortable="false" CellClass="text-right" Format="N4" Culture="@PtBr" />
        <PropertyColumn Property="x => x.CreatedAt" Title="Criado em">
            <CellTemplate><MudText Typo="Typo.body2">@context.Item.CreatedAt.ToLocalTime().ToString("dd/MM/yy HH:mm")</MudText></CellTemplate>
        </PropertyColumn>
        <PropertyColumn Property="x => x.UpdatedAt" Title="Atualizado">
            <CellTemplate><MudTooltip Text="@context.Item.UpdatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")"><MudText Typo="Typo.body2">@Relative(context.Item.UpdatedAt)</MudText></MudTooltip></CellTemplate>
        </PropertyColumn>
        <TemplateColumn Sortable="false" CellStyle="width:48px">
            <CellTemplate><MudIconButton Icon="@Icons.Material.Filled.ChevronRight" Href="@($"/pedidos/{context.Item.Id}")" aria-label="Abrir pedido" /></CellTemplate>
        </TemplateColumn>
    </Columns>
    <NoRecordsContent><MudText Class="pa-6">Nenhum pedido encontrado.</MudText></NoRecordsContent>
    <PagerContent><MudDataGridPager T="OrderListRow" PageSizeOptions="new[] { 25, 50, 100 }" /></PagerContent>
</MudDataGrid>

@code {
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private MudDataGrid<OrderListRow>? _grid;
    private CancellationTokenSource _cts = new();
    private string? _text, _platform; private string[] _statuses = []; private bool _onlyMine; private DateRange? _range; private Guid _userId;

    protected override async Task OnInitializedAsync()
    {
        var state = await Auth.GetAuthenticationStateAsync();
        Guid.TryParse(state.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out _userId);
        var q = HttpUtility.ParseQueryString(new Uri(Nav.Uri).Query);
        _text = q["q"]; _platform = q["forn"]; _onlyMine = q["meus"] == "1";
        _statuses = (q["status"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    private async Task<GridData<OrderListRow>> LoadAsync(GridState<OrderListRow> state)
    {
        _cts.Cancel(); _cts.Dispose(); _cts = new();
        var sort = state.SortDefinitions.FirstOrDefault();
        var f = new OrderFilter(_statuses.Length == 0 ? null : _statuses, _platform, _onlyMine ? _userId : null,
            _range?.Start is { } s ? new DateTimeOffset(s) : null, _range?.End is { } e ? new DateTimeOffset(e) : null, _text,
            SortBy: sort?.SortBy switch { nameof(OrderListRow.UpdatedAt) => "updated_at", nameof(OrderListRow.EstTotalBrl) => "total", nameof(OrderListRow.Status) => "status", _ => "created_at" },
            SortDesc: sort?.Descending ?? true, Page: state.Page, Size: state.PageSize);
        Nav.NavigateTo(Nav.GetUriWithQueryParameters("/pedidos", new Dictionary<string, object?>
            { ["q"] = _text, ["forn"] = _platform, ["meus"] = _onlyMine ? "1" : null, ["status"] = _statuses.Length == 0 ? null : string.Join(',', _statuses) }), replace: true);
        try
        {
            var r = await Orders.SearchAsync(f, _cts.Token);
            return new() { Items = r.Items, TotalItems = r.Total };
        }
        catch (OperationCanceledException) { return new() { Items = [], TotalItems = 0 }; }
    }

    private async Task SetAndReload(Action set) { set(); if (_grid is not null) await _grid.ReloadServerData(); }

    private static string Relative(DateTimeOffset t)
    {
        var d = DateTimeOffset.UtcNow - t;
        return d.TotalMinutes < 1 ? "agora" : d.TotalHours < 1 ? $"há {d.Minutes} min" : d.TotalDays < 1 ? $"há {(int)d.TotalHours} h" : $"há {(int)d.TotalDays} d";
    }

    public void Dispose() { _cts.Cancel(); _cts.Dispose(); }
}
```

### 4. Menu com badge

Em `NavMenu.razor`, injetar `OrderService` e renderizar:

```razor
<MudNavLink Href="/pedidos" Icon="@Icons.Material.Filled.ReceiptLong">
    Pedidos @if (_awaiting > 0) { <MudBadge Content="_awaiting" Color="Color.Warning" Class="ml-2" /> }
</MudNavLink>
@code {
    private int _awaiting;
    protected override async Task OnInitializedAsync() => _awaiting = await Orders.CountAwaitingAsync(CancellationToken.None);
}
```

Na Fase 5 o badge passa a ouvir `OrderProgressBroadcaster` (mesmo padrão do 04-05); por ora só carrega na montagem.

## Critérios de aceite (Given/When/Then)

- **Given** 200 pedidos, **When** abro `/pedidos`, **Then** vejo 25 ordenados por `created_at` desc, com chip de status colorido e último evento na linha.
- **Given** filtro status = `AwaitingHuman,PriceChanged`, **Then** URL contém `status=AwaitingHuman,PriceChanged` e só pedidos nesses estados aparecem.
- **Given** "Só meus pedidos" ligado, **Then** só pedidos do usuário logado; URL `meus=1`.
- **Given** busca por GUID completo, **Then** retorna exatamente aquele pedido; busca por texto usa ILIKE no título do produto.
- **Given** clico em uma linha, **Then** navego para `/pedidos/{id}`.
- **Given** há 3 pedidos `AddedToCart`, **Then** o menu mostra badge `3`.
- **Given** a query é executada, **Then** o log do EF mostra exatamente 2 comandos SQL (COUNT + SELECT com LATERAL), sem N+1.

## Testes

- `OrderServiceSearchTests` (Testcontainers): filtros por status múltiplo, plataforma, usuário, período (inclusivo no fim), texto por GUID e título; `LastStep/LastMessage` vêm do evento mais recente; ordenação estável com `ThenBy(Id)`.
- `CountAwaitingAsyncTests`: conta apenas estados de `NeedsHuman`.
- bUnit `OrderStatusChipTests`: cada um dos 11 estados renderiza rótulo pt-BR e classe de cor esperada; desconhecido cai no default.
- bUnit `OrdersPageTests` (serviço fake): grid com 3 linhas, clique navega (verificar `NavigationManager.Uri` do bUnit).

## Definition of Done

- [ ] `OrderStatus` enum e `OrderStatusChip` com `Describe`, `NeedsHuman`, `Terminal`.
- [ ] `OrderService.SearchAsync` e `CountAwaitingAsync` com `AsNoTracking`, projeção única, ordenação estável.
- [ ] `Orders.razor` com filtros, grid server-side, query string, `IDisposable`.
- [ ] Índices `purchase_event (purchase_order_id, occurred_at DESC)` e `purchase_order (status, created_at DESC)` via migration.
- [ ] Menu com badge de pedidos aguardando humano.
- [ ] Testes verdes; build `-warnaserror`; smoke manual.

## Riscos e observações

- **Ciclo de vida do circuito**: o grid não mantém entidades; `OrderListRow` é record imutável. `NavMenu` carrega o badge uma vez por circuito — aceitável até a Fase 5.
- **DbContext longo**: um contexto por `SearchAsync`; cancelamento via CTS da página.
- **`RowClick` + `MudIconButton Href`**: o clique no ícone dispara também o `RowClick`; ambos levam ao mesmo destino, sem conflito.
- **`MudDateRangePicker` devolve `DateTime` local** (Kind Unspecified): converter com `new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt))` se o servidor rodar em UTC e o usuário em `America/Sao_Paulo`; fixar `TimeZoneInfo` do app em `America/Sao_Paulo` via configuração para evitar deslocamentos de 3 h.
- **`o.User.Email`**: `PurchaseOrder.User` é navegação para `AppUser` (Identity); se a entidade não tiver navegação, fazer `join` explícito em `db.Users`.
