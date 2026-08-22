# 04-08 — Testes de UI (bUnit), serviços (Testcontainers), acessibilidade e performance

| Campo | Valor |
|---|---|
| Fase | 04 — Dashboard |
| Agente | qa-reviewer |
| Depende de | 04-01 a 04-07 (todas as telas e serviços da fase) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Fechar a Fase 4 com uma malha de testes executável em CI: harness bUnit para componentes compartilhados, diálogos e páginas (com serviços substituídos), testes de integração dos serviços de aplicação contra Postgres real (Testcontainers, imagem TimescaleDB + pgvector) e Redis, teste de acessibilidade básico (axe via Playwright), e um checklist de performance verificável (sem N+1, `AsNoTracking`, paginação server-side, cancelamento). Este spec é o Definition of Done consolidado da fase; o `qa-reviewer` o usa como roteiro de aprovação.

## Contexto (trechos da arquitetura relevantes)

- §1.2: testes em `tests/ChinaMarket.UnitTests` (unitários) — este spec adiciona `tests/ChinaMarket.WebTests` (bUnit + Testcontainers) para não misturar dependências de Docker com testes puros.
- §1.3 regras: "`AsNoTracking` em toda leitura; um `DbContext` por método de serviço; nunca guardar entidades em campos do componente; componentes recebem DTOs/records".
- §6.1: componentes de grid chamam serviços, nunca o `DbContext`; diálogos retornam `DialogResult`; botões desabilitados durante `_busy`.
- §7 CI/CD: GitHub Actions roda build e testes — os testes Testcontainers precisam de Docker no runner (ubuntu-latest já tem).
- Agente `qa-reviewer`: checklist de aderência (sem API, sem Repository, sem `AppDbContext` em `.razor`, só MudBlazor) e riscos (DbContext longo, N+1, `CancellationToken`).

## Escopo

**Dentro**
- Projeto `tests/ChinaMarket.WebTests` com bUnit, xUnit, FluentAssertions, NSubstitute, Testcontainers (PostgreSql, Redis), Microsoft.Playwright + Deque.AxeCore.Playwright.
- Fixtures: `PostgresFixture` (migrations + seed mínimo), `RedisFixture`, `MudTestContext` (registra MudBlazor services, JSInterop em modo loose).
- Testes listados nos specs 04-01..04-07 (este spec consolida a lista e fornece os exemplos-base).
- `QueryCountInterceptor` para afirmar número de comandos SQL por operação.
- Teste de acessibilidade axe nas 6 rotas principais.
- Checklist de performance e script de verificação estática (`grep`) usado pelo `qa-reviewer`.

**Fora**
- Testes E2E completos de fluxo de compra (Fase 5).
- Testes visuais/screenshot diff.
- Carga/stress (Fase 6).

## Tarefas

### 1. Projeto e pacotes — `tests/ChinaMarket.WebTests/ChinaMarket.WebTests.csproj`

```xml
<Project Sdk="Microsoft.NET.Sdk.Razor">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><IsPackable>false</IsPackable></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="bunit" Version="1.3*" />
    <PackageReference Include="xunit" Version="2.9.*" /><PackageReference Include="xunit.runner.visualstudio" Version="2.8.*" />
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.*" />
    <PackageReference Include="FluentAssertions" Version="6.*" /><PackageReference Include="NSubstitute" Version="5.*" />
    <PackageReference Include="Testcontainers.PostgreSql" Version="3.*" /><PackageReference Include="Testcontainers.Redis" Version="3.*" />
    <PackageReference Include="Microsoft.Playwright" Version="1.4*" /><PackageReference Include="Deque.AxeCore.Playwright" Version="4.*" />
  </ItemGroup>
  <ItemGroup><ProjectReference Include="../../src/ChinaMarket.Web/ChinaMarket.Web.csproj" /></ItemGroup>
</Project>
```

Todos os testes recebem `[Trait("Category","Web")]` (unitários/bUnit) ou `[Trait("Category","WebIntegration")]` (Testcontainers/Playwright) para o filtro do agente (`dotnet test --filter Category=Web`).

