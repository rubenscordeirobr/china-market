# 01-07 — Estratégia de testes de scraping: fixtures HAR/HTML, tracing, testes offline, smoke gated e integração do worker

| Campo | Valor |
|---|---|
| Fase | 01 — Sourcing |
| Agente | qa-reviewer |
| Depende de | 00-01 (projeto `ChinaMarket.ScraperTests`, pacotes xunit/FluentAssertions/Testcontainers/Microsoft.Playwright), 00-02 (imagem Playwright no CI), 00-07 (workflow CI), 01-01 (`IBrowserProvider`, `SelectorRegistry`), 01-03/01-04 (parsers), 01-05 (consumer/pipeline) |
| Estimativa | 3d |
| Status | done |

## Objetivo

Padronizar como os scrapers são testados para que o CI nunca dependa de internet nem de sites de terceiros: (1) **fixtures** HTML/JSON/HAR gravadas de páginas reais, anonimizadas e versionadas em `tests/ChinaMarket.ScraperTests/Fixtures/{site}/` com um manifesto; (2) ferramenta de **gravação** (`FixtureRecorder`) usando Playwright HAR + tracing; (3) **testes offline de parser** (puro, sem browser) e **testes de browser com replay** (`RouteFromHARAsync`/`RouteAsync` servindo fixtures); (4) **smoke tests** contra os sites reais, *gated* por `SCRAPER_SMOKE=1`, com relatório de drift de seletores; (5) **teste de integração do Worker.Supplier** com Testcontainers (Postgres/Timescale + RabbitMQ + Redis) exercitando mensagem → consumer → upsert → evento. Define também as categorias de teste (`Trait`) e como o CI as executa. Os specs 02-02/02-03 seguem este padrão.

## Contexto (trechos da arquitetura relevantes)

- §1.2: `tests/ChinaMarket.ScraperTests/ # Fixtures HTML gravadas (Playwright tracing/HAR replay)`.
- §5.3: "Todos os seletores ficam em arquivos `selectors.{site}.json` versionados; teste smoke diário (Hangfire) abre 1 página por site e alerta … quando o DOM muda".
- §7: "Playwright Tracing ligado em falhas"; "CI/CD: GitHub Actions — build, testes unitários, testes de scraper contra fixtures HAR, publish de imagens".
- §9 Riscos: "Mudança de DOM nos sites → Seletores externos versionados, smoke test diário, interceptação de XHR/JSON em vez de DOM".
- Agente `playwright-scraper`: "Para cada parser, grave uma fixture HTML/JSON real em `tests/ChinaMarket.ScraperTests/Fixtures/{site}/` e teste o parser offline. Teste de fumaça (`[Trait("Category","Smoke")]`) … só roda com `SCRAPER_SMOKE=1`"; verificação obrigatória `dotnet test tests/ChinaMarket.ScraperTests --filter Category!=Smoke`.
- Agente `qa-reviewer`: valida DoD, "Testes faltantes: se o spec exige teste e não existe, escreva-o (xUnit, FluentAssertions, Testcontainers)".
- 00-07 CI: `build → test (unit + scraper fixtures) → docker build`.

## Escopo — dentro / fora

**Dentro**
- Estrutura de `Fixtures/`, `fixtures.manifest.json`, política de anonimização e tamanho.
- `tools/FixtureRecorder` (console, usa `IBrowserProvider` real) com modos `--har`, `--html`, `--json-global`, `--trace`.
- Infra de teste: `FixtureLoader`, `HarReplayFixture`, `RoutedPageFixture`, `PostgresTimescaleFixture`, `RabbitMqFixture`, `RedisFixture`, `WorkerHostFactory`, coleções xUnit.
- Categorias `Parser`, `Browser`, `Sessions`, `Data`, `Pipeline`, `Messaging`, `Integration`, `Smoke`; `xunit.runner.json`; filtros no CI.
- `SmokeTests` com `SelectorDriftReport` (saída Markdown em `test-results/`), e o job Hangfire `SelectorSmokeJob` apenas **esboçado** (implementação na fase 06).
- Teste de integração ponta a ponta do Worker.Supplier.

