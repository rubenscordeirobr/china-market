# 04-07 — Home com KPIs (`/`)

| Campo | Valor |
|---|---|
| Fase | 04 — Dashboard |
| Agente | blazor-mudblazor-ui |
| Depende de | 04-01 (tema), 04-02 (`OpportunityRow`/filtros via URL), 04-04 (`OrderStatusChip`), 04-06 (`ScrapeOpsService.GetWorkerHealthAsync`), 03-* (ApexCharts já referenciado em 04-03) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Substituir a Home placeholder por um painel de KPIs: tiles (`MudPaper`) com **oportunidades com margem > X** (X configurável pelo usuário, padrão 50%), **melhores 10 do dia**, **pedidos em andamento**, **última varredura por plataforma**, e mini-gráficos (sparklines) de oportunidades/dia e margem média/dia nos últimos 14 dias. `DashboardService` faz queries agregadas eficientes (uma ida ao banco por bloco, sem carregar linhas) com cache curto em memória.

## Contexto (trechos da arquitetura relevantes)

- §0: "Exibe oportunidades em um dashboard"; §6 telas principais — a Home é o ponto de entrada para Oportunidades, Pedidos e Operações.
- §2.3: `margin_pct`, `opportunity_score`, `computed_at` em `opportunity`; §2.2 `scrape_run.finished_at` por `scrape_job.platform_id`.
- §1.3: serviços com `IDbContextFactory`, `AsNoTracking`, projeções.
- §6.1 Global: `MudPaper` para tiles; gráficos com ApexCharts.
- 04-01 `MarginRules.HighFrom = 50` — valor padrão de X.

## Escopo

**Dentro**
- `Services/DashboardService.cs` com `GetSummaryAsync`, `GetTopTodayAsync`, `GetLastScrapeByPlatformAsync`, `GetDailySeriesAsync`; cache `IMemoryCache` de 60 s por chave.
- `Components/Pages/Home.razor`, `Components/Shared/StatTile.razor`, `Components/Shared/Sparkline.razor`.
- Persistência do limiar X em `user_preference.extra_json` (`{"homeMinMargin":50}`) via `UserPreferenceService` (estender com `GetExtraAsync<T>`/`SetExtraAsync<T>`).

**Fora**
- Relatórios financeiros (lucro realizado) — depende de pedidos concluídos (Fase 5+).
- Personalização de layout dos tiles.

## Tarefas

### 1. DTOs e `Services/DashboardService.cs`

