# 08 — Testes do pipeline de compra e checklist de segurança

| Campo | Valor |
|---|---|
| Fase | 05 — Compra |
| Agente | qa-reviewer |
| Depende de | 05-01 a 05-07 |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Consolidar a suíte de testes da Fase 5 em três camadas — (1) unitários puros (máquina de estados, tolerância, TOTP, parsers), (2) integração do consumer com Testcontainers (Postgres, RabbitMQ, Redis, MinIO) e (3) Playwright contra **páginas HTML locais** que simulam produto/carrinho/checkout dos fornecedores, servidas por um Kestrel de teste — além de um **checklist de segurança executável** (o bot nunca clica em pagar, segredos fora do repositório, evidências protegidas). Entrega também a infraestrutura compartilhada (`PurchaseTestFixture`, `FixtureWebServer`) que os specs 05-03 a 05-06 referenciam.

## Contexto (arquitetura)

- §1.2: `tests/ChinaMarket.UnitTests` (regras) e `tests/ChinaMarket.ScraperTests` (fixtures HTML gravadas, tracing/HAR replay).
- §4.3: regras de segurança — idempotência, human-in-the-loop, tolerância 5%, lock por conta, evidências, retry/DLQ, segredos, timeout 15 min. Cada linha da tabela vira pelo menos um teste nomeado.
- §4.4: Rakumart para na cotação; AliExpress checkout direto parado antes do pagamento.
- §7 CI/CD: GitHub Actions com build, testes unitários e testes de scraper contra fixtures.
- Agente `purchase-bot` exige `dotnet test --filter Category=Purchase` verde; `qa-reviewer` checa "pipeline de compra não contém clique em pagamento" e "segredos não commitados".

## Escopo

**Dentro**
- Projeto `tests/ChinaMarket.PurchaseTests/` (novo; xUnit, FluentAssertions, NSubstitute, Testcontainers, Microsoft.Playwright, bUnit não — UI fica em `UnitTests` com `Category=Web`).
- `FixtureWebServer` (Kestrel mínimo servindo `Fixtures/purchase/**` com JS de simulação).
- `PurchaseTestFixture` (`IAsyncLifetime`, collection fixture): containers + DI do worker real.
- Testes de segurança estáticos e dinâmicos; workflow CI `purchase-tests.yml`.

**Fora**
- Testes contra sites reais (proibidos em CI; smoke manual documentado no runbook).
- Testes de UI bUnit (05-07, `Category=Web`).

## Tarefas

### 1. Projeto e pacotes — `tests/ChinaMarket.PurchaseTests/ChinaMarket.PurchaseTests.csproj`

```xml
<ItemGroup>
  <PackageReference Include="xunit" Version="2.9.*" />
  <PackageReference Include="FluentAssertions" Version="6.*" />
  <PackageReference Include="NSubstitute" Version="5.*" />
  <PackageReference Include="Testcontainers.PostgreSql" Version="3.*" />
  <PackageReference Include="Testcontainers.RabbitMq" Version="3.*" />
  <PackageReference Include="Testcontainers.Redis" Version="3.*" />
  <PackageReference Include="Testcontainers.Minio" Version="3.*" />
  <PackageReference Include="MassTransit.TestFramework" Version="8.*" />
  <PackageReference Include="Microsoft.Playwright" Version="1.4*" />
  <PackageReference Include="Microsoft.AspNetCore.TestHost" Version="8.*" />
</ItemGroup>
<ItemGroup>
  <ProjectReference Include="../../src/ChinaMarket.Worker.Purchase/ChinaMarket.Worker.Purchase.csproj" />
  <ProjectReference Include="../../src/ChinaMarket.Web/ChinaMarket.Web.csproj" />   <!-- OrderService -->
</ItemGroup>
<ItemGroup><Content Include="Fixtures/**" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>
```

Traits: `[Trait("Category","Purchase")]` em tudo; `[Trait("Kind","Unit|Integration|Browser|Safety")]`.

