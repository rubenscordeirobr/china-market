# 07 — Observabilidade (Serilog + Seq, OpenTelemetry, health checks) e CI (GitHub Actions)

| Campo | Valor |
|---|---|
| Fase | 00 — Fundação |
| Agente | devops-infra |
| Depende de | 00-02, 00-04, 00-06 |
| Estimativa | 1d |
| Status | done |

## Objetivo

Padronizar logs estruturados (Serilog → console + Seq) e telemetria (OpenTelemetry traces + métricas com exporter OTLP) para Web e Workers por meio de um único método de extensão no Core, expor `/health` (Postgres, Redis, RabbitMQ, Hangfire) e `/health/ready`, declarar as métricas customizadas nomeadas da arquitetura (`scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`, `purchase_step_duration`, `avg_page_time`) em `ChinaMarketMetrics`, e entregar o pipeline GitHub Actions `build → test → docker build` (push de imagens em tag).

## Contexto (trechos da arquitetura relevantes)

- §5.3 Regras operacionais: "Observabilidade: OpenTelemetry → Grafana/Seq; métricas `scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`, `avg_page_time`."
- §7: "Logs/Trace: Serilog → Seq; Playwright Tracing ligado em falhas." "CI/CD: GitHub Actions — build, testes unitários, testes de scraper contra fixtures HAR, publish de imagens."
- §6 tela Operações: "saúde dos scrapers, proxies, taxa de bloqueio" — consome essas métricas na fase 04/06.
- Agente `devops-infra`: "Serilog → console + Seq; OpenTelemetry (traces + métricas) com exporter OTLP; métricas customizadas: `scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`, `purchase_step_duration`"; "CI: `build → test (unit + scraper fixtures) → docker build` em PR; `push` de imagens em tag".

## Escopo — dentro / fora

**Dentro**
- `src/ChinaMarket.Core/Observability/{ObservabilityExtensions,ChinaMarketMetrics,ChinaMarketActivitySource}.cs`.
- Health checks no Web (`/health`, `/health/ready`, `/health/live`) com UI JSON.
- `appsettings` Serilog padronizado (já iniciado em 00-04) para Web e Workers.
- `.github/workflows/ci.yml` e `.github/workflows/release.yml`; `.github/dependabot.yml`.

**Fora**
- Grafana/Prometheus/Tempo (fase 06); alertas Slack/Telegram (fase 06); dashboards do Seq (manual).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. `Observability/ChinaMarketMetrics.cs` — métricas nomeadas (System.Diagnostics.Metrics)

```csharp
using System.Diagnostics.Metrics;

namespace ChinaMarket.Core.Observability;

public sealed class ChinaMarketMetrics : IDisposable
{
    public const string MeterName = "ChinaMarket";
    private readonly Meter _meter = new(MeterName, "1.0.0");

    // Scraping
    public Counter<long> ScrapePages { get; }            // tags: platform, outcome=success|failed|blocked
    public Counter<long> BlocksDetected { get; }         // tags: platform, proxy, signal=HardBlock|Captcha|SuspiciousEmpty
    public Counter<long> CaptchasSolved { get; }         // tags: platform, solver=api|human
    public Histogram<double> PageTimeMs { get; }         // tags: platform, page_type
    // Compra
    public Histogram<double> PurchaseStepDurationMs { get; } // tags: platform, step
    public Counter<long> PurchaseOutcomes { get; }       // tags: platform, status=Completed|Failed|Cancelled
    // Match
    public Counter<long> MatchVerdicts { get; }          // tags: status=auto|review|rejected, method
    public Counter<long> LlmTokens { get; }              // tags: model, kind=input|output

    public ChinaMarketMetrics()
    {
        ScrapePages = _meter.CreateCounter<long>("chinamarket.scrape.pages", "page",
            "Páginas raspadas; scrape_success_rate = success / total");
        BlocksDetected = _meter.CreateCounter<long>("chinamarket.scrape.blocks", "block",
            "Bloqueios detectados; block_rate_by_proxy = blocks / pages por proxy");
        CaptchasSolved = _meter.CreateCounter<long>("chinamarket.scrape.captchas", "captcha",
            "CAPTCHAs encontrados; captcha_rate = captchas / pages");
        PageTimeMs = _meter.CreateHistogram<double>("chinamarket.scrape.page_time", "ms", "avg_page_time");
        PurchaseStepDurationMs = _meter.CreateHistogram<double>("chinamarket.purchase.step_duration", "ms", "purchase_step_duration");
        PurchaseOutcomes = _meter.CreateCounter<long>("chinamarket.purchase.outcomes", "order");
        MatchVerdicts = _meter.CreateCounter<long>("chinamarket.match.verdicts", "verdict");
        LlmTokens = _meter.CreateCounter<long>("chinamarket.llm.tokens", "token");
    }

    public void Dispose() => _meter.Dispose();
}

public static class ChinaMarketActivitySource
{
    public const string Name = "ChinaMarket";
    public static readonly System.Diagnostics.ActivitySource Instance = new(Name, "1.0.0");
}
```