**Fora**
- Testes de UI (bUnit) do Catálogo (01-06). Testes de `MarginCalculator`/match (fases 02/03). Alertas Slack/Telegram do smoke (fase 06). Gravação de fixtures de ML/Shopee (02-02/02-03 reutilizam a ferramenta).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Layout e manifesto de fixtures

```
tests/ChinaMarket.ScraperTests/
├── Fixtures/
│   ├── fixtures.manifest.json
│   ├── rakumart/
│   │   ├── search_fone-tws_p1.html
│   │   ├── search_fone-tws.json                # XHR interceptado (se existir)
│   │   ├── product_with-variants.html
│   │   ├── product_price-tiers.html
│   │   ├── product_out-of-stock.html
│   │   ├── product_with-variants.nuxt.json     # window.__NUXT__ (se existir)
│   │   └── har/search_fone-tws.har             # replay completo da busca (sem binários)
│   ├── aliexpress/
│   │   ├── search_fone-tws.xhr.json
│   │   ├── search_fone-tws.embedded.json
│   │   ├── product_tws_multi-sku.embedded.json
│   │   ├── product_tws_multi-sku.html          # fallback SSR
│   │   ├── mtop_shipsfrom_brasil.json
│   │   ├── captcha_slider.html
│   │   └── har/product_tws.har
│   └── stealth-check.html
├── Infrastructure/   FixtureLoader.cs, HarReplayFixture.cs, RoutedPageFixture.cs, PostgresTimescaleFixture.cs, RabbitMqFixture.cs, RedisFixture.cs, WorkerHostFactory.cs, Collections.cs
├── Core/ Sessions/ Rakumart/ AliExpress/ Pipeline/ Smoke/ Integration/
└── xunit.runner.json
```

`fixtures.manifest.json` — toda fixture tem origem, data, versão de seletores com que foi validada e hash:
```json
{
  "rakumart/product_with-variants.html": {
    "sourceUrl": "https://www.rakumart.com.br/product/REDACTED",
    "recordedAt": "2026-08-21T14:02:00-03:00",
    "selectorsVersion": "2026-08-21.2",
    "sha256": "…",
    "notes": "3 cores × 2 tamanhos, 2 faixas de preço, peso 0,25 kg",
    "anonymized": true
  }
}
```
Regras: (a) **anonimizar**: remover cookies, tokens, `csrf`, ids de sessão, e-mails e qualquer dado pessoal de vendedor (nome de loja é público e fica); (b) **tamanho**: HTML ≤ 1,5 MB (stripar `<script>` de terceiros/analytics e base64 de imagens com `FixtureRecorder --strip`); HAR sem corpos binários (`Content = Omit` para `image/*`, `font/*`); (c) **nunca** commitar HAR com requests de login; (d) cada fixture referenciada por ≥ 1 teste (`FixturesAreUsedTests` falha se houver órfã); (e) `sha256` verificado no teste para detectar edição manual sem atualizar o manifesto.

### 2. `tools/FixtureRecorder` — gravação com HAR + tracing

Console app (`tools/FixtureRecorder/FixtureRecorder.csproj`, referencia `Scraping.Core`), roda **fora do CI**, com a mesma sessão/fingerprint do worker (01-02) para que a fixture reflita o que o bot vê:

```csharp
// dotnet run --project tools/FixtureRecorder -- --site aliexpress --url "https://pt.aliexpress.com/item/1005006.html" --name product_tws_multi-sku --har --html --json-global "_d_c_.DCData,runParams.data" --trace --strip
var ctxOptions = await sessionFactory.BuildOptionsAsync(...);                        // 01-02 (proxy/fingerprint/cookies BRL)
ctxOptions.RecordHarPath = $"Fixtures/{site}/har/{name}.har";
ctxOptions.RecordHarContent = HarContentPolicy.Embed;                                 // texto embutido; binários omitidos no pós-processo
ctxOptions.RecordHarMode = HarMode.Minimal;
await using var ctx = await browsers.NewContextAsync(BrowserLaunchProfile.Headed, ctxOptions, ct);
await ctx.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = false });
var page = await ctx.NewPageAsync();
await visit.GotoAsync(page, url, new(site, "record"), ct);
await HumanBehavior.ScrollLikeHumanAsync(page, ct);
if (html)    File.WriteAllText($"Fixtures/{site}/{name}.html", strip ? HtmlStripper.Strip(await page.ContentAsync()) : await page.ContentAsync());
foreach (var g in jsonGlobals) if (await EmbeddedJsonExtractor.TryAsync(page, [g]) is { } e) File.WriteAllText($"Fixtures/{site}/{name}.embedded.json", Anonymizer.Json(e.Json));
await ctx.Tracing.StopAsync(new() { Path = $"test-results/traces/{site}-{name}.zip" });   // trace NÃO é commitado (.gitignore **/traces/*.zip)
await ctx.CloseAsync();                                                                  // fecha → HAR é gravado
HarPostProcessor.OmitBinariesAndSecrets($"Fixtures/{site}/har/{name}.har");             // remove image/font bodies, headers Cookie/Set-Cookie/Authorization
Manifest.Upsert(site, name, url, selectorsVersion);
```
`HtmlStripper`: remove `<script>` exceto os que contêm os globais de interesse, `<style>`, `<link rel=preload>`, atributos `src="data:…"`, comentários. `Anonymizer.Json`: zera chaves `cookie|token|csrf|sessionId|email|phone|userId` recursivamente. O trace (`trace.zip`) abre com `npx playwright show-trace` para inspecionar o DOM e escolher seletores — é o artefato do "dia 1" de 01-03/01-04.

### 3. Infra de teste — `Infrastructure/`

