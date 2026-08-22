# 07 — Fila de Revisão Humana de Matches (MudBlazor)

| Campo | Valor |
|---|---|
| Fase | 03 — Match IA |
| Agente | blazor-mudblazor-ui |
| Depende de | 00-01 (Web + Identity + MudBlazor), 00-03 (entidades), 02-05 (recalc de opportunity), 03-06 (product_match populado com `review`) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Entregar a página **"Revisão de Matches"** (`/revisao-matches`): o revisor vê, lado a lado, imagem/título/atributos do produto do fornecedor e do anúncio do marketplace, o `rationale` do LLM e o resultado das regras, e decide **Confirmar** (`C`/`→`) ou **Rejeitar** (`R`/`←`) com atalhos de teclado. Cada decisão grava `product_match.status`, cria uma linha em `match_label` (dataset de treino, 03-08) e dispara o recálculo da oportunidade ao confirmar.

## Contexto

§3.2: "confidence 0.70–0.89 → status = review → fila humana no dashboard". §3.2 Estágio 6: "cada confirmação/rejeição humana no dashboard vira exemplo rotulado". §6 tela 3: "Fila de revisão de match — lado a lado com imagens; ações rápidas (teclado) alimentam o aprendizado". §6.1: `MudCarousel`/`MudImage` lado a lado, `MudButtonGroup` Confirmar/Rejeitar, `MudExpansionPanels` com `llm_rationale`, atalhos via `@onkeydown`. §6.1 tabela de serviços: `MatchReviewService.GetPendingAsync() / ConfirmAsync(id, userId) / RejectAsync(id, userId)`. §1.3: `IDbContextFactory`, `AsNoTracking`, DTOs. Regra do agente matching-ai: expor `IMatchLabelSink`.

## Escopo

**Dentro**
- Entidade `MatchLabel` + migration (delegar a dotnet-core-data; DDL abaixo).
- `IMatchLabelSink` (em `ChinaMarket.Matching`) e implementação EF `DbMatchLabelSink`.
- `MatchReviewService` (`ChinaMarket.Web/Services`).
- Página `Components/Pages/MatchReview.razor` + componente `Components/Shared/MatchSideBySide.razor`.
- Filtros: plataforma, grupo, faixa de confiança; ordenação por `llm_confidence` desc e `opportunity_score` desc quando disponível.
- Publicação de `OpportunityRecalcRequested` ao confirmar; ao rejeitar, marcar `opportunity` como inativa (se existir).
- Testes de serviço com Testcontainers; teste bUnit da página.

**Fora**
- Página de detalhe do produto (Fase 4). Edição de atributos pelo revisor (backlog). Treino ML.NET (03-08).

## Tarefas

### 1. Entidade — `src/ChinaMarket.Core/Entities/MatchLabel.cs` (dotnet-core-data)

```sql
CREATE TABLE match_label (
    id                      BIGSERIAL PRIMARY KEY,
    product_match_id        BIGINT NOT NULL REFERENCES product_match(id),
    supplier_product_id     BIGINT NOT NULL,
    marketplace_listing_id  BIGINT NOT NULL,
    label                   BOOLEAN NOT NULL,            -- true = mesmo produto
    source                  VARCHAR(12) NOT NULL,        -- human | llm_auto | import
    similarity_score        NUMERIC(5,4),
    llm_confidence          NUMERIC(5,4),
    matched_attributes      INT,
    price_ratio             NUMERIC(8,4),                -- preço_ml / landed
    token_jaccard           NUMERIC(5,4),
    supplier_title          TEXT NOT NULL,               -- snapshot (títulos mudam)
    listing_title           TEXT NOT NULL,
    labeled_by              UUID,
    labeled_at              TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX ix_match_label_labeled_at ON match_label (labeled_at DESC);
```