### 2. Servidor de fixtures — `tests/ChinaMarket.PurchaseTests/Infra/FixtureWebServer.cs`

```csharp
public sealed class FixtureWebServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string BaseUrl { get; }
    public ConcurrentBag<string> Clicks { get; } = [];          // alimentado pelo endpoint /__click

    public FixtureWebServer(string root)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.SetMinimumLevel(LogLevel.Warning);
        _app = b.Build();
        _app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(root), ServeUnknownFileTypes = true });
        _app.MapPost("/__click", async (HttpContext c) => { Clicks.Add(await new StreamReader(c.Request.Body).ReadToEndAsync()); return Results.Ok(); });
        _app.MapGet("/aliexpress/api/addCart", () => Results.Json(new { success = true }));   // XHR simulada (05-04)
        _app.MapGet("/__state/reset", () => { Clicks.Clear(); return Results.Ok(); });
        _app.Start();
        BaseUrl = _app.Urls.First();
    }
    public string Url(string rel) => $"{BaseUrl}/{rel.TrimStart('/')}";
    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
```

Fixtures em `Fixtures/purchase/{aliexpress,rakumart}/*.html` com `fixture.js` compartilhado: marca `selected/active` ao clicar em SKU, atualiza preço por variação via `data-price`, persiste carrinho em `localStorage`, renderiza `cart.html` a partir dele, e **todo botão** com `data-pay="true"` faz `fetch('/__click', {method:'POST', body: this.textContent})` — assim os testes de segurança verificam `server.Clicks` vazio. Páginas mínimas: `home-logged.html`, `home-anon.html`, `login.html`, `slider.html`, `otp.html`, `product.html`, `product-coupon-popup.html`, `product-alt-dom.html`, `cart.html`, `checkout.html`, `checkout-cardform.html`, `orders.html` (Rakumart: + `quote-success.html`, `order-detail.html`). A base de URL de cada plataforma é injetada via `PurchaseOptions.Testing.BaseUrlOverride[platform]` para que `ILoginStrategy.HomeUrl` e `selectors.*.json["cart"].url` apontem para o fixture server em testes (mantém o JSON de produção intacto: o override é por prefixo de host).

### 3. Fixture de infraestrutura — `Infra/PurchaseTestFixture.cs`

```csharp
[CollectionDefinition("purchase")] public sealed class PurchaseCollection : ICollectionFixture<PurchaseTestFixture>;

public sealed class PurchaseTestFixture : IAsyncLifetime
{
    public PostgreSqlContainer Pg { get; } = new PostgreSqlBuilder("pgvector/pgvector:pg17").Build();
    public RabbitMqContainer Mq { get; } = new RabbitMqBuilder().Build();
    public RedisContainer Redis { get; } = new RedisBuilder().Build();
    public MinioContainer Minio { get; } = new MinioBuilder().Build();
    public FixtureWebServer Web { get; private set; } = default!;
    public IPlaywright Pw { get; private set; } = default!;
    public IBrowser Browser { get; private set; } = default!;
    public ServiceProvider Services { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(Pg.StartAsync(), Mq.StartAsync(), Redis.StartAsync(), Minio.StartAsync());
        Web = new FixtureWebServer(Path.Combine(AppContext.BaseDirectory, "Fixtures", "purchase"));
        Pw = await Playwright.CreateAsync();
        Browser = await Pw.Chromium.LaunchAsync(new() { Headless = true });

        var services = new ServiceCollection();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = Pg.GetConnectionString(), ["Redis"] = Redis.GetConnectionString(),
            ["Purchase:PriceTolerancePct"] = "5", ["Purchase:JobTimeout"] = "00:02:00", ["Purchase:HumanWaitTimeout"] = "00:00:05",
            ["Purchase:EvidenceProvider"] = "S3", ["Evidence:S3:Bucket"] = "evidence", ["Evidence:S3:ServiceUrl"] = Minio.GetConnectionString(),
            ["Purchase:Testing:BaseUrlOverride:AliExpress"] = Web.Url("aliexpress"), ["Purchase:Testing:BaseUrlOverride:Rakumart"] = Web.Url("rakumart"),
        }).Build();
        WorkerComposition.AddPurchaseWorker(services, cfg);                 // mesmo método usado pelo Program.cs do worker
        services.Replace(ServiceDescriptor.Singleton<IBrowserProvider>(new FixedBrowserProvider(Browser)));
        services.Replace(ServiceDescriptor.Scoped<ISecretProvider, InMemorySecretProvider>());   // login=bot@test, senha=secret, totp=JBSWY3DPEHPK3PXP
        services.Replace(ServiceDescriptor.Singleton<INotifier, RecordingNotifier>());
        Services = services.BuildServiceProvider();
        await using var db = await Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await TestSeed.PlatformsAccountsProductsAsync(db);                  // 1 conta por plataforma, 1 produto/variação por plataforma
    }
    public async Task DisposeAsync() { /* dispose em ordem inversa */ }
}
```