### 2. Harness bUnit — `Infrastructure/MudTestContext.cs`

```csharp
public abstract class MudTestContext : TestContext
{
    protected MudTestContext()
    {
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;                 // MudBlazor e ApexCharts chamam JS em OnAfterRender
        JSInterop.SetupVoid("mudPopover.initialize", _ => true);
        JSInterop.SetupVoid("mudKeyInterceptor.connect", _ => true);
        Services.AddSingleton<OrderProgressBroadcaster>();
        Services.AddSingleton<ProgressBroadcaster<ScrapeRunUpdated>>();
        Services.AddOptions<PurchaseOptions>().Configure(o => { o.PublishEnabled = false; o.WorkerEnabled = false; });
        Services.AddAuthorizationCore();
        this.AddTestAuthorization().SetAuthorized("tester").SetClaims(new Claim(ClaimTypes.NameIdentifier, TestUser.Id.ToString()));
        // Providers obrigatórios para diálogos/snackbar funcionarem dentro do render tree
        RenderTree.Add<MudPopoverProvider>(); RenderTree.Add<MudDialogProvider>(); RenderTree.Add<MudSnackbarProvider>();
    }
}
public static class TestUser { public static readonly Guid Id = Guid.Parse("11111111-1111-1111-1111-111111111111"); }
```

Serviços de aplicação são classes `sealed` sem interface. Para substituí-los em bUnit há duas opções aceitas: (a) marcar os métodos consultados pelas páginas como `virtual` e remover `sealed` (preferida — zero abstração extra em produção); (b) registrar o serviço real apontando para o Postgres do Testcontainers. Os exemplos abaixo usam (a) com NSubstitute `Substitute.ForPartsOf<T>()` — quando o construtor exige `IDbContextFactory`, passe um substituto que nunca é chamado.

### 3. Exemplos-base bUnit

