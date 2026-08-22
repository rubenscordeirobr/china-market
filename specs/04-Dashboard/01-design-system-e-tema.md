# 04-01 — Design System e Tema (ChinaMarketTheme + componentes compartilhados)

| Campo | Valor |
|---|---|
| Fase | 04 — Dashboard |
| Agente | blazor-mudblazor-ui |
| Depende de | 00-* (bootstrap `ChinaMarket.Web` com MudBlazor, Identity e `MainLayout`), 00-* (`AppDbContext` + migrations) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Consolidar a identidade visual do ChinaMarket em um único lugar (`Theme/ChinaMarketTheme.cs`) e entregar os componentes compartilhados que todas as páginas da Fase 4 reutilizam: `MarginChip`, `PlatformIcon`, `ConfidenceBadge`, `MoneyText`, `PageHeader`. Inclui dark mode persistido por usuário (tabela `user_preference`) e convenções de layout/densidade que os demais specs (04-02 a 04-07) devem seguir sem discutir.

## Contexto (trechos da arquitetura relevantes)

- §6: "Stack: Blazor Web App (.NET 10, Interactive Server) + MudBlazor"; tema claro/escuro.
- §6.1 Convenções: "Tema centralizado em `Theme/ChinaMarketTheme.cs` (`PaletteLight`/`PaletteDark`, tipografia Inter)"; "`MudThemeProvider` com paleta própria (`ChinaMarketTheme`)"; `MainLayout.razor` já monta `MudThemeProvider Theme="ChinaMarketTheme.Default" @bind-IsDarkMode="_dark"`.
- §6.1 Mapa de componentes: `MudChip` para grupo/plataforma, `MudProgressLinear` para margem %, `MudBadge` de confiança do match — esses elementos viram componentes compartilhados aqui para não serem reimplementados em cada página.
- §1.3: preferências do usuário são lidas/gravadas por um serviço com `IDbContextFactory`; nunca `DbContext` no componente.
- Agente `blazor-mudblazor-ui`: "Sem Bootstrap, sem CSS custom além de `app.css` para ajustes pontuais"; partes reutilizáveis em `Components/Shared/`.

## Escopo

**Dentro**
- `Theme/ChinaMarketTheme.cs` com `PaletteLight`, `PaletteDark`, `Typography` (Inter), `LayoutProperties`, constantes de cores semânticas de margem.
- Fonte Inter servida localmente (`wwwroot/fonts/`), sem CDN.
- Componentes em `Components/Shared/`: `MarginChip`, `PlatformIcon`, `ConfidenceBadge`, `MoneyText`, `PageHeader`.
- Entidade `UserPreference` + migration `AddUserPreference` (tabela `user_preference`), `UserPreferenceService`, integração no `MainLayout` (carrega dark mode no `OnInitializedAsync`, persiste no toggle).
- Helper `MarginLevel` (alta/média/baixa) com limites centralizados.
- `app.css`: apenas variáveis utilitárias de densidade (`.arbi-dense`).

**Fora**
- Páginas de negócio (specs 04-02 a 04-07).
- Preferências além de dark mode e densidade (ex.: filtros salvos) — campo `json` fica preparado, mas sem UI.
- Troca de idioma (app é pt-BR fixo).

## Tarefas

### 1. `Theme/ChinaMarketTheme.cs`