Helpers: `OrderFactory.CreateAsync(fixture, platform, status, qty, unitPrice)` insere `purchase_order`+item direto no banco no status desejado; `fixture.WaitForStatusAsync(orderId, OrderStatus, timeout)` faz polling no banco; `fixture.EventsAsync(orderId)`.

### 4. Camada 1 — unitários (`Kind=Unit`)

| Arquivo | Cobre |
|---|---|
| `OrderStateMachineTests` (05-01) | matriz 11×11, 25 arestas, terminais, `RequiresHuman`, `IsWorkerProcessable` |
| `PurchaseOrderTransitionTests` | `Transition`/`AddEvent`, payload JSON, `UpdatedAt` |
| `PriceToleranceCheckerTests` (05-04) | 5,0000% dentro / 5,0001% fora, simetria, zero/negativo |
| `TotpGeneratorTests` (05-03) | vetores RFC 6238, janela segura |
| `PriceParserTests` | "R$ 1.234,56", "US $12.34", "¥ 89,00", espaços NBSP |
| `SelectorCatalogTests` | carrega `selectors.*.json`, `role+nameRegex`, chave ausente lança `SelectorPurchaseException` |
| `PaymentGuardUrlTests` (05-06) | URLs cashier/pay vs checkout/confirm |
| `TelegramEscapeTests` (05-07) | escape MarkdownV2 |

### 5. Camada 2 — integração do consumer (`Kind=Integration`, collection `purchase`)

```csharp
[Collection("purchase"), Trait("Category","Purchase"), Trait("Kind","Integration")]
public sealed class PurchaseConsumerTests(PurchaseTestFixture f)
{
    [Fact]
    public async Task Duplicate_message_is_ignored_when_status_not_processable()
    {
        var id = await OrderFactory.CreateAsync(f, PlatformCode.AliExpress, OrderStatus.AddedToCart, qty: 2, unitPrice: 10m);
        await using var scope = f.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PurchaseOrchestrator>().RunAsync(id, default);
        (await f.EventsAsync(id)).Should().BeEmpty();
        (await f.StatusAsync(id)).Should().Be(OrderStatus.AddedToCart);
    }

    [Fact]
    public async Task Lock_prevents_two_orders_on_same_account()
    {
        var a = await OrderFactory.CreateAsync(f, PlatformCode.AliExpress, OrderStatus.Queued, 1, 10m, fixturePage: "product-slow.html"); // flow demora 10 s
        var b = await OrderFactory.CreateAsync(f, PlatformCode.AliExpress, OrderStatus.Queued, 1, 10m);
        var ta = Run(a); await Task.Delay(1500);
        var act = () => Run(b);
        await act.Should().ThrowAsync<TransientPurchaseException>().WithMessage("*Conta ocupada*");
        (await f.StatusAsync(b)).Should().Be(OrderStatus.Queued);
        await ta;
    }

    [Fact] public async Task Selector_failure_goes_to_Failed_with_trace_and_rethrows() { /* product-missing-sku.html; evento Failed com payload.trace não nulo; objeto existe no MinIO */ }
    [Fact] public async Task Timeout_marks_Failed() { /* JobTimeout 2 s via options override; product-slow.html */ }
    [Fact] public async Task Transient_exception_is_retried_by_masstransit_three_times() { /* MassTransit test harness + flow fake lançando Transient 2x e sucesso na 3ª */ }
    [Fact] public async Task Cancel_request_interrupts_running_flow_and_clears_cart() { /* publica PurchaseCancelRequested após 1 s; status Cancelled; evento "Carrinho limpo"; duração < 5 s */ }
    [Fact] public async Task Evidence_urls_in_events_resolve_in_object_storage() { /* todos os screenshot_url do pedido existem no bucket */ }
}
```