```csharp
public sealed class MatchLabel
{
    public long Id { get; set; }
    public long ProductMatchId { get; set; }
    public long SupplierProductId { get; set; }
    public long MarketplaceListingId { get; set; }
    public bool Label { get; set; }
    public string Source { get; set; } = "human";
    public decimal? SimilarityScore { get; set; }
    public decimal? LlmConfidence { get; set; }
    public int? MatchedAttributes { get; set; }
    public decimal? PriceRatio { get; set; }
    public decimal? TokenJaccard { get; set; }
    public string SupplierTitle { get; set; } = "";
    public string ListingTitle { get; set; } = "";
    public Guid? LabeledBy { get; set; }
    public DateTimeOffset LabeledAt { get; set; } = DateTimeOffset.UtcNow;
}
```

### 2. Sink — `src/ChinaMarket.Matching/Labels/IMatchLabelSink.cs`

```csharp
public sealed record MatchLabelInput(long ProductMatchId, bool Label, string Source, Guid? UserId);

public interface IMatchLabelSink
{
    Task RecordAsync(MatchLabelInput input, CancellationToken ct);
}

public sealed class DbMatchLabelSink(IDbContextFactory<AppDbContext> factory, ITitleNormalizer normalizer) : IMatchLabelSink
{
    public async Task RecordAsync(MatchLabelInput i, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var m = await db.ProductMatches.AsNoTracking()
            .Where(x => x.Id == i.ProductMatchId)
            .Select(x => new { x.Id, x.SupplierProductId, x.MarketplaceListingId, x.SimilarityScore, x.LlmConfidence, x.LlmRationale,
                               SpTitle = x.SupplierProduct.TitleRaw, LTitle = x.MarketplaceListing.TitleRaw,
                               LPrice = x.MarketplaceListing.CurrentPriceBrl,
                               Landed = db.Opportunities.Where(o => o.ProductMatchId == x.Id).Select(o => (decimal?)o.LandedCostBrl).FirstOrDefault() })
            .FirstAsync(ct);

        var a = normalizer.Normalize(m.SpTitle).Tokens.ToHashSet();
        var b = normalizer.Normalize(m.LTitle).Tokens.ToHashSet();
        var jaccard = a.Count + b.Count == 0 ? 0 : (decimal)a.Intersect(b).Count() / a.Union(b).Count();
        int? matchedAttrs = m.LlmRationale is null ? null
            : JsonDocument.Parse(m.LlmRationale).RootElement.TryGetProperty("rule", out var r) && r.TryGetProperty("matched_attributes", out var ma) ? ma.GetInt32() : null;

        db.MatchLabels.Add(new MatchLabel
        {
            ProductMatchId = m.Id, SupplierProductId = m.SupplierProductId, MarketplaceListingId = m.MarketplaceListingId,
            Label = i.Label, Source = i.Source, SimilarityScore = m.SimilarityScore, LlmConfidence = m.LlmConfidence,
            MatchedAttributes = matchedAttrs, PriceRatio = m.Landed is > 0 ? m.LPrice / m.Landed : null, TokenJaccard = jaccard,
            SupplierTitle = m.SpTitle, ListingTitle = m.LTitle, LabeledBy = i.UserId
        });
        await db.SaveChangesAsync(ct);
    }
}
```

### 3. Serviço — `src/ChinaMarket.Web/Services/MatchReviewService.cs`