```csharp
public static class FixtureLoader
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "Fixtures");   // csproj: <Content Include="Fixtures\**" CopyToOutputDirectory="PreserveNewest" />
    public static string Html(string site, string name) => File.ReadAllText(Path.Combine(Root, site, name + ".html"));
    public static string Json(string site, string name) => File.ReadAllText(Path.Combine(Root, site, name + ".json"));
    public static IEnumerable<object[]> AllOf(string site, string prefix, string ext) =>
        Directory.EnumerateFiles(Path.Combine(Root, site), $"{prefix}*{ext}").Select(f => new object[] { Path.GetFileNameWithoutExtension(f) });   // [MemberData]
}

/// <summary>Browser real (Chromium da imagem) + replay de HAR: nenhuma request sai para a internet.</summary>
public sealed class HarReplayFixture : IAsyncLifetime
{
    public IBrowserProvider Browsers { get; private set; } = null!;
    public async Task InitializeAsync() => Browsers = new PlaywrightBrowserPool(Options.Create(new BrowserOptions { DefaultProfile = BrowserLaunchProfile.Headless, MaxContexts = 2 }), NullLogger<PlaywrightBrowserPool>.Instance);
    public async Task<IPage> PageFromHarAsync(string site, string harName, CancellationToken ct)
    {
        var ctx = await Browsers.NewContextAsync(BrowserLaunchProfile.Headless, new() { Locale = "pt-BR", TimezoneId = "America/Sao_Paulo" }, ct);
        await ctx.RouteFromHARAsync(Path.Combine(FixtureLoader.Root, site, "har", harName + ".har"), new() { NotFound = HarNotFound.Abort, Update = false });
        return await ctx.NewPageAsync();
    }
    public Task DisposeAsync() => Browsers.DisposeAsync().AsTask();
}

/// <summary>Rotas programáveis: mapeia glob → (status, body, contentType). Para cenários de bloqueio/captcha/ships-from.</summary>
public sealed class RoutedPageFixture(HarReplayFixture browsers)
{
    public async Task<IPage> NewPageAsync(IDictionary<string, RouteReply> routes, CancellationToken ct)
    {
        var ctx = await browsers.Browsers.NewContextAsync(BrowserLaunchProfile.Headless, new() { Locale = "pt-BR" }, ct);
        foreach (var (glob, reply) in routes)
            await ctx.RouteAsync(glob, r => r.FulfillAsync(new() { Status = reply.Status, Body = reply.Body, ContentType = reply.ContentType }));
        await ctx.RouteAsync("**/*", r => r.FulfillAsync(new() { Status = 404, Body = "not routed in test" }));   // fail-closed: nada escapa
        return await ctx.NewPageAsync();
    }
}
public sealed record RouteReply(int Status, string Body, string ContentType = "text/html; charset=utf-8");

public sealed class PostgresTimescaleFixture : IAsyncLifetime   // imagem timescale/timescaledb-ha:pg17 (mesma do compose 00-02)
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder().WithImage("timescale/timescaledb-ha:pg17").WithDatabase("chinamarket_test").WithUsername("chinamarket").WithPassword("chinamarket").Build();
    public string ConnectionString => _pg.GetConnectionString();
    public IDbContextFactory<AppDbContext> Factory { get; private set; } = null!;
    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        var services = new ServiceCollection().AddChinaMarketData(ConnectionString).BuildServiceProvider();
        Factory = services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await Factory.CreateDbContextAsync(); await db.Database.MigrateAsync();      // migrations reais (00-03 + fase 01)
    }
    public async Task ResetAsync() { await using var db = await Factory.CreateDbContextAsync(); await db.Database.ExecuteSqlRawAsync("TRUNCATE supplier_product, product_variant, seller, price_history, scrape_run, bot_session, proxy RESTART IDENTITY CASCADE"); }
    public Task DisposeAsync() => _pg.DisposeAsync().AsTask();
}
// RabbitMqFixture: new RabbitMqBuilder().WithImage("rabbitmq:3.13-management").Build(); RedisFixture: new RedisBuilder().WithImage("redis:7-alpine").Build();
[CollectionDefinition(nameof(InfraCollection))] public sealed class InfraCollection : ICollectionFixture<PostgresTimescaleFixture>, ICollectionFixture<RabbitMqFixture>, ICollectionFixture<RedisFixture>;
[CollectionDefinition(nameof(BrowserCollection))] public sealed class BrowserCollection : ICollectionFixture<HarReplayFixture>;
```
`xunit.runner.json`: `{ "parallelizeAssembly": false, "parallelizeTestCollections": true, "maxParallelThreads": 4, "longRunningTestSeconds": 60 }`.

### 4. Testes offline de parser (padrão)

```csharp
[Trait("Category", "Parser")]
public sealed class RakumartParserTests
{
    private readonly RakumartParser _parser = new();
    private readonly SelectorSet _s = new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")).Get("rakumart");   // JSON real do build

    [Theory, MemberData(nameof(ProductFixtures))]
    public void Toda_fixture_de_produto_parseia_sem_excecao(string name)
    {
        var dto = _parser.ParseProduct(FixtureLoader.Html("rakumart", name), embeddedJson: null, url: "https://www.rakumart.com.br/product/123", _s, DateTimeOffset.UtcNow);
        dto.Title.Should().NotBeNullOrWhiteSpace(); dto.Price.Should().BeGreaterThan(0); dto.ExternalId.Should().Be("123"); dto.Images.Should().NotBeEmpty();
    }
    public static IEnumerable<object[]> ProductFixtures => FixtureLoader.AllOf("rakumart", "product_", ".html");

    [Fact]
    public void Product_with_variants_extrai_skus_e_tiers()
    {
        var dto = _parser.ParseProduct(FixtureLoader.Html("rakumart", "product_with-variants"), null, "https://www.rakumart.com.br/product/123", _s, DateTimeOffset.UtcNow);
        dto.Variants.Should().HaveCountGreaterThanOrEqualTo(3).And.OnlyContain(v => v.Options.ContainsKey("Cor") && v.SelectorHint != null);
        dto.PriceTiers.Should().BeInAscendingOrder(t => t.MinQty); dto.Price.Should().Be(dto.PriceTiers[0].Price); dto.WeightKg.Should().BeApproximately(0.25m, 0.001m);
    }

    [Fact]
    public void Html_sem_titulo_lanca_ParseException_com_snippet() =>
        FluentActions.Invoking(() => _parser.ParseProduct("<html><body><div>nada</div></body></html>".PadRight(3000), null, "https://x/product/1", _s, DateTimeOffset.UtcNow))
            .Should().Throw<ParseException>().Which.HtmlSnippet.Should().NotBeNull();
}
```
Regras do padrão: fixture por cenário de negócio (variações, faixas, esgotado, sem peso, captcha); um `[Theory]` "tudo parseia" + `[Fact]`s de campos; **snapshot** opcional do DTO (`Verify.Xunit` — adicionar ao CPM se adotado) para pegar regressões silenciosas (`product_with-variants.verified.json`).

