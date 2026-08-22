# 05 — ASP.NET Identity, login/logout MudBlazor e autorização

| Campo | Valor |
|---|---|
| Fase | 00 — Fundação |
| Agente | blazor-mudblazor-ui |
| Depende de | 00-03, 00-04 |
| Estimativa | 1d |
| Status | done |

## Objetivo

Entregar autenticação por cookie com ASP.NET Identity usando as tabelas `app_user`/`app_role` do `AppDbContext` (00-03), seed idempotente do usuário administrador a partir de variáveis de ambiente, páginas de login/logout em MudBlazor, `[Authorize]` global já ativo (00-04), roles `Admin` e `Operador` com políticas nomeadas, e `HangfireAuthorizationFilter` restrito a `Admin`.

## Contexto (trechos da arquitetura relevantes)

- §1 diagrama: "ASP.NET Identity — cookie auth" dentro do processo Web; §6: "Autenticação: ASP.NET Identity com cookie (usuários internos cadastrados via seed)".
- §2.1: `APP_USER { uuid id PK, string email, string password_hash, string role, timestamptz created_at }` — materializado como `AppUser : IdentityUser<Guid>` (00-03).
- §4.3 Regras de segurança: "usuário autorizado" valida criação de pedido; §4.1: `OrderService.CreateAsync(..., userId, ...)` precisa do `Guid` do usuário logado.
- §7: "Segredos: nunca em `appsettings`" → senha do admin via env var `Admin__Password`.
- Agente `blazor-mudblazor-ui`: "Autorização com `[Authorize]` e `AuthorizeRouteView`; Hangfire dashboard protegido por `HangfireAuthorizationFilter`"; formulários com `MudForm`.

## Escopo — dentro / fora

**Dentro**
- `AdminSeeder` (hosted service) com roles e usuário admin.
- `Components/Account/Pages/Login.razor`, `Logout` endpoint, `AccessDenied.razor`.
- `IdentityRevalidatingAuthenticationStateProvider`, `IdentityRedirectManager`, `CurrentUserAccessor` (`ICurrentUser`).
- Políticas `Policies.Admin`, `Policies.Operador`; `HangfireAuthorizationFilter` final.
- Página `/usuarios` (lista simples, somente Admin) — opcional, placeholder.

**Fora**
- Cadastro self-service, recuperação de senha por e-mail, 2FA de usuários (não há SMTP; usuários são criados por seed ou por Admin na fase 06).
- Autenticação de contas de **bots** nos sites (isso é `platform_account`, fase 01/05).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Constantes de roles e políticas — `src/ChinaMarket.Core/Security/Roles.cs`

```csharp
namespace ChinaMarket.Core.Security;

public static class Roles
{
    public const string Admin = "Admin";
    public const string Operador = "Operador";
    public static readonly string[] All = [Admin, Operador];
}

public static class Policies
{
    public const string AdminOnly = "AdminOnly";
    public const string CanPurchase = "CanPurchase";     // Admin ou Operador
    public const string CanReviewMatch = "CanReviewMatch";
}
```

Registro em `Program.cs` (substitui o `AddAuthorizationBuilder` do 00-04):
```csharp
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(Policies.AdminOnly, p => p.RequireRole(Roles.Admin))
    .AddPolicy(Policies.CanPurchase, p => p.RequireRole(Roles.Admin, Roles.Operador))
    .AddPolicy(Policies.CanReviewMatch, p => p.RequireRole(Roles.Admin, Roles.Operador));
```

### 2. Opções e seed do admin

`src/ChinaMarket.Web/Infrastructure/AdminOptions.cs`
```csharp
namespace ChinaMarket.Web.Infrastructure;

public sealed class AdminOptions
{
    public const string Section = "Admin";
    public required string Email { get; init; }
    public required string Password { get; init; }
    public string DisplayName { get; init; } = "Administrador";
}
```