```csharp
public sealed record ReviewFilter(short? PlatformId = null, string? Group = null, double MinConfidence = 0, double MaxConfidence = 1, int Page = 0, int Size = 20);

public sealed record ReviewSide(string Title, string? ImageUrl, string Url, string AttributesJson, decimal PriceBrl, string PlatformCode, int? SoldCount);

public sealed record ReviewItem(long MatchId, double Similarity, double? Confidence, string? RationaleJson,
    ReviewSide Supplier, ReviewSide Listing, decimal? LandedCostBrl, decimal? MarginPct, DateTimeOffset CreatedAt)
{
    public string[] Differences => RationaleJson is null ? [] :
        JsonDocument.Parse(RationaleJson).RootElement.TryGetProperty("llm", out var l) && l.ValueKind == JsonValueKind.Object
        && l.TryGetProperty("differences", out var d) ? d.EnumerateArray().Select(x => x.GetString()!).ToArray() : [];
    public string Rationale => RationaleJson is null ? "" :
        JsonDocument.Parse(RationaleJson).RootElement.TryGetProperty("llm", out var l) && l.ValueKind == JsonValueKind.Object
        && l.TryGetProperty("rationale", out var r) ? r.GetString() ?? "" : "";
}

public sealed class MatchReviewService(IDbContextFactory<AppDbContext> factory, IMatchLabelSink labels, IPublishEndpoint bus)
{
    public async Task<PagedResult<ReviewItem>> GetPendingAsync(ReviewFilter f, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.ProductMatches.AsNoTracking().Where(m => m.Status == MatchStatus.Review);
        if (f.PlatformId is not null) q = q.Where(m => m.MarketplaceListing.PlatformId == f.PlatformId);
        if (f.Group is not null) q = q.Where(m => m.SupplierProduct.Category!.Group == f.Group);
        q = q.Where(m => m.LlmConfidence >= (decimal)f.MinConfidence && m.LlmConfidence <= (decimal)f.MaxConfidence);

        var total = await q.CountAsync(ct);
        var rows = await q
            .OrderByDescending(m => db.Opportunities.Where(o => o.ProductMatchId == m.Id).Select(o => o.OpportunityScore).FirstOrDefault())
            .ThenByDescending(m => m.LlmConfidence)
            .Skip(f.Page * f.Size).Take(f.Size)
            .Select(m => new ReviewItem(m.Id, (double)m.SimilarityScore, (double?)m.LlmConfidence, m.LlmRationale,
                new ReviewSide(m.SupplierProduct.TitleRaw, m.SupplierProduct.ImageUrl, m.SupplierProduct.Url, m.SupplierProduct.Attributes,
                    db.Opportunities.Where(o => o.ProductMatchId == m.Id).Select(o => o.CostUnitBrl).FirstOrDefault(),
                    m.SupplierProduct.Platform.Code, null),
                new ReviewSide(m.MarketplaceListing.TitleRaw, m.MarketplaceListing.ImageUrl, m.MarketplaceListing.Url, m.MarketplaceListing.Attributes,
                    m.MarketplaceListing.CurrentPriceBrl, m.MarketplaceListing.Platform.Code, m.MarketplaceListing.SoldCount),
                db.Opportunities.Where(o => o.ProductMatchId == m.Id).Select(o => (decimal?)o.LandedCostBrl).FirstOrDefault(),
                db.Opportunities.Where(o => o.ProductMatchId == m.Id).Select(o => (decimal?)o.MarginPct).FirstOrDefault(),
                m.CreatedAt))
            .ToListAsync(ct);
        return new(rows, total);
    }

    public Task ConfirmAsync(long matchId, Guid userId, CancellationToken ct) => DecideAsync(matchId, userId, true, ct);
    public Task RejectAsync(long matchId, Guid userId, CancellationToken ct) => DecideAsync(matchId, userId, false, ct);

    private async Task DecideAsync(long matchId, Guid userId, bool confirm, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var m = await db.ProductMatches.FirstOrDefaultAsync(x => x.Id == matchId, ct)
            ?? throw new DomainException("Match não encontrado.");
        if (m.Status is MatchStatus.Confirmed or MatchStatus.Rejected && m.ReviewedBy is not null)
            throw new DomainException("Este match já foi revisado por outro usuário.");   // concorrência entre revisores

        m.Status = confirm ? MatchStatus.Confirmed : MatchStatus.Rejected;
        m.Method = "manual";
        m.ReviewedBy = userId;
        m.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        await labels.RecordAsync(new(matchId, confirm, "human", userId), ct);

        if (confirm) await bus.Publish(new OpportunityRecalcRequested(matchId, "human_confirm"), ct);
        else await db.Opportunities.Where(o => o.ProductMatchId == matchId)
                 .ExecuteUpdateAsync(s => s.SetProperty(o => o.OpportunityScore, 0m), ct);   // some do ranking
    }

    public async Task<int> CountPendingAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ProductMatches.CountAsync(m => m.Status == MatchStatus.Review, ct);
    }
}
```