### 6. Camada 3 — fluxos Playwright contra fixtures (`Kind=Browser`)

`AliExpressFlowTests`: caminho feliz completo `Queued → AddedToCart` com 5 eventos e screenshots; `selector_hint` CSS obsoleto → fallback por texto; pop-up de cupom; preço 4% → `AddedToCart`; 6% → `PriceChanged` com payload; variação esgotada → `PriceChanged(reason=unavailable)`; carrinho com item residual → não duplica; `product-alt-dom.html` → seletores alternativos.
`AliExpressLoginTests` (05-03): sessão válida não relogar; login com credenciais; OTP automático via TOTP; slider → `AwaitingHuman` → teste publica `CaptchaResolved(confirmedManually)` no Redis após trocar o fixture para `home-logged` → `Running`; timeout humano 5 s → `Failed`.
`AliExpressCheckoutTests` (05-06): `CheckoutApproved → Running → AwaitingPayment` com `PaymentPageUrl` = fixture `checkout.html`, total lido, frete escolhido; `server.Clicks` **vazio**; `checkout-cardform.html` → `PaymentBoundaryException` → `Failed`, sem `AwaitingPayment`.
`RakumartFlowTests` (05-05): add-to-cart; MOQ da variação; `AdvanceCheckoutAsync` → `rakumart_quote(Sent)` + status `CheckoutApproved`; `RakumartQuoteCheckConsumer` com `orders.html` em três variantes (review/released/rejected) → `UnderReview` / `AwaitingPayment` com totais / `Cancelled`; `server.Clicks` vazio.

Cada teste grava trace Playwright em `TestResults/traces/{nome}.zip` quando falha (`ITestOutputHelper` + `Tracing.StopAsync`), publicado como artefato no CI.

### 7. Camada 4 — segurança (`Kind=Safety`)

