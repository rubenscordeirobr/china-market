using System.Globalization;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Fx;
using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Observability;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Core.Security;
using ChinaMarket.Web.Components;
using ChinaMarket.Web.Hubs;
using ChinaMarket.Web.Infrastructure;
using ChinaMarket.Web.Jobs;
using ChinaMarket.Web.Realtime;
using ChinaMarket.Web.Services;
using ChinaMarket.Web.Services.Catalog;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MudBlazor;
using MudBlazor.Services;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    var cfg = builder.Configuration;
    var pgCs = cfg.GetConnectionString("Postgres") ?? throw new InvalidOperationException("ConnectionStrings:Postgres ausente");
    var hfCs = cfg.GetConnectionString("Hangfire") ?? pgCs;

    // Logging padronizado (spec 00-07): Serilog → console + Seq, enriquecido com Application/MachineName/EnvironmentName
    builder.Host.UseSerilog((ctx, sp, lc) => lc.ConfigureChinaMarketSerilog(ctx.Configuration, sp, "ChinaMarket.Web"));

    // Telemetria (spec 00-07): OTel traces + métricas com exporter OTLP; o ramo AspNetCore entra por
    // callback porque o pacote de instrumentação exige FrameworkReference ASP.NET e não vive no Core.
    builder.Services.AddChinaMarketTelemetry(cfg, "chinamarket-web", isWeb: true,
        configureWebTracing: t => t.AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
            !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/_blazor")),
        configureWebMetrics: m => m.AddAspNetCoreInstrumentation());

    // Dados — IDbContextFactory (§1.3). A factory também registra AppDbContext Scoped (usado só pelo Identity).
    builder.Services.AddChinaMarketData(pgCs);

    // Data Protection com anel de chaves no Postgres, compartilhado entre Web e Workers (spec 01-02):
    // o storageState cifrado por um worker é decifrável pelo Web (dashboard de CAPTCHA na fase 05).
    builder.Services.AddDataProtection().SetApplicationName("ChinaMarket").PersistKeysToDbContext<AppDbContext>();

    // Identity com cookie (spec 00-05)
    builder.Services.AddCascadingAuthenticationState();
    builder.Services.AddScoped<IdentityRedirectManager>();
    builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
    builder.Services.AddAuthentication(o =>
    {
        o.DefaultScheme = IdentityConstants.ApplicationScheme;
        o.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    }).AddIdentityCookies();
    builder.Services.AddIdentityCore<AppUser>(o =>
    {
        o.Password.RequiredLength = 10;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.User.RequireUniqueEmail = true;
    })
    .AddRoles<AppRole>()
    .AddEntityFrameworkStores<AppDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();
    builder.Services.ConfigureApplicationCookie(o =>
    {
        o.LoginPath = "/Account/Login";
        o.AccessDeniedPath = "/Account/AccessDenied";
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        o.Cookie.Name = "chinamarket.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
    });
    builder.Services.AddAuthorizationBuilder()
        .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
        .AddPolicy(Policies.AdminOnly, p => p.RequireRole(Roles.Admin))
        .AddPolicy(Policies.CanPurchase, p => p.RequireRole(Roles.Admin, Roles.Operador))
        .AddPolicy(Policies.CanReviewMatch, p => p.RequireRole(Roles.Admin, Roles.Operador));

    // Seed do admin (roda após a migration; credenciais nunca em appsettings)
    builder.Services.Configure<AdminOptions>(cfg.GetSection(AdminOptions.Section));
    builder.Services.AddHostedService<AdminSeeder>();
    builder.Services.AddScoped<ICurrentUser, CurrentUser>();

    // UI
    builder.Services.AddRazorComponents().AddInteractiveServerComponents(o =>
    {
        o.DetailedErrors = builder.Environment.IsDevelopment();
        o.DisconnectedCircuitMaxRetained = 50;
        o.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(3);
    });
    builder.Services.AddMudServices(c =>
    {
        c.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomRight;
        c.SnackbarConfiguration.VisibleStateDuration = 4000;
        c.SnackbarConfiguration.PreventDuplicates = true;
    });

    // SignalR (hubs definidos em 00-06 / fase 05)
    builder.Services.AddSignalR(o => o.EnableDetailedErrors = builder.Environment.IsDevelopment());

    // Hangfire — storage PostgreSQL em banco separado
    builder.Services.AddHangfire(h => h
        .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
        .UseSimpleAssemblyNameTypeSerializer()
        .UseRecommendedSerializerSettings()
        .UsePostgreSqlStorage(o => o.UseNpgsqlConnection(hfCs), new PostgreSqlStorageOptions
        {
            SchemaName = "hangfire",
            QueuePollInterval = TimeSpan.FromSeconds(5),
            PrepareSchemaIfNecessary = true,
        }));
    builder.Services.AddHangfireServer(o =>
    {
        o.ServerName = $"chinamarket-web-{Environment.MachineName}";
        o.WorkerCount = 4;
        o.Queues = ["critical", "default"];
    });

    // MassTransit — Web apenas publica (consumers vivem nos Workers)
    builder.Services.AddChinaMarketMassTransit(cfg, registerConsumers: null);

    // Redis Pub/Sub → SignalR: broadcaster consome orders:progress/scrapes:progress (spec 00-06)
    builder.Services.AddChinaMarketRedis(cfg);
    builder.Services.AddSingleton<OrderProgressBroadcaster>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OrderProgressBroadcaster>());

    // Câmbio (spec 00-08): AwesomeAPI via HttpClient tipado resiliente + IFxRateProvider
    // (cache Redis TTL 15 min, fallback banco). Depende do IConnectionMultiplexer acima.
    builder.Services.AddChinaMarketFx(cfg);

    // Jobs recorrentes do Hangfire (spec 00-08): escopo por execução via AspNetCoreJobActivator;
    // o registrar agenda fx 15 min / suppliers 6 h / marketplaces 12 h no fuso America/Sao_Paulo.
    builder.Services.AddScoped<FxRateRefreshJob>();
    builder.Services.AddScoped<SupplierScrapeJob>();
    builder.Services.AddScoped<MarketplaceScrapeJob>();
    builder.Services.AddScoped<ProxyHealthDecayJob>();
    builder.Services.Configure<RetentionOptions>(cfg.GetSection(RetentionOptions.Section));
    builder.Services.AddScoped<PriceHistoryMaintenanceJob>();   // manutenção Timescale (spec 01-06)
    builder.Services.AddHostedService<HangfireJobsRegistrar>();

    // Serviços de aplicação (fase 04) — registrar aqui com AddScoped
    builder.Services.AddScoped<OpsDiagnosticsService>();
    builder.Services.AddScoped<OpsJobsService>();
    builder.Services.AddScoped<ScrapeOpsService>();   // runs recentes + "Executar agora" (spec 01-05)
    builder.Services.AddScoped<ICatalogService, CatalogService>();   // catálogo de fornecedores (spec 01-06)

    // Health checks (spec 00-07): Postgres, Redis, RabbitMQ, Hangfire + self (liveness).
    // Redis usa o mesmo fallback do AddChinaMarketRedis (appsettings versionados trazem a chave vazia).
    var redisCs = cfg.GetConnectionString("Redis");
    if (string.IsNullOrWhiteSpace(redisCs))
        redisCs = "localhost:6379,abortConnect=false";
    builder.Services.AddSingleton<RabbitMqHealthConnection>();
    builder.Services.AddHealthChecks()
        .AddNpgSql(pgCs, name: "postgres", tags: ["ready", "db"])
        .AddRedis(redisCs, name: "redis", tags: ["ready"])
        .AddRabbitMQ(sp => sp.GetRequiredService<RabbitMqHealthConnection>().GetOrCreateAsync(), name: "rabbitmq", tags: ["ready"])
        .AddHangfire(o => o.MaximumJobsFailed = 20, name: "hangfire", tags: ["ready"])
        .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);

    var app = builder.Build();

    if (app.Environment.IsDevelopment() || cfg.GetValue<bool>("Database:MigrateOnStartup"))
        await app.MigrateDatabaseAsync();

    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.UseHsts();
    }
    app.UseHttpsRedirection();
    app.UseSerilogRequestLogging(opts =>
    {
        // Riscos do spec 00-07: tráfego do circuito Blazor (/_blazor) e sondagens de /health viram Verbose
        opts.GetLevel = (ctx, _, ex) => ex is not null
            ? LogEventLevel.Error
            : ctx.Request.Path.StartsWithSegments("/_blazor") || ctx.Request.Path.StartsWithSegments("/health")
                ? LogEventLevel.Verbose
                : LogEventLevel.Information;
    });
    app.UseStaticFiles();
    app.UseAuthentication();
    app.UseAuthorization();
    // Antiforgery precisa vir DEPOIS de authentication/authorization: o middleware valida o token
    // na posição dele no pipeline, e o token embute os claims do usuário logado (POST do logout).
    app.UseAntiforgery();

    // Health endpoints anônimos (há fallback policy — spec 00-07): live = só o processo; ready = dependências
    app.MapHealthChecks("/health/live", new() { Predicate = r => r.Tags.Contains("live") }).AllowAnonymous();
    app.MapHealthChecks("/health/ready", new() { Predicate = r => r.Tags.Contains("ready"), ResponseWriter = HealthResponseWriter.WriteJson }).AllowAnonymous();
    app.MapHealthChecks("/health", new() { ResponseWriter = HealthResponseWriter.WriteJson }).AllowAnonymous();

    app.MapHangfireDashboard("/hangfire", new DashboardOptions
    {
        Authorization = [new HangfireAuthorizationFilter()],
        DashboardTitle = "ChinaMarket — Jobs",
        DisplayStorageConnectionString = false,
    });

    app.MapHub<OrderHub>("/hubs/orders");
    app.MapHub<ScrapeHub>("/hubs/scrapes");

    app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
    app.MapAdditionalIdentityEndpoints();   // /Account/Logout (00-05)

    await app.RunAsync();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "ChinaMarket.Web terminou inesperadamente");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}

/// <summary>Ponto de entrada exposto para testes de integração (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