`src/ChinaMarket.Web/Infrastructure/AdminSeeder.cs`
```csharp
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Web.Infrastructure;

/// <summary>Cria roles e o usuário admin na subida do app. Idempotente.</summary>
public sealed class AdminSeeder(IServiceScopeFactory scopes, IOptions<AdminOptions> options, ILogger<AdminSeeder> log)
    : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<AppRole>>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        foreach (var role in Roles.All)
            if (!await roles.RoleExistsAsync(role))
                (await roles.CreateAsync(new AppRole { Name = role })).ThrowIfFailed();

        var opt = options.Value;
        if (string.IsNullOrWhiteSpace(opt.Email) || string.IsNullOrWhiteSpace(opt.Password))
        {
            log.LogWarning("Admin:Email/Admin:Password não configurados — seed do admin ignorado");
            return;
        }

        var admin = await users.FindByEmailAsync(opt.Email);
        if (admin is null)
        {
            admin = new AppUser { UserName = opt.Email, Email = opt.Email, EmailConfirmed = true, DisplayName = opt.DisplayName };
            (await users.CreateAsync(admin, opt.Password)).ThrowIfFailed();
            log.LogInformation("Usuário admin {Email} criado", opt.Email);
        }
        if (!await users.IsInRoleAsync(admin, Roles.Admin))
            (await users.AddToRoleAsync(admin, Roles.Admin)).ThrowIfFailed();
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

internal static class IdentityResultExtensions
{
    public static void ThrowIfFailed(this IdentityResult r)
    {
        if (!r.Succeeded)
            throw new InvalidOperationException(string.Join("; ", r.Errors.Select(e => $"{e.Code}: {e.Description}")));
    }
}
```

Registro: `builder.Services.Configure<AdminOptions>(cfg.GetSection(AdminOptions.Section)); builder.Services.AddHostedService<AdminSeeder>();` — **após** `MigrateDatabaseAsync` (hosted services rodam em `RunAsync`, depois da migration feita antes do `app.Run`, portanto a ordem já está garantida).

### 3. `IdentityRevalidatingAuthenticationStateProvider` (revalida cookie a cada 30 min no circuito)

`src/ChinaMarket.Web/Infrastructure/IdentityRevalidatingAuthenticationStateProvider.cs`
```csharp
using System.Security.Claims;
using ChinaMarket.Core.Entities;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Web.Infrastructure;

public sealed class IdentityRevalidatingAuthenticationStateProvider(
    ILoggerFactory loggerFactory, IServiceScopeFactory scopeFactory, IOptions<IdentityOptions> options)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(30);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await userManager.GetUserAsync(state.User);
        if (user is null || !userManager.SupportsUserSecurityStamp) return user is not null;
        var stamp = state.User.FindFirstValue(options.Value.ClaimsIdentity.SecurityStampClaimType);
        return stamp == await userManager.GetSecurityStampAsync(user);
    }
}
```

### 4. `ICurrentUser` para os serviços de aplicação

`src/ChinaMarket.Web/Infrastructure/CurrentUser.cs`
```csharp
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace ChinaMarket.Web.Infrastructure;

public interface ICurrentUser
{
    Task<Guid> GetIdAsync();
    Task<bool> IsInRoleAsync(string role);
}

public sealed class CurrentUser(AuthenticationStateProvider auth) : ICurrentUser
{
    public async Task<Guid> GetIdAsync()
    {
        var user = (await auth.GetAuthenticationStateAsync()).User;
        var id = user.FindFirstValue(ClaimTypes.NameIdentifier)
                 ?? throw new UnauthorizedAccessException("Usuário não autenticado");
        return Guid.Parse(id);
    }

    public async Task<bool> IsInRoleAsync(string role) =>
        (await auth.GetAuthenticationStateAsync()).User.IsInRole(role);
}
```
Registro: `builder.Services.AddScoped<ICurrentUser, CurrentUser>();`. O `OrderService` (fase 05) recebe `userId` via `ICurrentUser.GetIdAsync()`.

### 5. Página de login — `Components/Account/Pages/Login.razor`

Páginas de conta são **SSR estáticas** (cookie precisa de resposta HTTP), portanto usam `EditForm` + `[SupplyParameterFromForm]`, mas com componentes MudBlazor de apresentação.