> As "taxas" da arquitetura (`scrape_success_rate` etc.) são **derivadas** no backend (Seq/Grafana) a partir de contadores com tags — a convenção OTel é exportar contadores, não razões. As descrições das métricas registram a fórmula.

### 2. `Observability/ObservabilityExtensions.cs`

```csharp
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;

namespace ChinaMarket.Core.Observability;

public static class ObservabilityExtensions
{
    public static LoggerConfiguration ConfigureChinaMarketSerilog(this LoggerConfiguration lc, IConfiguration cfg,
        IServiceProvider services, string appName) => lc
        .ReadFrom.Configuration(cfg)
        .ReadFrom.Services(services)
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
        .MinimumLevel.Override("MassTransit", LogEventLevel.Information)
        .Enrich.FromLogContext()
        .Enrich.WithMachineName()
        .Enrich.WithEnvironmentName()
        .Enrich.WithProperty("Application", appName)
        .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
        .WriteTo.Seq(cfg["Seq:ServerUrl"] ?? "http://localhost:5341", apiKey: cfg["Seq:ApiKey"]);

    public static IServiceCollection AddChinaMarketTelemetry(this IServiceCollection services, IConfiguration cfg,
        string serviceName, bool isWeb)
    {
        services.AddSingleton<ChinaMarketMetrics>();
        var otlp = cfg["OTEL_EXPORTER_OTLP_ENDPOINT"];

        var otel = services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName, serviceVersion: typeof(ChinaMarketMetrics).Assembly.GetName().Version?.ToString())
                                     .AddAttributes([new("deployment.environment", cfg["ASPNETCORE_ENVIRONMENT"] ?? cfg["DOTNET_ENVIRONMENT"] ?? "Development")]))
            .WithTracing(t =>
            {
                t.AddSource(ChinaMarketActivitySource.Name)
                 .AddSource("MassTransit")
                 .AddHttpClientInstrumentation(o => o.FilterHttpRequestMessage = m => !m.RequestUri!.Host.Contains("seq", StringComparison.Ordinal))
                 .AddNpgsql();
                if (isWeb) t.AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health")
                                                                                && !ctx.Request.Path.StartsWithSegments("/_blazor"));
                if (otlp is not null) t.AddOtlpExporter();
            })
            .WithMetrics(m =>
            {
                m.AddMeter(ChinaMarketMetrics.MeterName)
                 .AddMeter("MassTransit")
                 .AddRuntimeInstrumentation()
                 .AddHttpClientInstrumentation();
                if (isWeb) m.AddAspNetCoreInstrumentation();
                if (otlp is not null) m.AddOtlpExporter();
            });
        return services;
    }
}
```

Uso no Web (`Program.cs`):
```csharp
builder.Host.UseSerilog((ctx, sp, lc) => lc.ConfigureChinaMarketSerilog(ctx.Configuration, sp, "ChinaMarket.Web"));
builder.Services.AddChinaMarketTelemetry(cfg, "chinamarket-web", isWeb: true);
```
Nos Workers: `builder.Services.AddSerilog((sp, lc) => lc.ConfigureChinaMarketSerilog(builder.Configuration, sp, "ChinaMarket.Worker.Supplier"));` e `AddChinaMarketTelemetry(cfg, "chinamarket-worker-supplier", isWeb: false)`. O Core recebe os pacotes `Serilog.*`, `OpenTelemetry.*`, `Npgsql.OpenTelemetry` (atualizar tabela de 00-01 — mover para Core).

### 3. Health checks (Web)