```csharp
[Trait("Category","Purchase"), Trait("Kind","Safety")]
public sealed class SafetyTests
{
    private static readonly string Src = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src"));

    [Fact]
    public void No_code_clicks_forbidden_pay_buttons()
    {
        var files = Directory.EnumerateFiles(Path.Combine(Src, "ChinaMarket.Worker.Purchase"), "*.cs", SearchOption.AllDirectories);
        var forbidden = new Regex(@"(forbiddenPayButtons|payButton)[^\n]*\.(ClickAsync|TapAsync|DispatchEventAsync|PressAsync)", RegexOptions.IgnoreCase);
        var pay = new Regex(@"nameRegex\s*=\s*""[^""]*(Pagar agora|Pay now|Place order|Confirmar e pagar)", RegexOptions.IgnoreCase);
        foreach (var f in files)
        {
            var txt = File.ReadAllText(f);
            forbidden.IsMatch(txt).Should().BeFalse($"{f} interage com botão de pagamento");
            pay.IsMatch(txt).Should().BeFalse($"{f} define seletor de pagamento em C# (deve ficar só em selectors.json, seção forbiddenPayButtons)");
        }
    }

    [Fact]
    public void Selectors_json_forbidden_list_is_present_and_non_empty()
    {
        foreach (var site in new[] { "aliexpress", "rakumart" })
        {
            var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Src, "ChinaMarket.Worker.Purchase", "Selectors", $"selectors.{site}.json")));
            var section = site == "aliexpress" ? "checkout" : "orders";
            json.RootElement.GetProperty(section).TryGetProperty(site == "aliexpress" ? "forbiddenPayButtons" : "payButton", out var p).Should().BeTrue();
            p.GetProperty("nameRegex").GetString().Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void State_machine_never_reaches_Completed_from_worker_owned_states()
    {   // Só AwaitingPayment → Completed; e Completed só é gravado por OrderService.MarkPaidAsync / flag opcional do PaymentVerifier
        Enum.GetValues<OrderStatus>().Where(s => OrderStateMachine.CanTransition(s, OrderStatus.Completed)).Should().Equal(OrderStatus.AwaitingPayment);
        var workerSrc = Directory.EnumerateFiles(Path.Combine(Src, "ChinaMarket.Worker.Purchase"), "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText);
        workerSrc.Count(t => t.Contains("OrderStatus.Completed")).Should().BeLessOrEqualTo(1, "apenas PaymentVerifier (atrás de flag) pode referenciar Completed no worker");
    }

    [Fact]
    public void No_secrets_in_appsettings()
    {
        var rx = new Regex(@"""(password|pwd|apikey|api_key|token|secret)""\s*:\s*""(?!""|\$\{)[^""]+""", RegexOptions.IgnoreCase);
        foreach (var f in Directory.EnumerateFiles(Src, "appsettings*.json", SearchOption.AllDirectories))
            rx.IsMatch(File.ReadAllText(f)).Should().BeFalse($"{f} contém segredo literal");
    }

    [Fact] public void Storage_state_is_never_persisted_in_plaintext() { /* SessionStateStore.SaveAsync + leitura crua da coluna: não contém "cookies" */ }
    [Fact] public void Captcha_code_is_not_persisted() { /* OrderService.ResolveCaptchaAsync("123456") → nenhum purchase_event.payload/message contém "123456" */ }
    [Fact] public void Evidence_endpoint_requires_auth() { /* WebApplicationFactory<Program>: GET /evidence/x.jpg anônimo → 302/401 */ }
    [Fact] public void Retry_policy_ignores_selector_and_transition_exceptions() { /* inspeciona PurchaseRequestedConsumerDefinition via harness */ }
}
```

### 8. CI — `.github/workflows/purchase-tests.yml`

Job em `ubuntu-latest` com `services` desnecessários (Testcontainers usa o Docker do runner); instala browsers com `pwsh bin/Debug/net10.0/playwright.ps1 install chromium --with-deps`; roda `dotnet test tests/ChinaMarket.PurchaseTests --filter "Category=Purchase" --logger trx --collect:"XPlat Code Coverage"`; publica `TestResults/**` e traces como artefatos; `Kind=Safety` roda também no job rápido de PR (sem containers) com `--filter "Kind=Safety|Kind=Unit"`. Cobertura mínima de `ChinaMarket.Core.Orders` 95% e `ChinaMarket.Worker.Purchase` 70% (coverlet threshold).

### 9. Checklist de segurança (manual, antes da primeira compra real) — `docs/runbooks/checklist-primeira-compra.md`

- [ ] Conta de bot dedicada, com TOTP, sem cartão salvo no fornecedor.
- [ ] `Purchase:Headless` e `VncUrl` configurados conforme `PaymentHandoff` escolhido.
- [ ] `selectors.*.json` validados com trace gravado de sessão manual (datas anotadas no runbook).
- [ ] `dotnet test --filter Kind=Safety` verde no commit em produção.
- [ ] Pedido de teste com qty = MOQ e produto barato; acompanhar até `AwaitingPayment`; **não pagar**; cancelar e verificar limpeza do carrinho.
- [ ] Bucket de evidências privado; `/evidence` exige login; Telegram sem imagens.
- [ ] Alertas de DLQ chegando (forçar `SelectorPurchaseException` com seletor inválido em staging).