```csharp
// Shared/MoneyTextTests.cs
public sealed class MoneyTextTests : MudTestContext
{
    [Theory, Trait("Category", "Web")]
    [InlineData(1234.5, "BRL", 2, "R$ 1.234,50")]
    [InlineData(0.1234, "USD", 4, "US$ 0,1234")]
    [InlineData(10, "CNY", 2, "¥ 10,00")]
    public void Formats_PtBr(double value, string currency, int decimals, string expected)
    {
        var cut = RenderComponent<MoneyText>(p => p.Add(x => x.Value, (decimal)value).Add(x => x.Currency, currency).Add(x => x.Decimals, decimals));
        cut.Find("span").TextContent.Should().Be(expected);
    }

    [Fact, Trait("Category", "Web")]
    public void Null_ShowsDash() => RenderComponent<MoneyText>(p => p.Add(x => x.Value, (decimal?)null)).Find("span").TextContent.Should().Be("—");
}

// Shared/MarginChipTests.cs
public sealed class MarginChipTests : MudTestContext
{
    [Theory, Trait("Category", "Web")]
    [InlineData(62, "mud-chip-color-success")] [InlineData(30, "mud-chip-color-warning")] [InlineData(10, "mud-chip-color-error")] [InlineData(-5, "mud-chip-color-dark")]
    public void Color_FollowsMarginRules(decimal pct, string css)
        => RenderComponent<MarginChip>(p => p.Add(x => x.MarginPct, pct)).Find(".mud-chip").ClassList.Should().Contain(css);
}

// Dialogs/BuyConfirmDialogTests.cs
public sealed class BuyConfirmDialogTests : MudTestContext
{
    [Fact, Trait("Category", "Web")]
    public async Task Confirm_ReturnsOk_And_ShowsTotal()
    {
        var provider = RenderComponent<MudDialogProvider>();
        var svc = Services.GetRequiredService<IDialogService>();
        var preview = new BuyPreview(1, "Fone TWS", "USD", 3.2m, 5.10m, 125m, 249.9m, 10, "ALIEXPRESS");
        var reference = await svc.ShowAsync<BuyConfirmDialog>("t", new DialogParameters<BuyConfirmDialog> { { d => d.Preview, preview }, { d => d.Qty, 10 } });
        provider.Markup.Should().Contain("R$ 1.250,00");
        provider.FindAll("button").Last(b => b.TextContent.Contains("Confirmar")).Click();
        var result = await reference.Result;
        result!.Canceled.Should().BeFalse();
    }
}

// Pages/OrderDetailPageTests.cs — evento vindo de outra thread
public sealed class OrderDetailPageTests : MudTestContext
{
    [Fact, Trait("Category", "Web")]
    public async Task Timeline_Updates_When_Broadcaster_Publishes_From_Background_Thread()
    {
        var id = Guid.NewGuid();
        var orders = Substitute.ForPartsOf<OrderService>(Substitute.For<IDbContextFactory<AppDbContext>>(), Substitute.For<IPublishEndpoint>(), null!, null!,
            Services.GetRequiredService<OrderProgressBroadcaster>(), Services.GetRequiredService<IOptions<PurchaseOptions>>());
        orders.Configure().GetDetailAsync(id, Arg.Any<CancellationToken>()).Returns(new OrderDetailDto(id, "Queued", "ALIEXPRESS", "Fone", "http://x", null, 1, 1, 10, 1250m, 5.1m, "USD", "a@b", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        orders.Configure().GetTimelineAsync(id, Arg.Any<CancellationToken>()).Returns(new List<OrderEventDto>());
        Services.AddSingleton(orders);

        var cut = RenderComponent<OrderDetail>(p => p.Add(x => x.Id, id));
        var broadcaster = Services.GetRequiredService<OrderProgressBroadcaster>();

        await Task.Run(() => broadcaster.PublishAsync(new OrderStepChanged(id, "LoggedIn", "ok", "Sessão ok", null, DateTimeOffset.UtcNow, "Running")));

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("LoggedIn");
            cut.Markup.Should().Contain("Executando");
        }, TimeSpan.FromSeconds(2));

        await cut.Instance.DisposeAsync();
        // handler removido: nova publicação não deve lançar nem alterar nada
        await broadcaster.PublishAsync(new OrderStepChanged(id, "X", "ok", null, null, DateTimeOffset.UtcNow, null));
    }

    [Fact, Trait("Category", "Web")]
    public void Actions_Disabled_When_WorkerDisabled()
    {
        // ...mesmo arranjo; afirmar que os 3 MudButton de ação têm atributo disabled
    }
}
```

### 4. Testcontainers — `Infrastructure/PostgresFixture.cs`

```csharp
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder().WithImage("timescale/timescaledb-ha:pg17")  // inclui pgvector
        .WithDatabase("chinamarket_test").WithUsername("test").WithPassword("test").Build();
    public IDbContextFactory<AppDbContext> Factory { get; private set; } = default!;
    public QueryCountInterceptor Queries { get; } = new();

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(_pg.GetConnectionString(), n => n.UseVector()).UseSnakeCaseNamingConvention().AddInterceptors(Queries));
        Factory = services.BuildServiceProvider().GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await Factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await TestSeed.ApplyAsync(db);            // 4 plataformas, 2 categorias, 3 sellers, 60 produtos, 60 listings, 60 matches, 50 opportunities, 5 pedidos, 3 jobs, 6 runs, 5 proxies
    }
    public Task DisposeAsync() => _pg.DisposeAsync().AsTask();
}

[CollectionDefinition("postgres")] public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;

public sealed class QueryCountInterceptor : DbCommandInterceptor
{
    private int _count; public int Count => _count; public void Reset() => _count = 0;
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r) { Interlocked.Increment(ref _count); return r; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default) { Interlocked.Increment(ref _count); return ValueTask.FromResult(r); }
}
```