```csharp
builder.Services.AddHealthChecks()
    .AddNpgSql(pgCs, name: "postgres", tags: ["ready", "db"])
    .AddRedis(cfg.GetConnectionString("Redis")!, name: "redis", tags: ["ready"])
    .AddRabbitMQ(sp =>
    {
        var o = sp.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
        return new RabbitMQ.Client.ConnectionFactory { HostName = o.Host, Port = o.Port, VirtualHost = o.VirtualHost, UserName = o.Username, Password = o.Password }
            .CreateConnectionAsync();
    }, name: "rabbitmq", tags: ["ready"])
    .AddHangfire(o => o.MaximumJobsFailed = 20, name: "hangfire", tags: ["ready"])
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);

// após UseAuthorization:
app.MapHealthChecks("/health/live",  new() { Predicate = r => r.Tags.Contains("live") }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new() { Predicate = r => r.Tags.Contains("ready"), ResponseWriter = HealthResponseWriter.WriteJson }).AllowAnonymous();
app.MapHealthChecks("/health",       new() { ResponseWriter = HealthResponseWriter.WriteJson }).AllowAnonymous();
```

`Infrastructure/HealthResponseWriter.cs`:
```csharp
public static class HealthResponseWriter
{
    public static Task WriteJson(HttpContext ctx, HealthReport report)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            status = report.Status.ToString(),
            totalMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => new { name = e.Key, status = e.Value.Status.ToString(), ms = e.Value.Duration.TotalMilliseconds, error = e.Value.Exception?.Message }),
        };
        return ctx.Response.WriteAsJsonAsync(payload);
    }
}
```
Workers: `AddHealthChecks()` + `Microsoft.Extensions.Diagnostics.HealthChecks` publicado em log a cada 60 s (`HealthCheckPublisherOptions`) — sem HTTP; o Docker healthcheck do worker (fase 06) pode usar `dotnet ChinaMarket.Worker.X.dll --healthcheck` se necessário.

### 4. `.github/workflows/ci.yml`

```yaml
name: CI
on:
  pull_request:
  push:
    branches: [main]

concurrency:
  group: ci-${{ github.ref }}
  cancel-in-progress: true

env:
  DOTNET_NOLOGO: 1
  DOTNET_CLI_TELEMETRY_OPTOUT: 1
  DOTNET_SKIP_FIRST_TIME_EXPERIENCE: 1

jobs:
  build-test:
    runs-on: ubuntu-latest
    timeout-minutes: 30
    services:
      postgres:
        image: timescale/timescaledb-ha:pg17
        env: { POSTGRES_USER: test, POSTGRES_PASSWORD: test, POSTGRES_DB: chinamarket_test }
        ports: ["5432:5432"]
        options: >-
          --health-cmd "pg_isready -U test" --health-interval 5s --health-timeout 3s --health-retries 20
      redis:
        image: redis:7-alpine
        ports: ["6379:6379"]
      rabbitmq:
        image: rabbitmq:3.13-management-alpine
        ports: ["5672:5672", "15672:15672"]
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with: { global-json-file: global.json }
      - uses: actions/cache@v4
        with:
          path: ~/.nuget/packages
          key: nuget-${{ runner.os }}-${{ hashFiles('Directory.Packages.props') }}
      - name: Verificar versão Playwright pacote == imagem
        run: |
          PKG=$(grep -oP 'Include="Microsoft.Playwright" Version="\K[0-9.]+' Directory.Packages.props)
          IMG=$(grep -oP 'playwright/dotnet:v\K[0-9.]+' src/Worker.Dockerfile)
          [ "$PKG" = "$IMG" ] || { echo "Playwright pacote ($PKG) != imagem ($IMG)"; exit 1; }
      - run: dotnet restore --locked-mode || dotnet restore
      - run: dotnet build -c Release --no-restore -warnaserror
      - name: Testes unitários + dados (Testcontainers usa Docker do runner)
        run: dotnet test tests/ChinaMarket.UnitTests -c Release --no-build --logger "trx;LogFileName=unit.trx" --collect:"XPlat Code Coverage" --filter "Category!=Live"
        env:
          ConnectionStrings__Postgres: "Host=localhost;Database=chinamarket_test;Username=test;Password=test"
          ConnectionStrings__Redis: "localhost:6379"
      - name: Testes de scraper (fixtures offline)
        run: dotnet test tests/ChinaMarket.ScraperTests -c Release --no-build --logger "trx;LogFileName=scraper.trx" --filter "Category!=Smoke"
      - uses: actions/upload-artifact@v4
        if: always()
        with: { name: test-results, path: "**/TestResults/*.trx" }
      - name: Checagens arquiteturais
        run: |
          ! grep -rn --include=*.razor "@inject AppDbContext" src/ChinaMarket.Web || { echo "Componente injeta AppDbContext"; exit 1; }
          ! grep -rln --include=*.cs "class .*Repository" src/ || { echo "Repository encontrado"; exit 1; }
          ! grep -rn --include=appsettings*.json -iE '"(password|apikey|secret)"\s*:\s*"[^"]+"' src/ || { echo "Segredo em appsettings"; exit 1; }

  docker-build:
    needs: build-test
    runs-on: ubuntu-latest
    timeout-minutes: 30
    strategy:
      matrix:
        include:
          - { name: web,                dockerfile: src/ChinaMarket.Web/Dockerfile, args: "" }
          - { name: worker-supplier,    dockerfile: src/Worker.Dockerfile, args: "WORKER=Supplier" }
          - { name: worker-marketplace, dockerfile: src/Worker.Dockerfile, args: "WORKER=Marketplace" }
          - { name: worker-purchase,    dockerfile: src/Worker.Dockerfile, args: "WORKER=Purchase" }
    steps:
      - uses: actions/checkout@v4
      - uses: docker/setup-buildx-action@v3
      - uses: docker/build-push-action@v6
        with:
          context: .
          file: ${{ matrix.dockerfile }}
          build-args: ${{ matrix.args }}
          push: false
          tags: chinamarket/${{ matrix.name }}:ci
          cache-from: type=gha,scope=${{ matrix.name }}
          cache-to: type=gha,scope=${{ matrix.name }},mode=max
```

