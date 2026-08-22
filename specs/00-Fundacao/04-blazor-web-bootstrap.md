# 04 — Bootstrap do ChinaMarket.Web (Blazor Interactive Server + MudBlazor)

| Campo | Valor |
|---|---|
| Fase | 00 — Fundação |
| Agente | blazor-mudblazor-ui |
| Depende de | 00-01, 00-03 |
| Estimativa | 1d |
| Status | done |

## Objetivo

Deixar o projeto `ChinaMarket.Web` rodando como Blazor Web App com render mode Interactive Server, `Program.cs` completo (DbContextFactory, MudBlazor, SignalR, Hangfire server + dashboard com PostgreSQL, MassTransit publisher, Serilog, Identity por cookie), layout MudBlazor com AppBar/Drawer/tema `ChinaMarketTheme`, `NavMenu` com as rotas das 5 telas (placeholders) e página Home. Os specs 00-05 a 00-08 apenas **completam** este `Program.cs`.

## Contexto (trechos da arquitetura relevantes)

- §1.1: Web hospeda dashboard, serviços de aplicação, SignalR Hub, Hangfire server + dashboard, Identity.
- §1.3: `AddDbContextFactory`, `AddScoped<OpportunityService>()`, `AddSignalR()`, `AddHangfire(...).AddHangfireServer()`, `AddMassTransit(...)`. "Regras: `AsNoTracking` em toda leitura; um `DbContext` por método de serviço; nunca guardar entidades em campos do componente."
- §6: 5 telas — Oportunidades, Detalhe do produto, Fila de revisão de match, Pedidos, Operações. "Stack: Blazor Web App (.NET 10, Interactive Server) + MudBlazor. Gráficos: ApexCharts."
- §6.1: bootstrap `AddMudServices` com Snackbar BottomRight/4000 ms; `App.razor` com CSS/JS do MudBlazor; `MainLayout.razor` de referência; "Tema centralizado em `Theme/ChinaMarketTheme.cs` (`PaletteLight`/`PaletteDark`, tipografia Inter)".
- Agente `blazor-mudblazor-ui`: "Páginas em `Components/Pages/`, layouts em `Components/Layout/`, diálogos em `Components/Dialogs/`, partes reutilizáveis em `Components/Shared/`".

## Escopo — dentro / fora

**Dentro**
- `Program.cs`, `App.razor`, `Routes.razor`, `_Imports.razor`, `Components/Layout/{MainLayout,NavMenu}.razor`, `Theme/ChinaMarketTheme.cs`, `Components/Pages/Home.razor` + 5 páginas placeholder, `appsettings.json`/`appsettings.Development.json`, `wwwroot/app.css`.
- `HangfireAuthorizationFilter` stub (implementação real em 00-05).

**Fora**
- Páginas de login e seed de admin (00-05); `MassTransitExtensions` real e `OrderProgressBroadcaster` (00-06); OTel/health checks (00-07); jobs (00-08); qualquer serviço de aplicação de negócio (fase 04).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. `Program.cs`

```csharp
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Messaging;
using ChinaMarket.Web.Components;
using ChinaMarket.Web.Infrastructure;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using MudBlazor.Services;
using Serilog;

Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    var cfg = builder.Configuration;
    var pgCs = cfg.GetConnectionString("Postgres") ?? throw new InvalidOperationException("ConnectionStrings:Postgres ausente");
    var hfCs = cfg.GetConnectionString("Hangfire") ?? pgCs;

    // Logging (detalhado em 00-07)
    builder.Host.UseSerilog((ctx, services, lc) => lc
        .ReadFrom.Configuration(ctx.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Application", "ChinaMarket.Web"));

    // Dados — IDbContextFactory (§1.3)
    builder.Services.AddChinaMarketData(pgCs);

    // Identity com cookie (detalhado em 00-05)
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
    builder.Services.AddAuthorizationBuilder()
        .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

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

    // Serviços de aplicação (fase 04) — registrar aqui com AddScoped

    var app = builder.Build();

    if (app.Environment.IsDevelopment() || cfg.GetValue<bool>("Database:MigrateOnStartup"))
        await app.MigrateDatabaseAsync();

    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.UseHsts();
    }
    app.UseHttpsRedirection();
    app.UseSerilogRequestLogging();
    app.UseStaticFiles();
    app.UseAntiforgery();
    app.UseAuthentication();
    app.UseAuthorization();

    app.MapHangfireDashboard("/hangfire", new DashboardOptions
    {
        Authorization = [new HangfireAuthorizationFilter()],
        DashboardTitle = "ChinaMarket — Jobs",
        DisplayStorageConnectionString = false,
    });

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
```

> `AddChinaMarketMassTransit` e `MigrateDatabaseAsync` vêm do Core (00-06 e 00-03). Até 00-06 existir, criar stub `AddChinaMarketMassTransit` que registra `AddMassTransit(x => x.UsingRabbitMq(...))` vazio.