```csharp
// Services/OpportunityServiceTests.cs
[Collection("postgres")]
public sealed class OpportunityServiceTests(PostgresFixture fx)
{
    private OpportunityService Sut => new(fx.Factory, new FakeFx(5.10m));

    [Fact, Trait("Category", "WebIntegration")]
    public async Task Search_Uses_Exactly_Two_Queries_And_Stable_Paging()
    {
        fx.Queries.Reset();
        var p1 = await Sut.SearchAsync(new OpportunityFilter(Size: 20), default);
        fx.Queries.Count.Should().Be(2, "COUNT + SELECT paginado, sem N+1");
        var p2 = await Sut.SearchAsync(new OpportunityFilter(Page: 1, Size: 20), default);
        p1.Items.Select(i => i.Id).Should().NotIntersectWith(p2.Items.Select(i => i.Id));
        p1.Total.Should().Be(50 - TestSeed.RejectedOpportunities);
    }

    [Fact, Trait("Category", "WebIntegration")]
    public async Task Search_Filters_By_Group_And_MinMargin()
    {
        var r = await Sut.SearchAsync(new OpportunityFilter(Group: "mobile_acc", MinMarginPct: 40), default);
        r.Items.Should().OnlyContain(i => i.MarginPct >= 40);
        r.Items.Should().NotBeEmpty();
    }

    [Fact, Trait("Category", "WebIntegration")]
    public async Task Search_Is_Cancellable()
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Sut.Invoking(s => s.SearchAsync(new(), cts.Token)).Should().ThrowAsync<OperationCanceledException>();
    }
}
```

Replicar o padrão para `OrderServiceTests` (transições atômicas, idempotência), `ProductDetailServiceTests`, `PriceHistoryServiceTests` (hypertable + `time_bucket`), `ScrapeOpsServiceTests` (+ `RedisFixture`), `DashboardServiceTests` (cache: segunda chamada → `Queries.Count == 0`), `UserPreferenceServiceTests`.

### 5. Acessibilidade — `A11y/AxeSmokeTests.cs`

```csharp
[Collection("webapp")]   // WebApplicationFactory<Program> + Playwright headless; login via cookie de teste
public sealed class AxeSmokeTests(WebAppFixture app)
{
    [Theory, Trait("Category", "WebIntegration")]
    [InlineData("/")] [InlineData("/oportunidades")] [InlineData("/produtos/1")] [InlineData("/pedidos")] [InlineData("/pedidos/" + TestSeed.OrderIdString)] [InlineData("/operacoes")]
    public async Task Page_Has_No_Critical_Or_Serious_Violations(string route)
    {
        var page = await app.NewAuthenticatedPageAsync();
        await page.GotoAsync(app.BaseUrl + route, new() { WaitUntil = WaitUntilState.NetworkIdle });
        await page.WaitForSelectorAsync(".mud-main-content");
        var results = await page.RunAxe(new AxeRunOptions { RunOnly = new RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa"] } });
        var bad = results.Violations.Where(v => v.Impact is "critical" or "serious").ToList();
        bad.Should().BeEmpty(string.Join("\n", bad.Select(v => $"{v.Id}: {v.Help} ({v.Nodes.Length} nós)")));
    }
}
```

Regras que costumam falhar e como resolver: `image-alt` (sempre `Alt` em `MudImage`), `button-name` (`aria-label` em `MudIconButton`), `color-contrast` (não usar `mud-text-secondary` sobre fundo colorido), `label` (`Label` em todos os inputs), `region` (conteúdo dentro de `MudMainContent`).

Também: teste bUnit de navegação por teclado em `StatTile` (`role="button"`, `tabindex=0`) e em `MatchesTable` (botões alcançáveis por Tab — verificação estática de que não há `tabindex=-1`).

### 6. Checklist de performance (verificado pelo `qa-reviewer`)