### 5. `.github/workflows/release.yml` (push de imagens em tag `v*`)

```yaml
name: Release
on:
  push:
    tags: ["v*.*.*"]
permissions: { contents: read, packages: write }
jobs:
  publish:
    runs-on: ubuntu-latest
    strategy:
      matrix:
        include:
          - { name: web,                dockerfile: src/ChinaMarket.Web/Dockerfile, args: "" }
          - { name: worker-supplier,    dockerfile: src/Worker.Dockerfile, args: "WORKER=Supplier" }
          - { name: worker-marketplace, dockerfile: src/Worker.Dockerfile, args: "WORKER=Marketplace" }
          - { name: worker-purchase,    dockerfile: src/Worker.Dockerfile, args: "WORKER=Purchase" }
    steps:
      - uses: actions/checkout@v4
      - uses: docker/setup-buildx-action@v3
      - uses: docker/login-action@v3
        with: { registry: ghcr.io, username: "${{ github.actor }}", password: "${{ secrets.GITHUB_TOKEN }}" }
      - id: meta
        uses: docker/metadata-action@v5
        with:
          images: ghcr.io/${{ github.repository_owner }}/chinamarket-${{ matrix.name }}
          tags: |
            type=semver,pattern={{version}}
            type=semver,pattern={{major}}.{{minor}}
            type=sha
      - uses: docker/build-push-action@v6
        with:
          context: .
          file: ${{ matrix.dockerfile }}
          build-args: ${{ matrix.args }}
          push: true
          tags: ${{ steps.meta.outputs.tags }}
          labels: ${{ steps.meta.outputs.labels }}
          cache-from: type=gha,scope=${{ matrix.name }}
```

### 6. `.github/dependabot.yml`

```yaml
version: 2
updates:
  - package-ecosystem: nuget
    directory: /
    schedule: { interval: weekly }
    groups: { efcore: { patterns: ["Microsoft.EntityFrameworkCore*", "Npgsql*"] }, otel: { patterns: ["OpenTelemetry*"] } }
  - package-ecosystem: github-actions
    directory: /
    schedule: { interval: monthly }
  - package-ecosystem: docker
    directory: /src
    schedule: { interval: monthly }
```

### 7. Uso das métricas (exemplo que as fases seguintes devem seguir)

```csharp
// em um scraper (fase 01)
using var activity = ChinaMarketActivitySource.Instance.StartActivity("scrape.page");
activity?.SetTag("platform", platform.ToString());
var sw = Stopwatch.StartNew();
// ... navegação ...
metrics.PageTimeMs.Record(sw.Elapsed.TotalMilliseconds, new("platform", platform), new("page_type", "search"));
metrics.ScrapePages.Add(1, new("platform", platform), new("outcome", "success"));
```