### 5. Testes de browser com replay (sem internet)

```csharp
[Collection(nameof(BrowserCollection)), Trait("Category", "Browser")]
public sealed class RakumartScraperReplayTests(HarReplayFixture har)
{
    [Fact]
    public async Task Busca_via_har_emite_cards_unicos_e_respeita_MaxItems()
    {
        var page = await har.PageFromHarAsync("rakumart", "search_fone-tws", default);
        var scraper = TestScrapers.Rakumart(page.Context);                                           // monta RakumartScraper com throttle/visit reais e Redis fake (throttle in-memory)
        var ctx = TestContexts.For(page.Context, keywords: ["fone tws"], maxPages: 1, maxItems: 5);
        var items = await scraper.ScrapeAsync(ctx, default).ToListAsync();
        items.Should().HaveCount(5).And.OnlyHaveUniqueItems(i => i.ExternalId);
        ctx.ProgressSpy.Found.Should().Be(5);
    }

    [Fact]
    public async Task Produto_403_lanca_Blocked_e_reporta()
    {
        var page = await new RoutedPageFixture(har).NewPageAsync(new Dictionary<string, RouteReply>
        {
            ["**/search**"]  = new(200, FixtureLoader.Html("rakumart", "search_fone-tws_p1")),
            ["**/product/**"] = new(403, "<html>Forbidden</html>"),
            ["https://www.rakumart.com.br/"] = new(200, "<html><body>home</body></html>".PadRight(3000)),
        }, default);
        var ctx = TestContexts.For(page.Context, ["fone tws"], 1, 10);
        await FluentActions.Awaiting(() => TestScrapers.Rakumart(page.Context).ScrapeAsync(ctx, default).ToListAsync().AsTask())
            .Should().ThrowAsync<BlockedException>().Where(e => e.Signal == BlockSignal.HardBlock);
        ctx.ProgressSpy.Blocks.Should().Be(1);
    }
}
```
`TestScrapers`/`TestContexts` (helpers): `DomainThrottle` recebe um `IConnectionMultiplexer` de Redis em Testcontainers **ou** a variante `InMemoryThrottle` (mesma interface — extrair `IDomainThrottle` em 01-01 para permitir isso); `HumanDelay` com `TestDelayScale=0` via `HumanDelay.Scale` estático (`[ThreadStatic]`/`AsyncLocal`) para os testes não dormirem 6 s por página.

### 6. Smoke tests gated + relatório de drift