```csharp
// src/ChinaMarket.Web/Theme/ChinaMarketTheme.cs
using MudBlazor;

namespace ChinaMarket.Web.Theme;

public static class ChinaMarketTheme
{
    // Cores semânticas de margem — únicas fontes de verdade, usadas por MarginChip e gráficos
    public const string MarginHigh   = "#2E7D32"; // verde 800
    public const string MarginMedium = "#F9A825"; // âmbar 800
    public const string MarginLow    = "#C62828"; // vermelho 800
    public const string MarginNegative = "#6D4C41"; // marrom 600 (prejuízo)

    public static readonly MudTheme Default = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#1565C0",          // azul 800
            Secondary = "#00897B",        // teal 600
            Tertiary = "#6A1B9A",
            AppbarBackground = "#0D47A1",
            AppbarText = "#FFFFFF",
            Background = "#F5F7FA",
            Surface = "#FFFFFF",
            DrawerBackground = "#FFFFFF",
            Success = MarginHigh,
            Warning = MarginMedium,
            Error = MarginLow,
            Info = "#0277BD",
            TextPrimary = "#1F2933",
            TextSecondary = "#52606D",
            LinesDefault = "#E4E7EB",
            TableLines = "#E4E7EB",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#64B5F6",
            Secondary = "#4DB6AC",
            Tertiary = "#CE93D8",
            AppbarBackground = "#101826",
            AppbarText = "#E6EDF3",
            Background = "#0B1220",
            Surface = "#141C2B",
            DrawerBackground = "#141C2B",
            Success = "#66BB6A",
            Warning = "#FFCA28",
            Error = "#EF5350",
            Info = "#4FC3F7",
            TextPrimary = "#E6EDF3",
            TextSecondary = "#9FB0C3",
            LinesDefault = "#22304A",
            TableLines = "#22304A",
        },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = ["Inter", "Segoe UI", "Roboto", "sans-serif"], FontSize = ".875rem", LineHeight = "1.45" },
            H4 = new H4Typography { FontFamily = ["Inter"], FontWeight = "600", FontSize = "1.5rem" },
            H5 = new H5Typography { FontFamily = ["Inter"], FontWeight = "600", FontSize = "1.25rem" },
            H6 = new H6Typography { FontFamily = ["Inter"], FontWeight = "600", FontSize = "1rem" },
            Subtitle2 = new Subtitle2Typography { FontFamily = ["Inter"], FontWeight = "500", FontSize = ".8125rem" },
            Body2 = new Body2Typography { FontFamily = ["Inter"], FontSize = ".8125rem" },
            Caption = new CaptionTypography { FontFamily = ["Inter"], FontSize = ".75rem" },
            Button = new ButtonTypography { FontFamily = ["Inter"], FontWeight = "600", TextTransform = "none" },
        },
        LayoutProperties = new LayoutProperties { DefaultBorderRadius = "8px", DrawerWidthLeft = "240px", AppbarHeight = "56px" },
    };
}

public enum MarginLevel { Negative, Low, Medium, High }

public static class MarginRules
{
    // Limites em % (margin_pct = net_margin_brl / landed_cost_brl × 100)
    public const decimal HighFrom = 50m;
    public const decimal MediumFrom = 25m;

    public static MarginLevel Classify(decimal marginPct) => marginPct switch
    {
        < 0 => MarginLevel.Negative,
        < MediumFrom => MarginLevel.Low,
        < HighFrom => MarginLevel.Medium,
        _ => MarginLevel.High,
    };

    public static Color ToColor(MarginLevel l) => l switch
    {
        MarginLevel.High => Color.Success,
        MarginLevel.Medium => Color.Warning,
        MarginLevel.Low => Color.Error,
        _ => Color.Dark,
    };

    public static string ToHex(MarginLevel l) => l switch
    {
        MarginLevel.High => ChinaMarketTheme.MarginHigh,
        MarginLevel.Medium => ChinaMarketTheme.MarginMedium,
        MarginLevel.Low => ChinaMarketTheme.MarginLow,
        _ => ChinaMarketTheme.MarginNegative,
    };
}
```

Fonte Inter: baixar `Inter-Variable.woff2` para `wwwroot/fonts/` e declarar `@font-face` em `wwwroot/app.css` (`font-display: swap`). Adicionar `.arbi-dense .mud-table-cell { padding: 4px 8px; }` e nada mais.

### 2. Componentes compartilhados (`Components/Shared/`)

```razor
@* Components/Shared/MoneyText.razor *@
@using System.Globalization
<span class="@Class" style="font-variant-numeric: tabular-nums;@(Color is null ? "" : $"color:{Color}")">@Format()</span>

@code {
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    [Parameter, EditorRequired] public decimal? Value { get; set; }
    [Parameter] public string Currency { get; set; } = "BRL";   // BRL | USD | CNY
    [Parameter] public int Decimals { get; set; } = 2;
    [Parameter] public string? Class { get; set; }
    [Parameter] public string? Color { get; set; }
    [Parameter] public string Empty { get; set; } = "—";

    private string Format()
    {
        if (Value is null) return Empty;
        var symbol = Currency switch { "BRL" => "R$", "USD" => "US$", "CNY" => "¥", _ => Currency };
        return $"{symbol} {Value.Value.ToString($"N{Decimals}", PtBr)}";
    }
}
```