## Critérios de aceite (Given/When/Then)

1. **Given** Web no ar com infra, **When** `GET /health`, **Then** 200 com JSON contendo `postgres`, `redis`, `rabbitmq`, `hangfire`, `self` em `Healthy`; `GET /health/live` responde mesmo com Redis fora.
2. **Given** Redis parado, **When** `GET /health/ready`, **Then** 503 e `redis: Unhealthy` no JSON; Web continua servindo páginas.
3. **Given** qualquer requisição, **When** logada, **Then** o evento no Seq tem propriedades `Application`, `MachineName`, `EnvironmentName`, `RequestId`, `TraceId`.
4. **Given** Worker publica `OrderStepChanged`, **When** visto no Seq (OTLP), **Then** existe span `MassTransit`/`ChinaMarket` com o mesmo `TraceId` do `Publish` do Web (propagação de contexto).
5. **Given** PR aberto, **When** CI roda, **Then** jobs `build-test` e `docker-build` (4 imagens) verdes; falha se Playwright pacote ≠ imagem, se houver `Repository`, ou segredo em `appsettings`.
6. **Given** tag `v0.1.0`, **When** push, **Then** 4 imagens publicadas em `ghcr.io/<owner>/chinamarket-*:0.1.0`.
7. **Given** `dotnet-counters monitor --counters ChinaMarket`, **When** métrica incrementada no teste, **Then** aparece `chinamarket.scrape.pages`.

## Testes

- `tests/ChinaMarket.UnitTests/Observability/ChinaMarketMetricsTests.cs`: usa `MeterListener` para validar que `ScrapePages.Add(1, tags)` emite medição com nome `chinamarket.scrape.pages` e tags.
- `HealthEndpointsTests` (`WebApplicationFactory<Program>`, `Category=Web`): `/health/live` → 200; `/health` → JSON com 5 entradas (em CI com serviços; localmente `[Trait("Category","Integration")]`).
- `SerilogConfigurationTests`: `ConfigureChinaMarketSerilog` com `IConfiguration` vazia não lança e cria logger com sink Console.

## Definition of Done (checklist)

- [ ] `ChinaMarketMetrics` com as 8 métricas nomeadas + `ChinaMarketActivitySource`
- [ ] `ObservabilityExtensions` usado por Web e pelos 3 Workers (Serilog + OTel)
- [ ] Seq recebendo logs e traces OTLP em dev (`docker compose`)
- [ ] `/health`, `/health/ready`, `/health/live` com Postgres, Redis, RabbitMQ, Hangfire, anônimos
- [ ] `ci.yml` (build, testes, checagens arquiteturais, docker build matrix) e `release.yml` (ghcr.io) funcionando
- [ ] `dependabot.yml` agrupando EF/Npgsql e OTel
- [ ] Testes `Observability` verdes; README com seção "Observabilidade" (URLs Seq, como ver traces)

## Riscos e observações

- **Volume de logs do circuito Blazor** (`Microsoft.AspNetCore.SignalR`, `Components.Server.Circuits`): manter em `Warning`; `UseSerilogRequestLogging` já ignora `/_blazor` se configurado com `GetLevel` customizado — adicionar `opts.GetLevel = (ctx, _, ex) => ctx.Request.Path.StartsWithSegments("/_blazor") ? LogEventLevel.Verbose : LogEventLevel.Information`.
- **Seq como backend OTLP** é adequado para dev e produção pequena; métricas OTLP no Seq são limitadas — Grafana + Prometheus entram na fase 06 se for preciso painel de `block_rate_by_proxy`.
- **Testcontainers no CI** exige Docker socket no runner (`ubuntu-latest` tem). Nos testes de dados preferir `services:` do Actions (mais rápido) e fallback para Testcontainers local — a `PostgresFixture` deve ler `ConnectionStrings__Postgres` antes de criar container.
- **Segredos no CI**: testes `Live` (LLM) nunca rodam no PR; só em workflow manual com `OPENAI_API_KEY` em `secrets`.
- **Cardinalidade de tags**: `proxy` em `BlocksDetected` pode ter dezenas de valores — aceitável (< 100); nunca usar `external_id`/`order_id` como tag.