Registro: `builder.Services.AddScoped<MatchReviewService>(); builder.Services.AddScoped<IMatchLabelSink, DbMatchLabelSink>();`

### 4. Componente lado a lado — `Components/Shared/MatchSideBySide.razor`

```razor
<MudGrid Spacing="2">
    <MudItem xs="12" md="6"><SideCard Side="Item.Supplier" Label="Fornecedor" Landed="Item.LandedCostBrl" /></MudItem>
    <MudItem xs="12" md="6"><SideCard Side="Item.Listing" Label="Marketplace" Margin="Item.MarginPct" /></MudItem>
    <MudItem xs="12">
        <MudExpansionPanels Dense="true">
            <MudExpansionPanel Text="@($"LLM · confiança {Item.Confidence:P0} · cosseno {Item.Similarity:F2}")" Expanded="true">
                <MudText Typo="Typo.body2">@Item.Rationale</MudText>
                @if (Item.Differences.Length > 0)
                {
                    <MudList T="string" Dense="true">
                        @foreach (var d in Item.Differences) { <MudListItem Icon="@Icons.Material.Filled.Difference">@d</MudListItem> }
                    </MudList>
                }
            </MudExpansionPanel>
            <MudExpansionPanel Text="Atributos extraídos">
                <AttributeDiffTable A="Item.Supplier.AttributesJson" B="Item.Listing.AttributesJson" />
            </MudExpansionPanel>
        </MudExpansionPanels>
    </MudItem>
</MudGrid>

@code { [Parameter, EditorRequired] public ReviewItem Item { get; set; } = default!; }
```

`SideCard`: `MudCard` com `MudImage` (`ObjectFit.Contain`, altura 260px, fallback `Icons.Material.Filled.ImageNotSupported`), título (`MudText Typo.subtitle1`, `Style="word-break:break-word"`), `MudChip` com plataforma, preço (`R$ {0:N2}`), vendidos, `MudLink` "Abrir anúncio" (`Target="_blank"`). `AttributeDiffTable`: `MudSimpleTable` com uma linha por chave, destacando em `Color.Success` as iguais e `Color.Warning` as divergentes.

### 5. Página — `Components/Pages/MatchReview.razor`