```razor
@* Components/Shared/MarginChip.razor *@
@using ChinaMarket.Web.Theme
<MudTooltip Text="@($"Margem líquida: {MarginBrl?.ToString("C2", PtBr)} por unidade")">
    <MudChip T="string" Size="Size.Small" Variant="Variant.Filled" Color="@MarginRules.ToColor(_level)"
             Icon="@Icon" aria-label="@($"Margem {MarginPct:N1} por cento, nível {_level}")">
        @MarginPct.ToString("N1", PtBr)%
    </MudChip>
</MudTooltip>

@code {
    private static readonly System.Globalization.CultureInfo PtBr = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
    [Parameter, EditorRequired] public decimal MarginPct { get; set; }
    [Parameter] public decimal? MarginBrl { get; set; }
    private MarginLevel _level => MarginRules.Classify(MarginPct);
    private string Icon => _level switch
    {
        MarginLevel.High => Icons.Material.Filled.TrendingUp,
        MarginLevel.Medium => Icons.Material.Filled.TrendingFlat,
        _ => Icons.Material.Filled.TrendingDown,
    };
}
```

```razor
@* Components/Shared/PlatformIcon.razor *@
<MudTooltip Text="@Label">
    <MudAvatar Size="Size.Small" Color="@_color" Variant="Variant.Filled" Class="@Class" aria-label="@Label">@_abbr</MudAvatar>
</MudTooltip>

@code {
    [Parameter, EditorRequired] public string Code { get; set; } = "";   // RAKUMART | ALIEXPRESS | MERCADOLIVRE | SHOPEE
    [Parameter] public string? Class { get; set; }
    private string Label => Code switch
    {
        "RAKUMART" => "Rakumart", "ALIEXPRESS" => "AliExpress",
        "MERCADOLIVRE" => "Mercado Livre", "SHOPEE" => "Shopee", _ => Code };
    private string _abbr => Code switch { "RAKUMART" => "RK", "ALIEXPRESS" => "AE", "MERCADOLIVRE" => "ML", "SHOPEE" => "SP", _ => "?" };
    private Color _color => Code switch
    {
        "RAKUMART" => Color.Secondary, "ALIEXPRESS" => Color.Error,
        "MERCADOLIVRE" => Color.Warning, "SHOPEE" => Color.Tertiary, _ => Color.Default };
}
```

```razor
@* Components/Shared/ConfidenceBadge.razor *@
@* Confiança do match (llm_confidence 0–1) + status (auto|confirmed|rejected|review) *@
<MudTooltip Text="@Tooltip">
    <MudBadge Content="@($"{Confidence * 100:N0}%")" Color="@_color" Overlap="true" Bordered="true" Class="mx-2">
        <MudIcon Icon="@_icon" Size="Size.Small" aria-label="@Tooltip" />
    </MudBadge>
</MudTooltip>

@code {
    [Parameter, EditorRequired] public decimal Confidence { get; set; }
    [Parameter, EditorRequired] public string Status { get; set; } = "review";
    private string Tooltip => $"Match {Status} — confiança {Confidence:P0}";
    private Color _color => Status switch
    {
        "confirmed" => Color.Success,
        "rejected" => Color.Error,
        "auto" => Confidence >= 0.90m ? Color.Success : Color.Info,
        _ => Color.Warning,
    };
    private string _icon => Status switch
    {
        "confirmed" => Icons.Material.Filled.VerifiedUser,
        "rejected" => Icons.Material.Filled.Block,
        "auto" => Icons.Material.Filled.AutoAwesome,
        _ => Icons.Material.Filled.HelpOutline,
    };
}
```

```razor
@* Components/Shared/PageHeader.razor *@
<MudStack Row="true" AlignItems="AlignItems.Center" Class="mb-4" Wrap="Wrap.Wrap">
    <div>
        <MudText Typo="Typo.h4">@Title</MudText>
        @if (Subtitle is not null) { <MudText Typo="Typo.body2" Class="mud-text-secondary">@Subtitle</MudText> }
    </div>
    <MudSpacer />
    @Actions
</MudStack>
<MudDivider Class="mb-4" />

@code {
    [Parameter, EditorRequired] public string Title { get; set; } = "";
    [Parameter] public string? Subtitle { get; set; }
    [Parameter] public RenderFragment? Actions { get; set; }
}
```

Adicionar em `Components/_Imports.razor`: `@using ChinaMarket.Web.Components.Shared` e `@using ChinaMarket.Web.Theme`.

### 3. Persistência de preferências (`user_preference`)

Entidade em `ChinaMarket.Core/Entities/UserPreference.cs` (coordenar com `dotnet-core-data`; migration `AddUserPreference`):