| Item | Como verificar | Critério |
|---|---|---|
| Sem N+1 em grids | `QueryCountInterceptor` nos testes de `SearchAsync` (oportunidades, pedidos) e `GetJobsAsync` | COUNT + 1 SELECT; `GetJobsAsync` = 1 |
| `AsNoTracking` em toda leitura | `grep -rn "\.AsNoTracking()" src/ChinaMarket.Web/Services \| wc -l` vs `grep -rn "await db\.\w*\.\(Where\|OrderBy\|Select\|CountAsync\|AnyAsync\)" src/ChinaMarket.Web/Services` | toda query de leitura tem `AsNoTracking` ou é `ExecuteUpdate`/escrita |
| Nenhum `Include` em listas | `grep -rn "\.Include(" src/ChinaMarket.Web/Services` | 0 ocorrências em métodos `Search*`/`Get*List*` (projeção `Select` apenas) |
| `DbContext` nunca em componente | `grep -rln "AppDbContext" src/ChinaMarket.Web/Components` | 0 arquivos |
| Um contexto por método | `grep -c "CreateDbContextAsync" Services/*.cs` ≈ nº de métodos públicos que leem/escrevem | sem campo `_db` em serviços |
| Paginação server-side | todos os `MudDataGrid` usam `ServerData`; `MudTable` só para listas ≤ 100 itens já em memória | revisão de código |
| Virtualização | listas longas em memória (`MudTable` de proxies com > 200) usam `Virtualize="true"` | revisão |
| Cancelamento | `LoadAsync` dos grids cancela o CTS anterior; serviços propagam `ct` até `ToListAsync` | teste `Search_Is_Cancellable` |
| Eventos externos | todo handler de `ProgressBroadcaster`/timer usa `InvokeAsync`; `DisposeAsync` remove handler | `grep -n "StepChanged +=\|Changed +=" Components` tem par `-=` no mesmo arquivo |
| Cache da Home | `DashboardServiceTests.Cache_Avoids_Second_Query` | `Queries.Count == 0` na segunda chamada |
| Payload do circuito | `MudDataGrid` com 100 linhas × 12 colunas renderiza diff < 300 KB (medir com `Blazor` dev tools) | anotado no PR |
| Índices | migrations contêm `opportunity(opportunity_score desc, id desc)`, `opportunity(margin_pct desc)`, `opportunity(computed_at desc)`, `purchase_order(status, created_at desc)`, `purchase_event(purchase_order_id, occurred_at desc)`, `scrape_run(scrape_job_id, finished_at desc)` | `dotnet ef migrations script` contém os `CREATE INDEX` |

Script de aderência (`tests/scripts/check-web-architecture.sh`, chamado no CI):

```bash
set -e
! grep -rln "AppDbContext" src/ChinaMarket.Web/Components || { echo "DbContext em componente"; exit 1; }
! grep -rn "class .*Repository\|IMediator\|MapGet(\|MapPost(\|\[ApiController\]" src/ChinaMarket.Web --include=*.cs || { echo "padrão proibido"; exit 1; }
! grep -rn "class=\"btn \|bootstrap" src/ChinaMarket.Web/Components || { echo "Bootstrap proibido"; exit 1; }
for f in $(grep -rl "StepChanged +=\|Changed +=" src/ChinaMarket.Web/Components); do grep -q "\-=" "$f" || { echo "assinatura sem dispose em $f"; exit 1; }; done
grep -rn "Task.Run(" src/ChinaMarket.Web/Components && { echo "Task.Run em componente"; exit 1; } || true
echo OK
```

### 7. CI — `.github/workflows/ci.yml` (acrescentar job)

```yaml
web-tests:
  runs-on: ubuntu-latest
  steps:
    - uses: actions/checkout@v4
    - uses: actions/setup-dotnet@v4
      with: { dotnet-version: "10.0.x" }
    - run: dotnet build -warnaserror
    - run: bash tests/scripts/check-web-architecture.sh
    - run: dotnet test tests/ChinaMarket.WebTests --filter "Category=Web" --logger trx
    - run: pwsh tests/ChinaMarket.WebTests/bin/Debug/net10.0/playwright.ps1 install chromium --with-deps
    - run: dotnet test tests/ChinaMarket.WebTests --filter "Category=WebIntegration" --logger trx
```

## Critérios de aceite (Given/When/Then)

- **Given** o repositório na Fase 4 concluída, **When** `dotnet test tests/ChinaMarket.WebTests`, **Then** ≥ 60 testes passam (≥ 25 bUnit, ≥ 25 Testcontainers, 6 axe) em < 5 min no runner.
- **Given** um PR introduz `Include` em `SearchAsync`, **Then** `Search_Uses_Exactly_Two_Queries` continua passando apenas se não houver N+1; se gerar queries extras, falha com mensagem clara.
- **Given** um componente assina `StepChanged +=` sem `-=`, **Then** `check-web-architecture.sh` falha no CI.
- **Given** `MudImage` sem `Alt` em qualquer página coberta, **Then** `AxeSmokeTests` falha com `image-alt`.
- **Given** evento publicado de thread de background, **Then** `OrderDetailPageTests` prova a atualização sem `InvalidOperationException`.
- **Given** a segunda chamada ao `DashboardService` em < 60 s, **Then** o interceptor conta 0 comandos.