```csharp
[Trait("Category", "Smoke")]
public sealed class SelectorSmokeTests(HarReplayFixture browsers) : IClassFixture<HarReplayFixture>
{
    private static bool Enabled => Environment.GetEnvironmentVariable("SCRAPER_SMOKE") == "1";

    [SkippableTheory]                                           // pacote Xunit.SkippableFact (adicionar ao CPM)
    [InlineData("rakumart", "search", "fone tws")]
    [InlineData("rakumart", "product", null)]
    [InlineData("aliexpress", "search", "fone tws")]
    [InlineData("aliexpress", "product", null)]
    public async Task Seletores_required_encontram_elementos(string site, string pageKey, string? keyword)
    {
        Skip.IfNot(Enabled, "SCRAPER_SMOKE != 1");
        var set = new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")).Get(site);
        var (page, url) = await SmokeNavigator.OpenAsync(browsers, set, pageKey, keyword);   // usa SessionManager real se SMOKE_USE_SESSIONS=1 (proxy), senão context simples
        var report = new SelectorDriftReport(site, set.Version, url);
        foreach (var (key, def) in set.Pages[pageKey].Selectors.Where(kv => kv.Value.Required))
        {
            var count = await page.Locate(def).CountAsync();
            report.Add(key, def, count);
        }
        await report.WriteAsync(Path.Combine("test-results", $"drift-{site}-{pageKey}.md"));   // artefato do CI noturno
        report.Missing.Should().BeEmpty($"seletores quebrados em {site}/{pageKey}: {string.Join(", ", report.Missing)}");
    }
}
```
`SelectorDriftReport` gera Markdown com tabela `key | css/role | count | status`, screenshot (`page.ScreenshotAsync`) e o `selectorsVersion`. No CI: workflow `smoke.yml` agendado (`cron: "0 9 * * *"`, 06:00 BRT), `env: SCRAPER_SMOKE=1`, segredos de proxy; sobe artefatos `test-results/`; falha **não** bloqueia PRs (job separado). O job Hangfire `SelectorSmokeJob` (fase 06) reutiliza `SmokeNavigator` + `SelectorDriftReport` e alerta.

### 7. Integração ponta a ponta do Worker.Supplier

```csharp
[Collection(nameof(InfraCollection)), Trait("Category", "Integration")]
public sealed class SupplierWorkerIntegrationTests(PostgresTimescaleFixture pg, RabbitMqFixture mq, RedisFixture redis) : IAsyncLifetime
{
    private IHost _host = null!;
    public async Task InitializeAsync()
    {
        await pg.ResetAsync();
        _host = WorkerHostFactory.Create(pg.ConnectionString, mq.ConnectionString, redis.ConnectionString, services =>
        {
            services.RemoveAll<IRakumartScraper>().AddSingleton<IRakumartScraper>(new FakeRakumartScraper(FakeDtos.Products(12)));   // sem browser
            services.RemoveAll<ISessionManager>().AddSingleton<ISessionManager, FakeSessionManager>();                              // context NSubstitute
            services.RemoveAll<IFxRateProvider>().AddSingleton<IFxRateProvider>(FakeFx.Cny(0.75m));
        });
        await _host.StartAsync();
    }

    [Fact]
    public async Task ScrapeRequested_real_vira_produtos_price_history_e_evento()
    {
        // arrange: scrape_run Pending como o publicador faz (01-05)
        long runId; await using (var db = await pg.Factory.CreateDbContextAsync()) { var run = new ScrapeRun { ScrapeJobId = 1, Status = ScrapeRunStatus.Pending }; db.ScrapeRuns.Add(run); await db.SaveChangesAsync(); runId = run.Id; }
        var received = new TaskCompletionSource<ScrapeRunUpdated>();
        await _host.Services.GetRequiredService<IProgressSubscriber>().SubscribeAsync<ScrapeRunUpdated>(ProgressChannels.Scrapes, (e, _) => { if (e.Status != ScrapeRunStatus.Running) received.TrySetResult(e); return Task.CompletedTask; }, default);

        // act
        await _host.Services.GetRequiredService<IPublishEndpoint>().Publish(new ScrapeRequested(1, PlatformCode.Rakumart, ScrapeJobType.SupplierCatalog, 3, ["fone tws"], Guid.NewGuid(), DateTimeOffset.UtcNow, runId, ScrapeKind.Supplier));
        var final = await received.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // assert
        final.Status.Should().Be(ScrapeRunStatus.Succeeded); final.ItemsFound.Should().Be(12);
        await using var check = await pg.Factory.CreateDbContextAsync();
        (await check.SupplierProducts.CountAsync()).Should().Be(12);
        (await check.PriceHistory.CountAsync(h => h.EntityType == PriceEntityType.SupplierProduct)).Should().Be(12);
        (await check.PriceHistory.FirstAsync()).PriceBrl.Should().Be(decimal.Round((await check.PriceHistory.FirstAsync()).Price * 0.75m, 2));
        (await check.ScrapeRuns.SingleAsync(r => r.Id == runId)).FinishedAt.Should().NotBeNull();
    }

    [Fact] public async Task Mensagem_duplicada_nao_reprocessa() { /* publica 2x o mesmo runId; espera 2 eventos finais? não: espera 1 final + verifica count == 12 após 10 s */ }
    [Fact] public async Task Kind_Marketplace_e_ignorada() { /* publica Kind=Marketplace; após 5 s nenhum scrape_run mudou e fila vazia (ack) */ }
    public Task DisposeAsync() => _host.StopAsync();
}
```
`WorkerHostFactory.Create` monta o mesmo `HostApplicationBuilder` do `Program.cs` do worker (extrair `WorkerStartup.Configure(builder)` em 01-05 para ser reutilizável) com `ConnectionStrings` dos containers e `Quota`/`Throttle` relaxados.