```csharp
public sealed record DashboardSummary(int OppsAboveThreshold, decimal Threshold, int OppsTotal, decimal AvgMarginPct, int OrdersInProgress, int OrdersAwaitingHuman,
    int MatchesPendingReview, DateTimeOffset? LastOpportunityComputedAt);
public sealed record TopOpportunity(long Id, long SupplierProductId, string SupplierTitle, string? ImageUrl, string SupplierPlatform, string MarketplacePlatform,
    decimal NetMarginBrl, decimal MarginPct, decimal? Score, int? SoldCount);
public sealed record LastScrape(string Platform, string Role, DateTimeOffset? FinishedAt, string? Status, int ItemsFound, int BlocksDetected);
public sealed record DailyPoint(DateOnly Day, int Count, decimal AvgMarginPct);

public sealed class DashboardService(IDbContextFactory<AppDbContext> factory, IMemoryCache cache)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);

    public Task<DashboardSummary> GetSummaryAsync(decimal threshold, CancellationToken ct) =>
        cache.GetOrCreateAsync($"dash:summary:{threshold}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = Ttl;
            await using var db = await factory.CreateDbContextAsync(ct);
            var active = db.Opportunities.AsNoTracking().Where(o => o.Match.Status != "rejected");

            // Uma única consulta agregada para os números de oportunidade
            var opp = await active.GroupBy(_ => 1).Select(g => new
            {
                Above = g.Count(o => o.MarginPct >= threshold),
                Total = g.Count(),
                Avg = g.Average(o => (decimal?)o.MarginPct) ?? 0,
                Last = g.Max(o => (DateTimeOffset?)o.ComputedAt)
            }).FirstOrDefaultAsync(ct);

            var ord = await db.PurchaseOrders.AsNoTracking().GroupBy(_ => 1).Select(g => new
            {
                InProgress = g.Count(o => !OrderStatusChip.Terminal.Contains(o.Status)),
                Awaiting = g.Count(o => OrderStatusChip.NeedsHuman.Contains(o.Status))
            }).FirstOrDefaultAsync(ct);

            var pending = await db.ProductMatches.AsNoTracking().CountAsync(m => m.Status == "review", ct);

            return new DashboardSummary(opp?.Above ?? 0, threshold, opp?.Total ?? 0, Math.Round(opp?.Avg ?? 0, 1),
                ord?.InProgress ?? 0, ord?.Awaiting ?? 0, pending, opp?.Last);
        })!;

    public Task<IReadOnlyList<TopOpportunity>> GetTopTodayAsync(CancellationToken ct) =>
        cache.GetOrCreateAsync("dash:top10", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = Ttl;
            await using var db = await factory.CreateDbContextAsync(ct);
            var since = DateTimeOffset.UtcNow.AddHours(-24);
            return (IReadOnlyList<TopOpportunity>)await db.Opportunities.AsNoTracking()
                .Where(o => o.Match.Status != "rejected" && o.ComputedAt >= since)
                .OrderByDescending(o => o.OpportunityScore).ThenByDescending(o => o.NetMarginBrl).Take(10)
                .Select(o => new TopOpportunity(o.Id, o.Match.SupplierProductId, o.Match.SupplierProduct.TitleRaw, o.Match.SupplierProduct.ImageUrl,
                    o.Match.SupplierProduct.Platform.Code, o.Match.MarketplaceListing.Platform.Code, o.NetMarginBrl, o.MarginPct, o.OpportunityScore,
                    o.Match.MarketplaceListing.SoldCount))
                .ToListAsync(ct);
        })!;

    public Task<IReadOnlyList<LastScrape>> GetLastScrapeByPlatformAsync(CancellationToken ct) =>
        cache.GetOrCreateAsync("dash:lastscrape", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = Ttl;
            await using var db = await factory.CreateDbContextAsync(ct);
            // LEFT JOIN LATERAL: último run concluído por plataforma, em uma consulta
            return (IReadOnlyList<LastScrape>)await db.Platforms.AsNoTracking().OrderBy(p => p.Role).ThenBy(p => p.Code)
                .Select(p => new
                {
                    p.Code, p.Role,
                    Last = db.ScrapeRuns.Where(r => r.Job.PlatformId == p.Id && r.FinishedAt != null)
                            .OrderByDescending(r => r.FinishedAt).Select(r => new { r.FinishedAt, r.Status, r.ItemsFound, r.BlocksDetected }).FirstOrDefault()
                })
                .Select(x => new LastScrape(x.Code, x.Role, x.Last != null ? x.Last.FinishedAt : null, x.Last != null ? x.Last.Status : null,
                    x.Last != null ? x.Last.ItemsFound : 0, x.Last != null ? x.Last.BlocksDetected : 0))
                .ToListAsync(ct);
        })!;

    public Task<IReadOnlyList<DailyPoint>> GetDailySeriesAsync(int days, CancellationToken ct) =>
        cache.GetOrCreateAsync($"dash:daily:{days}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = Ttl;
            await using var db = await factory.CreateDbContextAsync(ct);
            var since = DateTimeOffset.UtcNow.Date.AddDays(-days + 1);
            var rows = await db.Opportunities.AsNoTracking()
                .Where(o => o.ComputedAt >= since && o.Match.Status != "rejected")
                .GroupBy(o => o.ComputedAt.Date)                                  // traduz para date_trunc/cast ::date
                .Select(g => new { Day = g.Key, Count = g.Count(), Avg = g.Average(o => o.MarginPct) })
                .OrderBy(x => x.Day).ToListAsync(ct);
            // Preenche dias sem dados com zero para a sparkline ficar contínua
            var map = rows.ToDictionary(r => DateOnly.FromDateTime(r.Day), r => r);
            var list = new List<DailyPoint>(days);
            for (var d = DateOnly.FromDateTime(since); d <= DateOnly.FromDateTime(DateTime.UtcNow); d = d.AddDays(1))
                list.Add(map.TryGetValue(d, out var r) ? new DailyPoint(d, r.Count, Math.Round(r.Avg, 1)) : new DailyPoint(d, 0, 0));
            return (IReadOnlyList<DailyPoint>)list;
        })!;
}
```