## Testes

Este spec é a própria suíte. Inventário mínimo por spec de origem:

| Spec | bUnit | Integração |
|---|---|---|
| 04-01 | MoneyText, MarginChip, ConfidenceBadge, PlatformIcon, PageHeader, MainLayout toggle | UserPreferenceService |
| 04-02 | BuyConfirmDialog, OpportunitiesPage (render + Comprar abre diálogo) | OpportunityService (filtros, sort, paging, cancel), OrderService.Create (MOQ, idempotência) |
| 04-03 | MatchesTable, ProductDetailPage (404, tabs) | ProductDetailService, PriceHistoryService (time_bucket) |
| 04-04 | OrderStatusChip (11 estados), OrdersPage | OrderService.Search, CountAwaiting |
| 04-05 | OrderDetailPage (thread externa, disabled), CaptchaDialog, ScreenshotDialog | Transições atômicas, RedisProgressListener |
| 04-06 | WorkerHealthTile, OperationsPage (evento insere/atualiza) | ScrapeOpsService (+Redis), RunJobNow com IBackgroundJobClient fake |
| 04-07 | StatTile, HomePage | DashboardService (agregados, cache, zeros na série) |

## Definition of Done

- [ ] Projeto `tests/ChinaMarket.WebTests` criado, referenciado na solução, com traits `Web`/`WebIntegration`.
- [ ] `MudTestContext`, `PostgresFixture` (Timescale+pgvector), `RedisFixture`, `WebAppFixture`, `QueryCountInterceptor`, `TestSeed`.
- [ ] Todos os testes do inventário existem e passam localmente e no CI.
- [ ] `AxeSmokeTests` verde nas 6 rotas; violações corrigidas nos componentes (não suprimidas).
- [ ] `check-web-architecture.sh` no CI e verde.
- [ ] Checklist de performance preenchido no PR de fechamento da fase, com contagem de queries anexada.
- [ ] Serviços consultados por páginas têm métodos `virtual` (ou documentada a alternativa escolhida).
- [ ] Relatório do `qa-reviewer` com veredito `APROVADO` para 04-01..04-07.

## Riscos e observações

- **Ciclo de vida do circuito em bUnit**: o `TestContext` simula o renderer; `InvokeAsync` funciona, mas `DisposeAsync` precisa ser chamado explicitamente (`cut.Instance.DisposeAsync()` ou `DisposeComponents()`) para testar a remoção de handlers — sem isso o singleton de teste retém o componente e mascara vazamentos.
- **DbContext longo em testes**: fixtures compartilham a `IDbContextFactory`, nunca um `DbContext`; testes que escrevem devem usar dados próprios (IDs novos) para não quebrar o seed compartilhado pela coleção — ou rodar em transação revertida.
- **`StateHasChanged` fora do sync context**: o teste `Timeline_Updates_..._Background_Thread` é a guarda; se alguém remover o `InvokeAsync`, bUnit lança `InvalidOperationException` e o teste falha.
- **Flakiness de Testcontainers no CI**: primeira execução baixa ~1 GB de imagem; usar cache de camadas do Docker ou `--pull=missing`; timeout do job ≥ 15 min.
- **MudBlazor + JSInterop em bUnit**: componentes como `MudSelect`/`MudDataGrid` chamam JS em `OnAfterRender`; `JSRuntimeMode.Loose` evita falhas, mas não valida comportamento JS — aceitável, a lógica está em C#.
- **Axe e MudBlazor**: alguns avisos (`aria-allowed-attr` em popovers) são da biblioteca; se confirmados como falso positivo, adicionar à lista de regras desabilitadas com justificativa no teste, nunca silenciar globalmente.