```razor
@page "/Account/Login"
@layout AccountLayout
@attribute [AllowAnonymous]
@attribute [ExcludeFromInteractiveRouting]
@using System.ComponentModel.DataAnnotations
@using ChinaMarket.Core.Entities
@using Microsoft.AspNetCore.Identity
@inject SignInManager<AppUser> SignIn
@inject ILogger<Login> Log
@inject IdentityRedirectManager Redirect

<PageTitle>Entrar — ChinaMarket</PageTitle>

<MudPaper Class="pa-8 mx-auto mt-16" MaxWidth="420px" Elevation="3">
    <MudStack Spacing="3">
        <MudText Typo="Typo.h5" Align="Align.Center">ChinaMarket</MudText>
        <MudText Typo="Typo.body2" Align="Align.Center" Class="mud-text-secondary">Arbitragem China → Brasil</MudText>

        <StatusMessage Message="@_error" />

        <EditForm Model="Input" method="post" OnValidSubmit="LoginUserAsync" FormName="login">
            <DataAnnotationsValidator />
            <MudStack Spacing="2">
                <MudStaticTextField @bind-Value="Input.Email" Label="E-mail" InputType="InputType.Email"
                                    For="() => Input.Email" autocomplete="username" />
                <MudStaticTextField @bind-Value="Input.Password" Label="Senha" InputType="InputType.Password"
                                    For="() => Input.Password" autocomplete="current-password" />
                <MudStaticCheckBox @bind-Value="Input.RememberMe" Label="Manter conectado" />
                <MudStaticButton Variant="Variant.Filled" Color="Color.Primary" FullWidth="true" FormAction="FormAction.Submit">
                    Entrar
                </MudStaticButton>
            </MudStack>
        </EditForm>
    </MudStack>
</MudPaper>

@code {
    private string? _error;

    [CascadingParameter] private HttpContext HttpContext { get; set; } = default!;
    [SupplyParameterFromForm] private InputModel Input { get; set; } = new();
    [SupplyParameterFromQuery] private string? ReturnUrl { get; set; }

    protected override async Task OnInitializedAsync()
    {
        if (HttpMethods.IsGet(HttpContext.Request.Method))
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
    }

    private async Task LoginUserAsync()
    {
        var result = await SignIn.PasswordSignInAsync(Input.Email, Input.Password, Input.RememberMe, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            Log.LogInformation("Login de {Email}", Input.Email);
            Redirect.RedirectTo(ReturnUrl);
        }
        else if (result.IsLockedOut)
            _error = "Conta bloqueada temporariamente após tentativas inválidas.";
        else
            _error = "E-mail ou senha inválidos.";
    }

    private sealed class InputModel
    {
        [Required(ErrorMessage = "Informe o e-mail"), EmailAddress] public string Email { get; set; } = "";
        [Required(ErrorMessage = "Informe a senha")] public string Password { get; set; } = "";
        public bool RememberMe { get; set; }
    }
}
```

> `MudStaticTextField`/`MudStaticButton`/`MudStaticCheckBox` são os componentes do MudBlazor 8 feitos para SSR. `AccountLayout.razor` é um layout mínimo só com `MudThemeProvider` + `@Body`. `StatusMessage.razor` renderiza `MudAlert Severity.Error` quando `Message` não é nulo.

### 6. Logout e redirecionamentos — `Infrastructure/IdentityComponentsEndpointRouteBuilderExtensions.cs`

```csharp
public static class IdentityComponentsEndpointRouteBuilderExtensions
{
    public static IEndpointConventionBuilder MapAdditionalIdentityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/Account");
        group.MapPost("/Logout", async (ClaimsPrincipal user, SignInManager<AppUser> signIn, [FromForm] string? returnUrl) =>
        {
            await signIn.SignOutAsync();
            return TypedResults.LocalRedirect($"~/{returnUrl ?? string.Empty}");
        });
        return group;
    }
}
```
(Único endpoint HTTP permitido: é infraestrutura de autenticação, não API de negócio — anotar no `qa-reviewer`.)

`IdentityRedirectManager`: copiar do template oficial .NET 10 (`RedirectTo`, `RedirectToWithStatus`, `RedirectToCurrentPage`), namespace `ChinaMarket.Web.Infrastructure`.

### 7. `HangfireAuthorizationFilter` final

```csharp
public sealed class HangfireAuthorizationFilter : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context)
    {
        var user = context.GetHttpContext().User;
        return user.Identity?.IsAuthenticated == true && user.IsInRole(Roles.Admin);
    }
}
```

### 8. `AccessDenied.razor` (`/Account/AccessDenied`, `[AllowAnonymous]`) com `MudAlert Severity.Warning` e link para início. Configurar `builder.Services.ConfigureApplicationCookie(o => { o.LoginPath = "/Account/Login"; o.AccessDeniedPath = "/Account/AccessDenied"; o.ExpireTimeSpan = TimeSpan.FromHours(12); o.SlidingExpiration = true; o.Cookie.Name = "chinamarket.auth"; o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Lax; });`

### 9. Uso nas páginas

Páginas da fase 04/05 usam `@attribute [Authorize(Policy = Policies.CanPurchase)]`; página de operações `[Authorize(Policy = Policies.AdminOnly)]`. Na `NavMenu`, envolver o grupo Operações em `<AuthorizeView Roles="@Roles.Admin">`.

## Critérios de aceite (Given/When/Then)