```razor
@page "/revisao-matches"
@rendermode InteractiveServer
@attribute [Authorize]
@inject MatchReviewService Review
@inject ISnackbar Snackbar
@inject AuthenticationStateProvider Auth
@implements IAsyncDisposable

<PageTitle>Revisão de Matches</PageTitle>

<MudStack Row="true" AlignItems="AlignItems.Center" Class="mb-2">
    <MudText Typo="Typo.h5">Revisão de Matches</MudText>
    <MudBadge Content="_total" Color="Color.Warning" Overlap="true"><MudIcon Icon="@Icons.Material.Filled.Rule" /></MudBadge>
    <MudSpacer />
    <MudSelect T="short?" @bind-Value="_filter.PlatformId" Label="Plataforma" Dense="true" Clearable="true" Style="max-width:180px">
        <MudSelectItem T="short?" Value="@((short)3)">Mercado Livre</MudSelectItem>
        <MudSelectItem T="short?" Value="@((short)4)">Shopee</MudSelectItem>
    </MudSelect>
    <MudSelect T="string" @bind-Value="_filter.Group" Label="Grupo" Dense="true" Clearable="true" Style="max-width:200px">
        <MudSelectItem Value="@("mobile_acc")">Acessórios Mobile</MudSelectItem>
        <MudSelectItem Value="@("hot_electronics")">Eletrônicos em Alta</MudSelectItem>
    </MudSelect>
    <MudButton Variant="Variant.Outlined" OnClick="ReloadAsync" Disabled="_busy">Aplicar</MudButton>
</MudStack>

<div @ref="_root" tabindex="0" @onkeydown="OnKeyDown" style="outline:none">
@if (_current is null)
{
    <MudAlert Severity="Severity.Success">Nenhum match pendente. Bom trabalho.</MudAlert>
}
else
{
    <MudPaper Class="pa-4" Elevation="1">
        <MatchSideBySide Item="_current" />
        <MudStack Row="true" Justify="Justify.Center" Class="mt-4" Spacing="3">
            <MudButton Color="Color.Error" Variant="Variant.Filled" StartIcon="@Icons.Material.Filled.Close"
                       OnClick="() => DecideAsync(false)" Disabled="_busy">Rejeitar (R / ←)</MudButton>
            <MudButton Color="Color.Default" Variant="Variant.Text" OnClick="SkipAsync" Disabled="_busy">Pular (S)</MudButton>
            <MudButton Color="Color.Success" Variant="Variant.Filled" StartIcon="@Icons.Material.Filled.Check"
                       OnClick="() => DecideAsync(true)" Disabled="_busy">Confirmar (C / →)</MudButton>
        </MudStack>
        <MudText Typo="Typo.caption" Align="Align.Center" Class="mt-2">@(_queue.Count) na fila carregada · @_total pendentes no total</MudText>
    </MudPaper>
}
</div>
@if (_busy) { <MudOverlay Visible="true" DarkBackground="false" Absolute="true"><MudProgressCircular Indeterminate="true" /></MudOverlay> }

@code {
    private ElementReference _root;
    private ReviewFilter _filter = new();
    private readonly Queue<ReviewItem> _queue = new();
    private ReviewItem? _current;
    private int _total;
    private bool _busy;
    private Guid _userId;
    private CancellationTokenSource _cts = new();

    protected override async Task OnInitializedAsync()
    {
        var user = (await Auth.GetAuthenticationStateAsync()).User;
        _userId = Guid.Parse(user.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        await ReloadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool first) { if (first) await _root.FocusAsync(); }

    private async Task ReloadAsync()
    {
        _busy = true;
        try
        {
            var page = await Review.GetPendingAsync(_filter with { Page = 0, Size = 20 }, _cts.Token);
            _queue.Clear(); foreach (var i in page.Items) _queue.Enqueue(i);
            _total = page.Total;
            _current = _queue.Count > 0 ? _queue.Dequeue() : null;
        }
        finally { _busy = false; }
    }

    private async Task DecideAsync(bool confirm)
    {
        if (_current is null || _busy) return;
        _busy = true;
        var id = _current.MatchId;
        try
        {
            if (confirm) await Review.ConfirmAsync(id, _userId, _cts.Token); else await Review.RejectAsync(id, _userId, _cts.Token);
            Snackbar.Add(confirm ? "Match confirmado" : "Match rejeitado", confirm ? Severity.Success : Severity.Info);
            _total--;
            await NextAsync();
        }
        catch (DomainException ex) { Snackbar.Add(ex.Message, Severity.Warning); await NextAsync(); }
        catch (Exception) { Snackbar.Add("Erro ao gravar decisão. Tente novamente.", Severity.Error); }
        finally { _busy = false; await _root.FocusAsync(); }
    }

    private async Task SkipAsync() { if (_current is not null) _queue.Enqueue(_current); await NextAsync(); }

    private async Task NextAsync()
    {
        if (_queue.Count == 0) { await ReloadAsync(); return; }
        _current = _queue.Dequeue();
    }

    private Task OnKeyDown(KeyboardEventArgs e) => e.Key switch
    {
        "c" or "C" or "ArrowRight" => DecideAsync(true),
        "r" or "R" or "ArrowLeft"  => DecideAsync(false),
        "s" or "S"                 => SkipAsync(),
        _ => Task.CompletedTask
    };

    public async ValueTask DisposeAsync() { _cts.Cancel(); _cts.Dispose(); await Task.CompletedTask; }
}
```