Registrar `AddMemoryCache()` (se ainda não) e `AddScoped<DashboardService>()`. O cache é por processo e compartilhado entre circuitos — 60 s é suficiente para a Home não gerar carga repetida a cada abertura.

### 2. `UserPreferenceService` — extra JSON (complemento do 04-01)

```csharp
public async Task<T?> GetExtraAsync<T>(Guid userId, string key, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var json = await db.UserPreferences.AsNoTracking().Where(x => x.UserId == userId).Select(x => x.ExtraJson).FirstOrDefaultAsync(ct);
    if (json is null) return default;
    using var doc = JsonDocument.Parse(json);
    return doc.RootElement.TryGetProperty(key, out var el) ? el.Deserialize<T>() : default;
}

public async Task SetExtraAsync<T>(Guid userId, string key, T value, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var pref = await db.UserPreferences.FirstOrDefaultAsync(x => x.UserId == userId, ct) ?? db.UserPreferences.Add(new UserPreference { UserId = userId }).Entity;
    var dict = pref.ExtraJson is null ? new Dictionary<string, JsonElement>() : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(pref.ExtraJson)!;
    dict[key] = JsonSerializer.SerializeToElement(value);
    pref.ExtraJson = JsonSerializer.Serialize(dict); pref.UpdatedAt = DateTimeOffset.UtcNow;
    await db.SaveChangesAsync(ct);
}
```

### 3. `Components/Shared/StatTile.razor` e `Sparkline.razor`

```razor
@* StatTile.razor *@
<MudPaper Elevation="1" Class="pa-4 d-flex flex-column" Style="min-height:120px" @onclick="OnClick" role="@(OnClick.HasDelegate ? "button" : null)" tabindex="@(OnClick.HasDelegate ? 0 : -1)">
    <MudStack Row="true" AlignItems="AlignItems.Center" Justify="Justify.SpaceBetween">
        <MudText Typo="Typo.subtitle2" Class="mud-text-secondary">@Label</MudText>
        <MudIcon Icon="@Icon" Color="@Color" />
    </MudStack>
    @if (Loading) { <MudSkeleton Width="60%" Height="36px" /> }
    else { <MudText Typo="Typo.h4" Style="font-variant-numeric: tabular-nums">@Value</MudText> }
    @if (Hint is not null) { <MudText Typo="Typo.caption" Class="mud-text-secondary">@Hint</MudText> }
    @ChildContent
</MudPaper>
@code {
    [Parameter, EditorRequired] public string Label { get; set; } = "";
    [Parameter] public string? Value { get; set; }
    [Parameter] public string? Hint { get; set; }
    [Parameter] public string Icon { get; set; } = Icons.Material.Filled.Insights;
    [Parameter] public Color Color { get; set; } = Color.Primary;
    [Parameter] public bool Loading { get; set; }
    [Parameter] public EventCallback OnClick { get; set; }
    [Parameter] public RenderFragment? ChildContent { get; set; }
}
```