```csharp
public sealed class UserPreference
{
    public Guid UserId { get; set; }            // PK, FK app_user
    public bool DarkMode { get; set; }
    public bool Dense { get; set; }
    public string? ExtraJson { get; set; }      // jsonb, reservado (filtros salvos etc.)
    public DateTimeOffset UpdatedAt { get; set; }
}
// Configuration: ToTable("user_preference"); HasKey(x => x.UserId); Property(x => x.ExtraJson).HasColumnType("jsonb");
```

```csharp
// src/ChinaMarket.Web/Services/UserPreferenceService.cs
public sealed record UserPrefs(bool DarkMode, bool Dense);

public sealed class UserPreferenceService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<UserPrefs> GetAsync(Guid userId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var p = await db.UserPreferences.AsNoTracking()
            .Where(x => x.UserId == userId)
            .Select(x => new UserPrefs(x.DarkMode, x.Dense))
            .FirstOrDefaultAsync(ct);
        return p ?? new UserPrefs(false, false);
    }

    public async Task SaveAsync(Guid userId, UserPrefs prefs, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        // upsert sem round-trip extra
        var updated = await db.UserPreferences.Where(x => x.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DarkMode, prefs.DarkMode)
                                      .SetProperty(x => x.Dense, prefs.Dense)
                                      .SetProperty(x => x.UpdatedAt, now), ct);
        if (updated == 0)
        {
            db.UserPreferences.Add(new UserPreference { UserId = userId, DarkMode = prefs.DarkMode, Dense = prefs.Dense, UpdatedAt = now });
            await db.SaveChangesAsync(ct);
        }
    }
}
```

Registrar em `Program.cs`: `builder.Services.AddScoped<UserPreferenceService>();`.

### 4. `MainLayout.razor` — carregar e persistir dark mode

```razor
@inherits LayoutComponentBase
@inject UserPreferenceService Prefs
@inject AuthenticationStateProvider Auth

<MudThemeProvider Theme="ChinaMarketTheme.Default" IsDarkMode="_dark" />
<MudPopoverProvider /> <MudDialogProvider /> <MudSnackbarProvider />
<MudLayout Class="@(_dense ? "arbi-dense" : null)">
    <MudAppBar Elevation="1">
        <MudIconButton Icon="@Icons.Material.Filled.Menu" Color="Color.Inherit" Edge="Edge.Start" OnClick="() => _drawer = !_drawer" aria-label="Abrir menu" />
        <MudText Typo="Typo.h6" Class="ml-2">ChinaMarket</MudText>
        <MudSpacer />
        <MudTooltip Text="@(_dark ? "Tema claro" : "Tema escuro")">
            <MudIconButton Icon="@(_dark ? Icons.Material.Filled.LightMode : Icons.Material.Filled.DarkMode)"
                           Color="Color.Inherit" OnClick="ToggleDarkAsync" aria-label="Alternar tema" />
        </MudTooltip>
    </MudAppBar>
    <MudDrawer @bind-Open="_drawer" ClipMode="DrawerClipMode.Always"><NavMenu /></MudDrawer>
    <MudMainContent><MudContainer MaxWidth="MaxWidth.ExtraExtraLarge" Class="pa-4">@Body</MudContainer></MudMainContent>
</MudLayout>

@code {
    private bool _drawer = true, _dark, _dense;
    private Guid _userId;

    protected override async Task OnInitializedAsync()
    {
        var state = await Auth.GetAuthenticationStateAsync();
        if (Guid.TryParse(state.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out _userId))
        {
            var p = await Prefs.GetAsync(_userId, CancellationToken.None);
            (_dark, _dense) = (p.DarkMode, p.Dense);
        }
    }

    private async Task ToggleDarkAsync()
    {
        _dark = !_dark;                                   // otimista: UI responde imediatamente
        if (_userId != Guid.Empty)
            await Prefs.SaveAsync(_userId, new(_dark, _dense), CancellationToken.None);
    }
}
```

> Observação: na pré-renderização (SSR) o `OnInitializedAsync` roda duas vezes. Como o layout já é `InteractiveServer` via `App.razor` do bootstrap (fase 0), apenas confirme que não há *flash* de tema claro; se houver, desligar `prerender` para o layout (`@rendermode @(new InteractiveServerRenderMode(prerender: false))`).

### 5. Convenções de layout e densidade (documentar no topo de `Components/Shared/README.razor.txt` ou neste spec)