### 8. CI — filtros e tempos (ajuste em `.github/workflows/ci.yml` de 00-07)

| Job | Comando | Quando | Tempo alvo |
|---|---|---|---|
| unit | `dotnet test tests/ChinaMarket.UnitTests` | todo PR | < 3 min |
| scraper-offline | `dotnet test tests/ChinaMarket.ScraperTests --filter "Category=Parser|Category=ScrapingCore|Category=Messaging"` | todo PR | < 2 min |
| scraper-browser | `… --filter "Category=Browser|Category=Sessions"` (container `mcr.microsoft.com/playwright/dotnet:v1.49.0-jammy`) | todo PR | < 6 min |
| scraper-data | `… --filter "Category=Data|Category=Pipeline|Category=Integration"` (Docker-in-Docker para Testcontainers) | todo PR | < 8 min |
| smoke | `… --filter Category=Smoke` com `SCRAPER_SMOKE=1` | cron diário + manual | informativo |

Cobertura: `coverlet` com threshold 80 % em `ChinaMarket.Scraping.Core` (parsers/anti-bot são o núcleo de risco).

## Critérios de aceite (Given/When/Then)

1. **Given** máquina sem internet (`--network none`), **When** `dotnet test tests/ChinaMarket.ScraperTests --filter Category!=Smoke`, **Then** todos os testes passam (Testcontainers usa imagens já puxadas).
2. **Given** fixture editada manualmente, **When** `FixturesManifestTests`, **Then** falha por `sha256` divergente; fixture órfã → falha `FixturesAreUsedTests`.
3. **Given** `FixtureRecorder --har --strip`, **When** grava uma página, **Then** o HAR não contém `Set-Cookie`/`Authorization`/`Cookie`, nem corpos `image/*`/`font/*`; o HTML < 1,5 MB; o manifesto é atualizado; o trace zip está em `test-results/traces/` (ignorado pelo git).
4. **Given** `HarReplayFixture`, **When** a página pede uma URL não presente no HAR, **Then** a request é abortada (`HarNotFound.Abort`) — nunca vai à internet.
5. **Given** `SCRAPER_SMOKE` ausente, **When** `dotnet test`, **Then** os smoke aparecem como *Skipped* (não *Passed*), com o motivo.
6. **Given** `SCRAPER_SMOKE=1` e um seletor `required` que não existe mais, **Then** o teste falha, `test-results/drift-{site}-{page}.md` lista `key` com `count=0` e screenshot anexado.
7. **Given** Testcontainers Postgres/RabbitMQ/Redis, **When** `SupplierWorkerIntegrationTests`, **Then** os 3 cenários passam em < 90 s no total.
8. **Given** `HumanDelay.Scale = 0` no contexto de teste, **Then** os testes de browser de um scraper com 5 itens terminam em < 15 s.
9. **Given** PR que altera `Selectors/*.json` sem incrementar `version`, **Then** `SelectorsVersionBumpTests` (compara com `git show origin/main:…` quando disponível no CI) falha com mensagem orientando o bump.