### 2. `App.razor`

```razor
<!DOCTYPE html>
<html lang="pt-BR">
<head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1.0" />
    <base href="/" />
    <link href="https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600;700&display=swap" rel="stylesheet" />
    <link href="_content/MudBlazor/MudBlazor.min.css" rel="stylesheet" />
    <link href="app.css" rel="stylesheet" />
    <link rel="icon" type="image/png" href="favicon.png" />
    <HeadOutlet @rendermode="InteractiveServer" />
</head>
<body>
    <Routes @rendermode="InteractiveServer" />
    <script src="_framework/blazor.web.js"></script>
    <script src="_content/MudBlazor/MudBlazor.min.js"></script>
</body>
</html>
```

### 3. `Routes.razor`

```razor
<Router AppAssembly="typeof(Program).Assembly">
    <Found Context="routeData">
        <AuthorizeRouteView RouteData="routeData" DefaultLayout="typeof(Layout.MainLayout)">
            <NotAuthorized>
                <RedirectToLogin />
            </NotAuthorized>
        </AuthorizeRouteView>
        <FocusOnNavigate RouteData="routeData" Selector="h1" />
    </Found>
</Router>
```

`Components/Shared/RedirectToLogin.razor`:
```razor
@inject NavigationManager Nav
@code {
    protected override void OnInitialized() =>
        Nav.NavigateTo($"Account/Login?returnUrl={Uri.EscapeDataString(Nav.ToBaseRelativePath(Nav.Uri))}", forceLoad: true);
}
```

### 4. `_Imports.razor`

```razor
@using System.Net.Http
@using Microsoft.AspNetCore.Authorization
@using Microsoft.AspNetCore.Components.Authorization
@using Microsoft.AspNetCore.Components.Forms
@using Microsoft.AspNetCore.Components.Routing
@using Microsoft.AspNetCore.Components.Web
@using static Microsoft.AspNetCore.Components.Web.RenderMode
@using Microsoft.JSInterop
@using MudBlazor
@using ChinaMarket.Web
@using ChinaMarket.Web.Components
@using ChinaMarket.Web.Components.Shared
@using ChinaMarket.Web.Theme
@attribute [Authorize]
```

### 5. `Theme/ChinaMarketTheme.cs`

```csharp
using MudBlazor;

namespace ChinaMarket.Web.Theme;

public static class ChinaMarketTheme
{
    public static readonly MudTheme Default = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#0B5FFF",
            Secondary = "#FF6B00",
            Tertiary = "#00A884",
            AppbarBackground = "#0B2545",
            AppbarText = "#FFFFFF",
            DrawerBackground = "#F7F9FC",
            Background = "#F2F4F8",
            Surface = "#FFFFFF",
            Success = "#1B9E4B",
            Warning = "#F5A623",
            Error = "#D7263D",
            Info = "#2F80ED",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#4D8BFF",
            Secondary = "#FF8A3D",
            Tertiary = "#2BC4A3",
            AppbarBackground = "#0B1220",
            DrawerBackground = "#111827",
            Background = "#0F172A",
            Surface = "#1E293B",
            Success = "#34D399",
            Warning = "#FBBF24",
            Error = "#F87171",
        },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = ["Inter", "Roboto", "Helvetica", "Arial", "sans-serif"] },
            H5 = new H5Typography { FontWeight = "600" },
            H6 = new H6Typography { FontWeight = "600" },
        },
        LayoutProperties = new LayoutProperties { DrawerWidthLeft = "250px", AppbarHeight = "56px" },
    };
}
```

### 6. `Components/Layout/MainLayout.razor`