```razor
@* Sparkline.razor — ApexChart mínimo, sem eixos, para séries diárias *@
@using ApexCharts
<ApexChart TItem="DailyPoint" Options="_opts" Height="48">
    <ApexPointSeries TItem="DailyPoint" Items="Items" Name="@Name" SeriesType="SeriesType.Area" XValue="@(p => p.Day.ToString("dd/MM"))" YValue="@Y" />
</ApexChart>
@code {
    [Parameter, EditorRequired] public IReadOnlyList<DailyPoint> Items { get; set; } = [];
    [Parameter, EditorRequired] public Func<DailyPoint, decimal?> Y { get; set; } = p => p.Count;
    [Parameter] public string Name { get; set; } = "";
    [Parameter] public string ColorHex { get; set; } = ChinaMarket.Web.Theme.ChinaMarketTheme.MarginHigh;
    private ApexChartOptions<DailyPoint> _opts = default!;
    protected override void OnInitialized() => _opts = new()
    {
        Chart = new Chart { Sparkline = new ChartSparkline { Enabled = true }, Animations = new Animations { Enabled = false }, Background = "transparent" },
        Colors = [ColorHex], Stroke = new Stroke { Curve = Curve.Smooth, Width = 2 },
        Fill = new Fill { Type = FillType.Gradient, Gradient = new FillGradient { OpacityFrom = 0.35, OpacityTo = 0.02 } },
        Tooltip = new Tooltip { Enabled = true, Y = new TooltipY { Title = new TooltipYTitle { Formatter = "function(){return ''}" } } },
    };
}
```

### 4. `Components/Pages/Home.razor`