- Toda página começa com `<PageHeader Title=".." Subtitle=".."><Actions>..</Actions></PageHeader>`.
- Grids: `Dense="true"`, `Hover="true"`, `Striped="false"`, `FixedHeader="true"`, `Height="calc(100vh - 260px)"`, `RowsPerPage` padrão 25 (opções 25/50/100).
- Valores monetários sempre via `MoneyText` (alinhados à direita, `tabular-nums`); percentuais via `MarginChip`.
- Espaçamento: `pa-4` no container, `gap-3` entre cards, `MudPaper Elevation="1"` para tiles.
- Ícones: somente `Icons.Material.Filled/Outlined`.
- Cores nunca hard-coded nas páginas: use `Color.*` ou `MarginRules.ToHex`.

## Critérios de aceite (Given/When/Then)

- **Given** usuário autenticado com `user_preference.dark_mode = true`, **When** abre qualquer página, **Then** o `MudThemeProvider` renderiza com `PaletteDark` sem flash perceptível e o ícone do AppBar mostra `LightMode`.
- **Given** usuário sem linha em `user_preference`, **When** clica no toggle de tema, **Then** uma linha é criada (upsert) e, ao recarregar a aba, o tema escuro permanece.
- **Given** `MoneyText Value="1234.5"`, **When** renderiza, **Then** exibe `R$ 1.234,50`; com `Currency="USD"` exibe `US$ 1.234,50`; com `Value=null` exibe `—`.
- **Given** `MarginChip MarginPct="62"`, **Then** cor `Success` e ícone `TrendingUp`; com `24.9` cor `Error`; com `-3` cor `Dark`.
- **Given** `ConfidenceBadge Confidence="0.95" Status="auto"`, **Then** badge verde com texto `95%`; `Status="review"` → âmbar.
- **Given** `PlatformIcon Code="MERCADOLIVRE"`, **Then** avatar `ML` com tooltip "Mercado Livre" e `aria-label`.
- **Given** fonte Inter ausente no cache do navegador, **Then** é servida de `wwwroot/fonts/` (nenhuma requisição externa a CDN).

## Testes

- bUnit (`tests/ChinaMarket.UnitTests/Web/Shared/*Tests.cs`, `[Trait("Category","Web")]`): `MoneyTextTests` (pt-BR, moedas, nulo), `MarginChipTests` (4 níveis → classe CSS `mud-chip-color-success|warning|error|dark`), `ConfidenceBadgeTests`, `PlatformIconTests`, `PageHeaderTests` (renderiza `Actions`).
- `MarginRulesTests` (xUnit puro): limites 25/50 inclusivos.
- `UserPreferenceServiceTests` com Testcontainers Postgres: `GetAsync` sem linha retorna padrão; `SaveAsync` duas vezes → 1 linha (upsert).
- Detalhes de harness bUnit no spec 04-08.

## Definition of Done

- [ ] `Theme/ChinaMarketTheme.cs` com paletas, tipografia Inter e `MarginRules`; fonte local em `wwwroot/fonts/`.
- [ ] Cinco componentes em `Components/Shared/` com `aria-label`/tooltip e parâmetros `EditorRequired`.
- [ ] Entidade `UserPreference`, configuration snake_case, migration `AddUserPreference` aplicada.
- [ ] `UserPreferenceService` registrado em `Program.cs`; `MainLayout` carrega e persiste dark mode.
- [ ] `_Imports.razor` atualizado; nenhuma página usa cor hex direta.
- [ ] Testes bUnit e Testcontainers verdes: `dotnet test --filter Category=Web`.
- [ ] `dotnet build -warnaserror` verde; smoke `dotnet run` abre a Home em claro e escuro sem erro no console.

## Riscos e observações

- **Pré-renderização e dupla inicialização**: `OnInitializedAsync` do layout roda no SSR e de novo no circuito; a leitura de preferências é barata (1 query por PK) mas não deve produzir efeitos colaterais. Nunca gravar no `OnInitializedAsync`.
- **Ciclo de vida do circuito**: o layout vive enquanto a aba estiver aberta; não guardar `DbContext` nem entidades em campos — apenas `bool`s e o `Guid` do usuário.
- **`StateHasChanged` fora do sync context**: o toggle é acionado por evento de UI (já no sync context), então não precisa de `InvokeAsync`. Se no futuro o tema for alterado por evento externo, encapsular em `InvokeAsync`.
- **Tipografia MudBlazor 8.x**: os tipos `DefaultTypography`/`H4Typography` são específicos da v8; se o projeto estiver em 7.x, usar `Default`/`H4` (classe `Default`). Confirmar a versão no `.csproj` antes de compilar.
- **Acessibilidade de cor**: verde/âmbar/vermelho acompanhados de ícone e texto numérico, nunca só cor.