```razor
@inherits LayoutComponentBase

<MudThemeProvider Theme="ChinaMarketTheme.Default" @bind-IsDarkMode="_dark" />
<MudPopoverProvider />
<MudDialogProvider CloseOnEscapeKey="true" MaxWidth="MaxWidth.Medium" />
<MudSnackbarProvider />

<MudLayout>
    <MudAppBar Elevation="1" Dense="true">
        <MudIconButton Icon="@Icons.Material.Filled.Menu" Color="Color.Inherit" Edge="Edge.Start" OnClick="ToggleDrawer" />
        <MudText Typo="Typo.h6" Class="ml-2">ChinaMarket</MudText>
        <MudChip T="string" Size="Size.Small" Color="Color.Secondary" Class="ml-3">China → Brasil</MudChip>
        <MudSpacer />
        <AuthorizeView>
            <Authorized>
                <MudText Typo="Typo.body2" Class="mr-3">@context.User.Identity?.Name</MudText>
            </Authorized>
        </AuthorizeView>
        <MudIconButton Icon="@(_dark ? Icons.Material.Filled.LightMode : Icons.Material.Filled.DarkMode)"
                       Color="Color.Inherit" OnClick="() => _dark = !_dark" />
        <form method="post" action="Account/Logout">
            <AntiforgeryToken />
            <MudIconButton ButtonType="ButtonType.Submit" Icon="@Icons.Material.Filled.Logout" Color="Color.Inherit" title="Sair" />
        </form>
    </MudAppBar>

    <MudDrawer @bind-Open="_drawer" ClipMode="DrawerClipMode.Always" Elevation="1" Variant="DrawerVariant.Responsive">
        <NavMenu />
    </MudDrawer>

    <MudMainContent>
        <MudContainer MaxWidth="MaxWidth.ExtraExtraLarge" Class="pa-4">
            <ErrorBoundary>
                <ChildContent>@Body</ChildContent>
                <ErrorContent Context="ex">
                    <MudAlert Severity="Severity.Error" Variant="Variant.Filled">Ocorreu um erro inesperado. Recarregue a página.</MudAlert>
                </ErrorContent>
            </ErrorBoundary>
        </MudContainer>
    </MudMainContent>
</MudLayout>

@code {
    private bool _drawer = true;
    private bool _dark;
    private void ToggleDrawer() => _drawer = !_drawer;
}
```

### 7. `Components/Layout/NavMenu.razor`

```razor
<MudNavMenu Color="Color.Primary" Bordered="true">
    <MudNavLink Href="" Match="NavLinkMatch.All" Icon="@Icons.Material.Filled.Dashboard">Início</MudNavLink>
    <MudNavLink Href="oportunidades" Icon="@Icons.Material.Filled.TrendingUp">Oportunidades</MudNavLink>
    <MudNavLink Href="revisao" Icon="@Icons.Material.Filled.Rule">Revisão de match</MudNavLink>
    <MudNavLink Href="pedidos" Icon="@Icons.Material.Filled.ShoppingCart">Pedidos</MudNavLink>
    <MudNavGroup Title="Operações" Icon="@Icons.Material.Filled.Settings" Expanded="true">
        <MudNavLink Href="operacoes" Icon="@Icons.Material.Filled.MonitorHeart">Saúde dos scrapers</MudNavLink>
        <MudNavLink Href="hangfire" Target="_blank" Icon="@Icons.Material.Filled.Schedule">Hangfire</MudNavLink>
    </MudNavGroup>
</MudNavMenu>
```

### 8. Páginas

| Arquivo | Rota | Conteúdo placeholder |
|---|---|---|
| `Components/Pages/Home.razor` | `/` | `MudGrid` com 4 `MudPaper` (Oportunidades ativas, Pedidos em andamento, Última varredura, Câmbio USD/CNY) exibindo "—" |
| `Components/Pages/Opportunities/Index.razor` | `/oportunidades` | `MudText Typo.h5` + `MudAlert Info` "Disponível na fase 04" |
| `Components/Pages/Products/Detail.razor` | `/produtos/{Id:long}` | idem, mostra `Id` |
| `Components/Pages/MatchReview/Index.razor` | `/revisao` | idem |
| `Components/Pages/Orders/Index.razor` e `Orders/Detail.razor` | `/pedidos`, `/pedidos/{Id:guid}` | idem |
| `Components/Pages/Ops/Index.razor` | `/operacoes` | idem + link para `/hangfire` |
| `Components/Pages/Error.razor` | `/Error` | `[AllowAnonymous]`, mostra RequestId |

`Home.razor`:
```razor
@page "/"
@rendermode InteractiveServer
<PageTitle>ChinaMarket — Início</PageTitle>
<MudText Typo="Typo.h5" Class="mb-4">Visão geral</MudText>
<MudGrid>
    @foreach (var (title, icon) in _cards)
    {
        <MudItem xs="12" sm="6" md="3">
            <MudPaper Class="pa-4 d-flex align-center gap-3" Elevation="1">
                <MudIcon Icon="@icon" Color="Color.Primary" Size="Size.Large" />
                <div>
                    <MudText Typo="Typo.caption">@title</MudText>
                    <MudText Typo="Typo.h5">—</MudText>
                </div>
            </MudPaper>
        </MudItem>
    }
</MudGrid>
@code {
    private readonly (string, string)[] _cards =
    [
        ("Oportunidades ativas", Icons.Material.Filled.TrendingUp),
        ("Pedidos em andamento", Icons.Material.Filled.ShoppingCart),
        ("Última varredura", Icons.Material.Filled.Radar),
        ("Câmbio USD / CNY", Icons.Material.Filled.CurrencyExchange),
    ];
}
```

### 9. `Infrastructure/HangfireAuthorizationFilter.cs` (stub; regra de role em 00-05)

```csharp
using Hangfire.Dashboard;

namespace ChinaMarket.Web.Infrastructure;

public sealed class HangfireAuthorizationFilter : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context) =>
        context.GetHttpContext().User.Identity?.IsAuthenticated == true;
}
```