```razor
@page "/"
@rendermode InteractiveServer
@attribute [Authorize]
@inject DashboardService Dash
@inject ScrapeOpsService Ops
@inject UserPreferenceService Prefs
@inject NavigationManager Nav
@inject AuthenticationStateProvider Auth

<PageTitle>ChinaMarket</PageTitle>
<PageHeader Title="Visão geral" Subtitle="@($"Atualizado {DateTime.Now:HH:mm} · última oportunidade calculada {_s?.LastOpportunityComputedAt?.ToLocalTime():dd/MM HH:mm}")">
    <Actions>
        <MudNumericField T="decimal" Value="_threshold" ValueChanged="OnThresholdChanged" Label="Margem mínima %" Min="0" Max="500" Step="5" Style="max-width:160px" Margin="Margin.Dense" Variant="Variant.Outlined" />
    </Actions>
</PageHeader>

<MudGrid Spacing="3">
    <MudItem xs="12" sm="6" lg="3">
        <StatTile Label="@($"Oportunidades com margem ≥ {_threshold:N0}%")" Value="@_s?.OppsAboveThreshold.ToString("N0", PtBr)" Hint="@($"de {_s?.OppsTotal:N0} ativas · média {_s?.AvgMarginPct:N1}%")"
                  Icon="@Icons.Material.Filled.TrendingUp" Color="Color.Success" Loading="_s is null" OnClick="@(() => Nav.NavigateTo($"/oportunidades?margem={_threshold}"))">
            @if (_daily is not null) { <Sparkline Items="_daily" Y="p => p.Count" Name="oportunidades/dia" /> }
        </StatTile>
    </MudItem>
    <MudItem xs="12" sm="6" lg="3">
        <StatTile Label="Margem média (14 dias)" Value="@($"{_s?.AvgMarginPct:N1}%")" Icon="@Icons.Material.Filled.Percent" Color="Color.Primary" Loading="_s is null">
            @if (_daily is not null) { <Sparkline Items="_daily" Y="p => p.AvgMarginPct" Name="margem média" ColorHex="@ChinaMarketTheme.MarginMedium" /> }
        </StatTile>
    </MudItem>
    <MudItem xs="12" sm="6" lg="3">
        <StatTile Label="Pedidos em andamento" Value="@_s?.OrdersInProgress.ToString()" Hint="@($"{_s?.OrdersAwaitingHuman} aguardando você")"
                  Icon="@Icons.Material.Filled.ShoppingCart" Color="@(_s?.OrdersAwaitingHuman > 0 ? Color.Warning : Color.Secondary)" Loading="_s is null"
                  OnClick="@(() => Nav.NavigateTo("/pedidos?status=" + string.Join(',', OrderStatusChip.NeedsHuman)))" />
    </MudItem>
    <MudItem xs="12" sm="6" lg="3">
        <StatTile Label="Matches para revisar" Value="@_s?.MatchesPendingReview.ToString()" Icon="@Icons.Material.Filled.RateReview" Color="Color.Tertiary" Loading="_s is null"
                  OnClick="@(() => Nav.NavigateTo("/revisao"))" />
    </MudItem>

    <MudItem xs="12" lg="8">
        <MudPaper Elevation="1" Class="pa-4">
            <MudStack Row="true" AlignItems="AlignItems.Center" Class="mb-2"><MudText Typo="Typo.h6">Melhores 10 das últimas 24 h</MudText><MudSpacer /><MudLink Href="/oportunidades">ver todas</MudLink></MudStack>
            <MudTable Items="_top" Dense="true" Hover="true" Elevation="0" Loading="_top is null" OnRowClick="@((TableRowClickEventArgs<TopOpportunity> e) => Nav.NavigateTo($"/produtos/{e.Item.SupplierProductId}"))" RowStyle="cursor:pointer">
                <HeaderContent><MudTh>#</MudTh><MudTh></MudTh><MudTh>Produto</MudTh><MudTh>Rota</MudTh><MudTh Style="text-align:right">Margem R$</MudTh><MudTh>Margem %</MudTh><MudTh Style="text-align:right">Vend./30d</MudTh><MudTh Style="text-align:right">Score</MudTh></HeaderContent>
                <RowTemplate Context="r">
                    <MudTd>@(_top!.IndexOf(r) + 1)</MudTd>
                    <MudTd><MudImage Src="@(r.ImageUrl ?? "/img/placeholder.png")" Width="36" Height="36" ObjectFit="ObjectFit.Cover" Class="rounded" /></MudTd>
                    <MudTd><MudText Typo="Typo.body2" Class="text-truncate" Style="max-width:320px" title="@r.SupplierTitle">@r.SupplierTitle</MudText></MudTd>
                    <MudTd><PlatformIcon Code="@r.SupplierPlatform" /> <MudIcon Icon="@Icons.Material.Filled.ArrowForward" Size="Size.Small" /> <PlatformIcon Code="@r.MarketplacePlatform" /></MudTd>
                    <MudTd Style="text-align:right"><MoneyText Value="r.NetMarginBrl" /></MudTd>
                    <MudTd><MarginChip MarginPct="r.MarginPct" /></MudTd>
                    <MudTd Style="text-align:right">@r.SoldCount</MudTd>
                    <MudTd Style="text-align:right">@r.Score?.ToString("N0")</MudTd>
                </RowTemplate>
                <NoRecordsContent><MudText Class="pa-4 mud-text-secondary">Nenhuma oportunidade calculada nas últimas 24 h. Verifique as varreduras.</MudText></NoRecordsContent>
            </MudTable>
        </MudPaper>
    </MudItem>

    <MudItem xs="12" lg="4">
        <MudPaper Elevation="1" Class="pa-4 mb-3">
            <MudText Typo="Typo.h6" Class="mb-2">Última varredura por plataforma</MudText>
            <MudList T="string" Dense="true">
                @foreach (var s in _scrapes ?? [])
                {
                    <MudListItem T="string">
                        <MudStack Row="true" AlignItems="AlignItems.Center" Spacing="2">
                            <PlatformIcon Code="@s.Platform" />
                            <div class="flex-grow-1">
                                <MudText Typo="Typo.body2">@s.Platform <MudText Typo="Typo.caption" Inline="true" Class="mud-text-secondary">(@s.Role)</MudText></MudText>
                                <MudText Typo="Typo.caption" Class="@(Stale(s) ? "mud-error-text" : "mud-text-secondary")">
                                    @(s.FinishedAt is { } f ? $"{Relative(f)} · {s.ItemsFound} itens · {s.BlocksDetected} bloqueios" : "nunca executado")
                                </MudText>
                            </div>
                            @if (Stale(s)) { <MudTooltip Text="Mais de 24 h sem varredura concluída"><MudIcon Icon="@Icons.Material.Filled.Warning" Color="Color.Warning" Size="Size.Small" /></MudTooltip> }
                        </MudStack>
                    </MudListItem>
                }
            </MudList>
            <MudLink Href="/operacoes" Class="mt-2 d-block">Ir para Operações</MudLink>
        </MudPaper>
        <MudPaper Elevation="1" Class="pa-4">
            <MudText Typo="Typo.h6" Class="mb-2">Workers</MudText>
            <MudChipSet T="string" ReadOnly="true">
                @foreach (var w in _workers ?? []) { <MudChip T="string" Size="Size.Small" Color="@(w.Alive ? Color.Success : Color.Error)" Icon="@(w.Alive ? Icons.Material.Filled.CheckCircle : Icons.Material.Filled.Cancel)">@w.Name</MudChip> }
            </MudChipSet>
        </MudPaper>
    </MudItem>
</MudGrid>

@code {
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private DashboardSummary? _s; private List<TopOpportunity>? _top; private IReadOnlyList<LastScrape>? _scrapes; private IReadOnlyList<DailyPoint>? _daily; private IReadOnlyList<WorkerHealth>? _workers;
    private decimal _threshold = MarginRules.HighFrom; private Guid _userId;

    protected override async Task OnInitializedAsync()
    {
        Guid.TryParse((await Auth.GetAuthenticationStateAsync()).User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out _userId);
        if (_userId != Guid.Empty) _threshold = await Prefs.GetExtraAsync<decimal?>(_userId, "homeMinMargin", CancellationToken.None) ?? MarginRules.HighFrom;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var ct = CancellationToken.None;
        var tS = Dash.GetSummaryAsync(_threshold, ct); var tT = Dash.GetTopTodayAsync(ct); var tL = Dash.GetLastScrapeByPlatformAsync(ct); var tD = Dash.GetDailySeriesAsync(14, ct); var tW = Ops.GetWorkerHealthAsync(ct);
        await Task.WhenAll(tS, tT, tL, tD, tW);
        _s = tS.Result; _top = [.. tT.Result]; _scrapes = tL.Result; _daily = tD.Result; _workers = tW.Result;
    }

    private async Task OnThresholdChanged(decimal v)
    {
        _threshold = v; _s = null;
        _s = await Dash.GetSummaryAsync(v, CancellationToken.None);
        if (_userId != Guid.Empty) await Prefs.SetExtraAsync(_userId, "homeMinMargin", v, CancellationToken.None);
    }

    private static bool Stale(LastScrape s) => s.FinishedAt is null || DateTimeOffset.UtcNow - s.FinishedAt > TimeSpan.FromHours(24);
    private static string Relative(DateTimeOffset t) { var d = DateTimeOffset.UtcNow - t; return d.TotalMinutes < 1 ? "agora" : d.TotalHours < 1 ? $"há {d.Minutes} min" : d.TotalDays < 1 ? $"há {(int)d.TotalHours} h" : $"há {(int)d.TotalDays} d"; }
}
```