`NavMenu.razor`: item "Revisão de Matches" com `MudBadge` do `CountPendingAsync` (atualizado a cada 60 s por `PeriodicTimer`).

## Critérios de aceite

- **Given** 3 matches `review` **When** o revisor abre `/revisao-matches` **Then** vê o de maior `opportunity_score` primeiro, com imagem, título, preço e rationale dos dois lados, e o badge mostra 3.
- **Given** match em tela **When** pressiona `C` **Then** `product_match.status = confirmed`, `reviewed_by = userId`, `method = manual`; 1 linha em `match_label (label=true, source=human, token_jaccard, price_ratio preenchidos)`; 1 `OpportunityRecalcRequested` publicado; snackbar verde; próximo item em < 300 ms sem ir ao banco (fila local).
- **Given** pressiona `R` **Then** `status = rejected`, `match_label.label = false`, `opportunity.opportunity_score = 0`, nenhum recalc publicado.
- **Given** dois revisores com o mesmo item **When** o segundo decide **Then** recebe snackbar "já foi revisado" e avança, sem sobrescrever.
- **Given** fila local esvaziada **Then** recarrega automaticamente; sem pendências exibe `MudAlert` de sucesso.
- **Given** botão clicado **Then** fica `Disabled` até o `await` terminar (sem duplo envio).
- Página usa apenas `MatchReviewService` (sem `AppDbContext` injetado).

## Testes

- `tests/ChinaMarket.UnitTests/Web/MatchReviewServiceTests.cs` — `[Trait("Category","Web")]`, Testcontainers Postgres (pgvector) + `InMemoryTestHarness`: pendentes ordenados, confirm/reject gravam status + label + evento, concorrência lança `DomainException`, filtros por plataforma/grupo.
- `DbMatchLabelSinkTests` — calcula `token_jaccard` (ex.: títulos dos drones E88 → ≈ 0.4) e `price_ratio`.
- `tests/ChinaMarket.UnitTests/Web/MatchReviewPageTests.cs` (bUnit) — serviço substituído por fake: renderiza os dois lados; tecla `C` chama `ConfirmAsync` com o id certo; `Disabled` durante `await` (TaskCompletionSource).

## Definition of Done

- [ ] Migration `AddMatchLabel` aplicada; `DbSet<MatchLabel>` no `AppDbContext`.
- [ ] `dotnet build src/ChinaMarket.Web` limpo; `dotnet test --filter Category=Web` verde.
- [ ] Smoke: `dotnet run` → login → `/revisao-matches` abre sem exceção no console; atalhos funcionam no Chrome e Firefox.
- [ ] `MatchReviewService` e `IMatchLabelSink` registrados em `Program.cs`.
- [ ] Item de menu com badge de pendências.
- [ ] Acessibilidade mínima: botões com texto, foco visível no contêiner de atalhos, imagens com `Alt`.

## Riscos e observações

- **Imagens externas** (CDN do AliExpress/ML) podem bloquear hotlink: exibir fallback e, na Fase 6, servir cópia do Object Storage (§1 BLOB).
- **Captura de teclado** exige foco no `div`; após cada ação o código refoca. Evitar atalhos de letra única quando um `MudSelect` estiver aberto (checar `e.Key` só quando o `div` é o alvo — bUnit testa o caso feliz; validar manualmente).
- **Viés de rotulagem**: revisores tendem a confirmar quando a confiança mostrada é alta. Mitigação opcional: ocultar a confiança até a decisão (toggle "modo cego") — backlog.
- **Volume**: se a fila passar de ~200 itens/dia, priorizar por `opportunity_score` já garante que o tempo humano vá para os matches com maior valor.