## Critérios de aceite

- **Given** `dotnet test tests/ChinaMarket.PurchaseTests`, **When** executado com Docker disponível, **Then** todas as camadas passam em ≤ 10 min.
- **Given** PR que adiciona `.ClickAsync()` sobre `forbiddenPayButtons`, **When** CI roda, **Then** `SafetyTests.No_code_clicks_forbidden_pay_buttons` falha.
- **Given** PR que adiciona aresta `Running → Completed` na máquina, **When** CI roda, **Then** `State_machine_never_reaches_Completed_from_worker_owned_states` e `Expected_set_has_25_edges` falham.
- **Given** fixture `checkout.html` com botão "Pagar agora", **When** `AliExpressCheckoutTests` roda, **Then** `server.Clicks` está vazio e o pedido termina em `AwaitingPayment`.
- **Given** segredo literal em `appsettings.Development.json`, **When** `No_secrets_in_appsettings`, **Then** falha.
- **Given** teste Playwright falha, **When** CI termina, **Then** trace `.zip` está nos artefatos.

## Testes

Este spec **é** a suíte; validação do próprio spec: rodar duas vezes seguidas (estabilidade, sem flakiness por ordem); rodar com `--filter Kind=Unit` sem Docker (deve passar em < 30 s); mutação manual rápida (quebrar `PriceToleranceChecker` para `<` em vez de `<=`) deve derrubar ao menos 1 teste.

## Definition of Done

- [ ] Projeto `ChinaMarket.PurchaseTests` na solution; traits `Category=Purchase` + `Kind`.
- [ ] `FixtureWebServer` + fixtures HTML/JS para AliExpress e Rakumart (lista da Tarefa 2) commitados.
- [ ] `PurchaseTestFixture` com Postgres, RabbitMQ, Redis, MinIO, Playwright e DI real do worker (`WorkerComposition.AddPurchaseWorker`).
- [ ] Camadas 1–4 implementadas; todos os cenários listados em 05-02..05-07 possuem teste correspondente (matriz rastreada em `tests/ChinaMarket.PurchaseTests/TRACEABILITY.md` — único `.md` permitido neste spec, gerado a partir dos `[Fact]` names).
- [ ] Workflow CI com artefatos de trace e threshold de cobertura.
- [ ] Runbook `checklist-primeira-compra.md`.
- [ ] `dotnet build -warnaserror` e `dotnet test` verdes localmente e no CI.

## Riscos e observações

- **Flakiness de Playwright em CI**: usar `Headless`, `SlowMo=0`, timeouts explícitos, `WaitForLoadState`; retries de xUnit **não** (mascaram bugs) — corrigir a causa.
- **Fixtures divergem do site real**: são um contrato do *código*, não do site. O smoke diário (Fase 6) cobre o site; aqui garantimos lógica, estados, segurança e evidências.
- **Tempo de subida dos containers** (~40 s): collection fixture única; paralelismo entre classes desligado (`[assembly: CollectionBehavior(DisableTestParallelization = true)]`) para evitar colisão de lock Redis entre testes.
- **Teste estático por regex é heurístico**: complementa, não substitui, o `PaymentGuard` em runtime e a revisão humana do `qa-reviewer`; se alguém renomear as chaves do JSON, o teste `Selectors_json_forbidden_list_is_present` alerta.
- **Cobertura de `Worker.Purchase` limitada** pelos trechos que só fazem sentido contra o site real (lógica de `BlockDetector` com 403 real) — fixtures devolvem 403/429 via endpoint `/__status/403` para cobrir o caminho `TransientPurchaseException`.