`Ops.GetWorkerHealthAsync` requer que a Home não exija role `ops`; o serviço não tem autorização própria — OK para app interna.

## Critérios de aceite (Given/When/Then)

- **Given** 5.000 oportunidades ativas, 120 com margem ≥ 50%, **When** abro `/`, **Then** o tile mostra `120` e `de 5.000 ativas · média 31,4%`; a Home completa carrega em < 800 ms (queries: 1 agregada de oportunidades, 1 de pedidos, 1 count de matches, 1 top-10, 1 lateral de plataformas, 1 group-by diário, 1 MGET Redis).
- **Given** altero o limiar para 30, **Then** o tile recalcula (cache por chave `threshold`), a URL do clique passa a `/oportunidades?margem=30` e `user_preference.extra_json` contém `"homeMinMargin":30`; ao reabrir a Home o valor persiste.
- **Given** segunda abertura da Home em < 60 s (outro usuário), **Then** nenhuma query SQL é executada para os blocos cacheados (verificar log EF).
- **Given** plataforma sem run concluído há 30 h, **Then** item aparece em vermelho com ícone de aviso.
- **Given** 3 pedidos `AddedToCart`, **Then** tile "Pedidos em andamento" fica âmbar com hint "3 aguardando você"; clique abre `/pedidos?status=AwaitingHuman,PriceChanged,AddedToCart,AwaitingPayment`.
- **Given** sparkline de 14 dias com 3 dias sem dados, **Then** a série tem 14 pontos (zeros preenchidos).
- **Given** clique numa linha do top 10, **Then** navega para `/produtos/{supplierProductId}`.