1. **Given** banco migrado e `Admin__Email`/`Admin__Password` definidos, **When** o Web sobe, **Then** existem roles `Admin` e `Operador` e um usuário com a role `Admin`; **And** subir de novo não duplica nem altera a senha.
2. **Given** anônimo, **When** `GET /oportunidades`, **Then** 302 para `/Account/Login?returnUrl=oportunidades`.
3. **Given** credenciais válidas, **When** POST no formulário de login, **Then** cookie `chinamarket.auth` é emitido e o usuário é redirecionado para `returnUrl`; o nome aparece na AppBar.
4. **Given** senha errada 5 vezes, **When** 6ª tentativa, **Then** mensagem de bloqueio e `LockoutEnd` preenchido.
5. **Given** usuário `Operador`, **When** `GET /hangfire`, **Then** 403/redirect para AccessDenied; **Given** `Admin`, **Then** 200.
6. **Given** usuário logado, **When** clica em "Sair" (POST /Account/Logout), **Then** cookie removido e `GET /` volta a redirecionar ao login.
7. **Given** componente interativo, **When** chama `ICurrentUser.GetIdAsync()`, **Then** retorna o `Guid` igual ao `app_user.id`.
8. **Given** `Admin__Password` ausente, **When** o Web sobe, **Then** apenas um `LogWarning` e o app continua (sem crash).

## Testes

`tests/ChinaMarket.UnitTests/Web/AdminSeederTests.cs` (`[Collection(nameof(PostgresCollection))]`, `[Trait("Category","Web")]`):

```csharp
[Fact]
public async Task Seeder_e_idempotente()
{
    var services = new ServiceCollection()
        .AddLogging()
        .AddChinaMarketData(pg.ConnectionString)
        .Configure<AdminOptions>(o => { })   // substituído abaixo
        .AddSingleton(Options.Create(new AdminOptions { Email = "admin@test.local", Password = "Str0ng-Pass-123!" }));
    services.AddIdentityCore<AppUser>().AddRoles<AppRole>().AddEntityFrameworkStores<AppDbContext>();
    // Identity precisa de DbContext scoped além da factory:
    services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
    await using var sp = services.BuildServiceProvider();
    await using (var db = sp.GetRequiredService<AppDbContext>()) await db.Database.MigrateAsync();

    var seeder = new AdminSeeder(sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<IOptions<AdminOptions>>(), NullLogger<AdminSeeder>.Instance);
    await seeder.StartAsync(default);
    await seeder.StartAsync(default);

    await using var check = sp.GetRequiredService<AppDbContext>();
    (await check.Users.CountAsync()).Should().Be(1);
    (await check.Roles.CountAsync()).Should().Be(2);
}
```

- `LoginFlowTests` com `WebApplicationFactory<Program>` + `HttpClient` sem auto-redirect: `GET /` → 302; `POST /Account/Login` com antiforgery token extraído do HTML → 302 + `Set-Cookie: chinamarket.auth`.
- `HangfireAuthorizationFilterTests`: `ClaimsPrincipal` com/sem role Admin → true/false (teste unitário puro usando `DashboardContext` fake via NSubstitute).

## Definition of Done (checklist)

- [ ] `Roles`/`Policies` no Core; 3 políticas registradas + fallback autenticado
- [ ] `AdminSeeder` hosted service idempotente lendo `Admin:Email/Password`
- [ ] `Login.razor` SSR com componentes `MudStatic*`, `AccountLayout`, `StatusMessage`, `AccessDenied`
- [ ] `POST /Account/Logout` mapeado; botão "Sair" no `MainLayout`
- [ ] `IdentityRevalidatingAuthenticationStateProvider` (30 min) e `ICurrentUser`
- [ ] `HangfireAuthorizationFilter` exige role `Admin`
- [ ] Cookie nomeado, HttpOnly, 12 h sliding; `LoginPath`/`AccessDeniedPath` configurados
- [ ] Testes `Category=Web` verdes (seeder, fluxo de login, filtro Hangfire)
- [ ] `grep -ri "password" src/ChinaMarket.Web/appsettings*.json` retorna apenas chaves vazias

## Riscos e observações

- **Identity precisa de `AppDbContext` Scoped** (`AddEntityFrameworkStores`), enquanto o resto usa factory. Registrar `AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext())` — esse contexto só é usado pelo Identity em requisições HTTP curtas, não por circuitos.
- **Páginas SSR vs interativas**: se `Login.razor` herdar o render mode interativo do `Routes`, `HttpContext` será nulo e `SignInAsync` falha. O atributo `[ExcludeFromInteractiveRouting]` é obrigatório.
- **Senha do admin em env var**: aparece em `docker inspect`. Em produção, montar via secret file (`Admin__Password` lido de `/run/secrets`) — fase 06.
- **Security stamp**: trocar senha/role invalida circuitos ativos em até 30 min; se precisar imediato, chamar `userManager.UpdateSecurityStampAsync` e o provider derruba na próxima revalidação.
- Usuários adicionais (`Operador`) são criados na fase 06 via tela `/usuarios`; até lá, usar `dotnet run -- seed-user` **não** — manter apenas seed do admin para não ampliar escopo.