### 10. `appsettings.json`

```json
{
  "ConnectionStrings": { "Postgres": "", "Hangfire": "", "Redis": "" },
  "RabbitMq": { "Host": "localhost", "VirtualHost": "/", "Username": "", "Password": "" },
  "Database": { "MigrateOnStartup": false },
  "Serilog": {
    "MinimumLevel": { "Default": "Information", "Override": { "Microsoft.AspNetCore": "Warning", "Microsoft.EntityFrameworkCore": "Warning", "Hangfire": "Warning" } },
    "WriteTo": [ { "Name": "Console" }, { "Name": "Seq", "Args": { "serverUrl": "http://localhost:5341" } } ]
  },
  "AllowedHosts": "*"
}
```
`appsettings.Development.json` só sobrescreve `MigrateOnStartup: true`. Connection strings reais via `dotnet user-secrets` ou `.env` (00-02).

## Critérios de aceite (Given/When/Then)

1. **Given** infra no ar (00-02) e user-secrets configurados, **When** `dotnet run --project src/ChinaMarket.Web`, **Then** o app sobe sem exceção e loga "Now listening on".
2. **Given** app no ar e usuário anônimo, **When** `GET /`, **Then** redireciona para `/Account/Login?returnUrl=` (fallback policy).
3. **Given** app no ar, **When** `GET /hangfire` anônimo, **Then** 401/redirect; autenticado → 200 e dashboard aparece com schema `hangfire` criado no banco `chinamarket_hangfire`.
4. **Given** usuário autenticado, **When** navega pelas 6 rotas do `NavMenu`, **Then** cada página renderiza o placeholder sem erro no console do navegador e o `MudNavLink` correspondente fica ativo.
5. **Given** a página Home, **When** clica no ícone de tema, **Then** a paleta alterna para `PaletteDark` sem reload.
6. **Given** `grep -r "AppDbContext" src/ChinaMarket.Web/Components`, **Then** nenhum resultado (componentes nunca injetam DbContext).

## Testes

- `tests/ChinaMarket.UnitTests/Web/NavMenuTests.cs` com **bUnit** (`[Trait("Category","Web")]`):

```csharp
public sealed class NavMenuTests : BunitContext
{
    [Fact]
    public void NavMenu_deve_conter_as_rotas_das_5_telas()
    {
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render<ChinaMarket.Web.Components.Layout.NavMenu>();
        var hrefs = cut.FindAll("a").Select(a => a.GetAttribute("href")).ToList();
        hrefs.Should().Contain(["oportunidades", "revisao", "pedidos", "operacoes", "hangfire"]);
    }
}
```
- Teste de fumaça com `WebApplicationFactory<Program>` (`[Trait("Category","Web")]`): `GET /Account/Login` retorna 200; `GET /` anônimo retorna 302. Requer `public partial class Program;` ao final de `Program.cs`.

## Definition of Done (checklist)

- [ ] `Program.cs` conforme seção 1, compilando com `-warnaserror`
- [ ] `App.razor`, `Routes.razor`, `_Imports.razor` com `[Authorize]` global e `RedirectToLogin`
- [ ] `Theme/ChinaMarketTheme.cs` com `PaletteLight`/`PaletteDark`/Inter
- [ ] `MainLayout` com AppBar, Drawer, toggle dark, logout (form POST), `ErrorBoundary`
- [ ] `NavMenu` com as 5 telas + Hangfire
- [ ] Home + 6 páginas placeholder + `Error.razor`
- [ ] Hangfire dashboard em `/hangfire` com filtro de autorização
- [ ] `appsettings.json` sem segredos; `README` explica `dotnet user-secrets`
- [ ] Testes `Category=Web` verdes

## Riscos e observações

- **Render mode global vs por página**: `Routes` com `@rendermode="InteractiveServer"` em `App.razor` torna tudo interativo; as páginas de Identity (00-05) precisam ser **estáticas** (SSR) para o cookie funcionar — usar `[ExcludeFromInteractiveRouting]` nelas.
- **Circuitos longos**: nunca injetar `AppDbContext` (apenas `IDbContextFactory`) — o `qa-reviewer` falha automaticamente se encontrar.
- **MudBlazor 8**: `MudChip` exige `T`; `MudDrawer` `Variant.Responsive` colapsa em telas < md. Consultar docs 8.x, não exemplos 6/7.
- **Hangfire + Npgsql**: `UseNpgsqlConnection` evita o Hangfire criar seu próprio pool; `PrepareSchemaIfNecessary` cria o schema `hangfire` na primeira execução — exige permissão `CREATE` no banco.
- **Proxy reverso** (produção): configurar `ForwardedHeaders` e WebSockets no Nginx/Caddy para o circuito SignalR.