## Testes

- `DashboardServiceTests` (Testcontainers): `GetSummaryAsync` com limiares 25/50; ignora rejeitados; `GetTopTodayAsync` exclui `computed_at` > 24 h e limita a 10; `GetLastScrapeByPlatformAsync` devolve 4 plataformas mesmo sem runs; `GetDailySeriesAsync` preenche zeros; cache: segunda chamada não toca o banco (contar comandos via `DbCommandInterceptor` de teste).
- `UserPreferenceServiceExtraTests`: `SetExtraAsync` preserva outras chaves do JSON.
- bUnit `StatTileTests` (loading → skeleton; `OnClick` dispara; `role="button"` só quando clicável), `HomePageTests` com serviços fakes (tiles, top 10, itens stale em vermelho).

## Definition of Done

- [ ] `DashboardService` com 4 métodos agregados, `IMemoryCache` 60 s, registrado em `Program.cs`.
- [ ] `UserPreferenceService.GetExtraAsync/SetExtraAsync`.
- [ ] `StatTile`, `Sparkline`, `Home.razor` completos; navegação por clique para páginas filtradas.
- [ ] Índices: `opportunity (computed_at DESC)`, `scrape_run (scrape_job_id, finished_at DESC)` via migration.
- [ ] Testes verdes; build `-warnaserror`; Lighthouse/axe sem erros críticos (ver 04-08).

## Riscos e observações

- **Ciclo de vida do circuito**: a Home não assina eventos (intencional — é a página mais aberta; polling zero). Se quiser "ao vivo", reutilizar o padrão do 04-05 apenas para o tile de pedidos.
- **DbContext longo**: nenhum; `LoadAsync` dispara 5 serviços em paralelo, cada um com contexto próprio.
- **`StateHasChanged` fora do sync context**: não aplicável; todas as atualizações vêm de `OnInitializedAsync`/handlers de UI.
- **`IMemoryCache` com `GetOrCreateAsync` e `CancellationToken`**: o `ct` capturado no factory do cache pode estar cancelado quando outro circuito reutiliza a entrada — por isso a Home passa `CancellationToken.None`. Não passar o token do circuito para métodos cacheados.
- **`GroupBy(_ => 1)`** traduz para agregação sem `GROUP BY` no Npgsql/EF 8; se a versão gerar SQL inválido, substituir por `SELECT` escalares separados (ainda 3 queries leves) ou `SqlQuery`.
- **Fuso horário da série diária**: `ComputedAt.Date` agrupa em UTC; dias "viram" às 21h de Brasília. Aceitável para sparkline; para relatório, usar `AT TIME ZONE 'America/Sao_Paulo'` via `SqlQuery`.