## Testes

Este spec **é** a infraestrutura de testes; os meta-testes que ele entrega:
- `Infrastructure/FixturesManifestTests` (sha256, órfãs, anonimização: regex de e-mail/token no conteúdo).
- `Infrastructure/SelectorsVersionBumpTests`, `Infrastructure/HarSanityTests` (sem headers sensíveis, sem binários).
- `Smoke/SelectorSmokeTests` + `SelectorDriftReportTests` (gera Markdown a partir de contagens fake).
- `Integration/SupplierWorkerIntegrationTests` (3 cenários).
- `Core/HumanDelayScaleTests` (escala 0 → delay 0; escala 1 → intervalo original).
Além disso, o `qa-reviewer` confere que cada spec 01-01…01-06 possui os testes listados na sua seção "Testes" nas categorias corretas e escreve os faltantes.

## Definition of Done (checklist)

- [ ] Estrutura `Fixtures/{site}/` + `fixtures.manifest.json` + regras de anonimização/tamanho documentadas em `tests/ChinaMarket.ScraperTests/README.md`
- [ ] `tools/FixtureRecorder` com `--har --html --json-global --trace --strip`, `HarPostProcessor`, `HtmlStripper`, `Anonymizer`, `Manifest`
- [ ] `FixtureLoader`, `HarReplayFixture`, `RoutedPageFixture` (fail-closed), `PostgresTimescaleFixture` (migrations reais), `RabbitMqFixture`, `RedisFixture`, coleções xUnit, `xunit.runner.json`
- [ ] `IDomainThrottle` + `InMemoryThrottle` e `HumanDelay.Scale` (ajustes em 01-01) para testes rápidos
- [ ] `WorkerStartup.Configure` extraído (01-05) e `WorkerHostFactory` para integração
- [ ] Smoke gated com `SkippableFact`, `SmokeNavigator`, `SelectorDriftReport` (Markdown + screenshot), workflow `smoke.yml` agendado
- [ ] CI com os 4 jobs de PR filtrados por categoria + cobertura ≥ 80 % em `Scraping.Core`
- [ ] Meta-testes (manifesto, versão de seletores, HAR sanity) verdes; `dotnet test --filter Category!=Smoke` verde offline
- [ ] Pacotes novos no CPM: `Xunit.SkippableFact`, (opcional) `Verify.Xunit`

## Riscos e observações

- **Fixtures envelhecem**: uma fixture de 6 meses pode passar nos testes enquanto o site já mudou — por isso o smoke diário é obrigatório e o manifesto guarda `recordedAt`; `FixtureAgeWarningTests` emite *warning* (não falha) para fixtures > 90 dias.
- **HAR replay e JS dinâmico**: páginas que geram URLs com timestamps/nonce não casam no replay (`NotFound=Abort` quebra o carregamento). Usar `RouteFromHARAsync(..., UrlString: "**/search**")` para limitar o replay ao essencial e `RoutedPageFixture` para o resto.
- **Testcontainers no CI**: exige Docker (runner `ubuntu-latest` tem); dentro do container Playwright é preciso montar o socket (`/var/run/docker.sock`) ou rodar `scraper-data` fora do container Playwright (recomendado: só `scraper-browser` usa a imagem Playwright).
- **Dados pessoais em fixtures** (LGPD, §5.4): nomes de vendedores pessoa física no AliExpress podem aparecer — o `Anonymizer` substitui `storeName` por `Loja {hash}` quando `storeType != company`; revisar no PR.
- **Flakiness de browser**: `retry` de 1× só para `Category=Browser` (`[Retry]` custom ou `dotnet test --blame-hang-timeout 2m`); nunca mascarar `Parser`/`Data`.
- **Tempo total de CI** cresce com as fases 02/05; manter paralelismo por job e avaliar `dotnet test --filter` por pasta alterada (path filters) na fase 06.
