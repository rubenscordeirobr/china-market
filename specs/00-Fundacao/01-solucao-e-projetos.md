# 01 — Solução .NET, projetos e gerenciamento central de pacotes

| Campo | Valor |
|---|---|
| Fase | 00 — Fundação |
| Agente | devops-infra |
| Depende de | — |
| Estimativa | 0,5d |
| Status | done |

## Objetivo

Criar o esqueleto completo da solução `ChinaMarket.slnx` com os 7 projetos de `src/` e os 2 de `tests/` descritos na arquitetura §1.2, com build único (`dotnet build`) verde, `TreatWarningsAsErrors`, `Nullable` e `ImplicitUsings` habilitados globalmente, e **Central Package Management** (`Directory.Packages.props`) contendo todas as versões de pacotes que as fases seguintes vão usar — de modo que nenhum outro spec precise decidir versão.

## Contexto (trechos da arquitetura relevantes)

- §1.2 *Estrutura da Solução (.NET) — simplificada*: `ChinaMarket.Core` é a única dependência compartilhada entre Web e Workers (entidades, `AppDbContext`, mensagens). Os projetos `Domain/Application/Infrastructure/Api` **não existem** (ADR #7 e #9).
- §1.1: Web é Blazor Web App Interactive Server com MudBlazor; Workers são Worker Services com Playwright; `ChinaMarket.Matching` é usado por Web e Worker; `ChinaMarket.Scraping.Core` é usado pelos 3 workers.
- §6.1: pacotes de UI — MudBlazor 8.x, Blazor-ApexCharts 3.x, FluentValidation 11.x.
- ADR #1/#2/#3: PostgreSQL + pgvector + Timescale, RabbitMQ + MassTransit, `Microsoft.Extensions.AI`.
- Agente `dotnet-core-data`: ".NET 10, C# 14, `Nullable` e `ImplicitUsings` habilitados, `TreatWarningsAsErrors`".

## Escopo — dentro / fora

**Dentro**
- `ChinaMarket.slnx`, 9 projetos, `Directory.Build.props`, `Directory.Packages.props`, `global.json`, `.gitignore`, `.editorconfig`, `README.md` mínimo na raiz.
- Grafo de referências entre projetos (abaixo).
- Arquivo `Class1.cs` removido de todos os projetos; cada projeto compila vazio.

**Fora**
- Qualquer código de domínio (spec 00-03), `Program.cs` do Web (00-04), Dockerfiles (00-02), CI (00-07).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Fixar o SDK

`/global.json`
```json
{
  "sdk": { "version": "10.0.100", "rollForward": "latestFeature" }
}
```

### 2. Criar solução e projetos

```bash
mkdir -p chinamarket && cd chinamarket
dotnet new sln --format slnx -n ChinaMarket
dotnet new classlib  -n ChinaMarket.Core               -o src/ChinaMarket.Core               -f net10.0
dotnet new classlib  -n ChinaMarket.Matching           -o src/ChinaMarket.Matching           -f net10.0
dotnet new classlib  -n ChinaMarket.Scraping.Core      -o src/ChinaMarket.Scraping.Core      -f net10.0
dotnet new blazor    -n ChinaMarket.Web                -o src/ChinaMarket.Web                -f net10.0 --interactivity Server --auth Individual --empty   # o template 10.0 gera Identity com SQLite: será substituído por PostgreSQL 17 no 00-05
dotnet new worker    -n ChinaMarket.Worker.Supplier    -o src/ChinaMarket.Worker.Supplier    -f net10.0
dotnet new worker    -n ChinaMarket.Worker.Marketplace -o src/ChinaMarket.Worker.Marketplace -f net10.0
dotnet new worker    -n ChinaMarket.Worker.Purchase    -o src/ChinaMarket.Worker.Purchase    -f net10.0
dotnet new xunit     -n ChinaMarket.UnitTests          -o tests/ChinaMarket.UnitTests        -f net10.0
dotnet new xunit     -n ChinaMarket.ScraperTests       -o tests/ChinaMarket.ScraperTests     -f net10.0
dotnet sln add $(find src tests -name "*.csproj")
find src tests -name "Class1.cs" -delete
```

> `--auth Individual` no template Blazor gera Identity com SQLite; o spec 00-05 substitui por Postgres no `AppDbContext`. Remova `Data/ApplicationDbContext.cs`, `Data/Migrations/` e `app.db` gerados pelo template.

### 3. `Directory.Build.props` (raiz)

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <LangVersion>14</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <WarningsNotAsErrors>CS1591;NU1901;NU1902;NU1903</WarningsNotAsErrors>
    <AnalysisLevel>latest-recommended</AnalysisLevel>
    <EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>
    <InvariantGlobalization>false</InvariantGlobalization>
    <SatelliteResourceLanguages>pt-BR;en</SatelliteResourceLanguages>
    <Authors>ChinaMarket</Authors>
    <Product>ChinaMarket — Arbitragem China → Brasil</Product>
  </PropertyGroup>

  <!-- Projetos de teste: sem warnaserror em CS1591 e com IsTestProject -->
  <PropertyGroup Condition="$(MSBuildProjectName.EndsWith('Tests'))">
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
    <NoWarn>$(NoWarn);CA1707;CA2007</NoWarn>
  </PropertyGroup>
</Project>
```

### 4. `Directory.Packages.props` — Central Package Management

```xml
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
  </PropertyGroup>
  <ItemGroup>
    <!-- EF Core / PostgreSQL -->
    <PackageVersion Include="Microsoft.EntityFrameworkCore" Version="10.0.0" />
    <PackageVersion Include="Microsoft.EntityFrameworkCore.Design" Version="10.0.0" />
    <PackageVersion Include="Microsoft.EntityFrameworkCore.Relational" Version="10.0.0" />
    <PackageVersion Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="10.0.0" />
    <PackageVersion Include="Npgsql" Version="10.0.0" />
    <PackageVersion Include="Pgvector" Version="0.3.1" />
    <PackageVersion Include="Pgvector.EntityFrameworkCore" Version="0.2.2" />
    <PackageVersion Include="EFCore.NamingConventions" Version="10.0.0" />
    <PackageVersion Include="Microsoft.AspNetCore.Identity.EntityFrameworkCore" Version="10.0.0" />

    <!-- Mensageria / cache / jobs -->
    <PackageVersion Include="MassTransit" Version="8.3.4" />
    <PackageVersion Include="MassTransit.RabbitMQ" Version="8.3.4" />
    <PackageVersion Include="StackExchange.Redis" Version="2.8.16" />
    <PackageVersion Include="Microsoft.Extensions.Caching.StackExchangeRedis" Version="10.0.0" />
    <PackageVersion Include="Hangfire.Core" Version="1.8.17" />
    <PackageVersion Include="Hangfire.AspNetCore" Version="1.8.17" />
    <PackageVersion Include="Hangfire.PostgreSql" Version="1.20.10" />

    <!-- UI -->
    <PackageVersion Include="MudBlazor" Version="8.2.0" />
    <PackageVersion Include="Blazor-ApexCharts" Version="3.4.0" />
    <PackageVersion Include="FluentValidation" Version="11.11.0" />
    <PackageVersion Include="FluentValidation.DependencyInjectionExtensions" Version="11.11.0" />
    <PackageVersion Include="Microsoft.AspNetCore.SignalR.StackExchangeRedis" Version="10.0.0" />

    <!-- Scraping -->
    <PackageVersion Include="Microsoft.Playwright" Version="1.49.0" />

    <!-- IA -->
    <PackageVersion Include="Microsoft.Extensions.AI" Version="10.0.0" />
    <PackageVersion Include="Microsoft.Extensions.AI.Abstractions" Version="10.0.0" />
    <PackageVersion Include="Microsoft.Extensions.AI.OpenAI" Version="10.0.0" />

    <!-- Resiliência -->
    <PackageVersion Include="Polly" Version="8.5.0" />
    <PackageVersion Include="Polly.Extensions" Version="8.5.0" />
    <PackageVersion Include="Microsoft.Extensions.Http.Resilience" Version="10.0.0" />

    <!-- Hosting / config -->
    <PackageVersion Include="Microsoft.Extensions.Hosting" Version="10.0.0" />
    <PackageVersion Include="Microsoft.Extensions.Http" Version="10.0.0" />
    <PackageVersion Include="Microsoft.Extensions.Options.ConfigurationExtensions" Version="10.0.0" />

    <!-- Observabilidade -->
    <PackageVersion Include="Serilog.AspNetCore" Version="9.0.0" />
    <PackageVersion Include="Serilog.Extensions.Hosting" Version="9.0.0" />
    <PackageVersion Include="Serilog.Sinks.Console" Version="6.0.0" />
    <PackageVersion Include="Serilog.Sinks.Seq" Version="9.0.0" />
    <PackageVersion Include="Serilog.Enrichers.Environment" Version="3.0.1" />
    <PackageVersion Include="OpenTelemetry" Version="1.11.0" />
    <PackageVersion Include="OpenTelemetry.Extensions.Hosting" Version="1.11.0" />
    <PackageVersion Include="OpenTelemetry.Exporter.OpenTelemetryProtocol" Version="1.11.0" />
    <PackageVersion Include="OpenTelemetry.Instrumentation.AspNetCore" Version="1.10.1" />
    <PackageVersion Include="OpenTelemetry.Instrumentation.Http" Version="1.10.0" />
    <PackageVersion Include="OpenTelemetry.Instrumentation.Runtime" Version="1.10.0" />
    <PackageVersion Include="Npgsql.OpenTelemetry" Version="10.0.0" />
    <PackageVersion Include="AspNetCore.HealthChecks.NpgSql" Version="9.0.0" />
    <PackageVersion Include="AspNetCore.HealthChecks.Redis" Version="9.0.0" />
    <PackageVersion Include="AspNetCore.HealthChecks.Rabbitmq" Version="9.0.0" />
    <PackageVersion Include="AspNetCore.HealthChecks.Hangfire" Version="9.0.0" />

    <!-- Testes -->
    <PackageVersion Include="Microsoft.NET.Test.Sdk" Version="17.12.0" />
    <PackageVersion Include="xunit" Version="2.9.3" />
    <PackageVersion Include="xunit.runner.visualstudio" Version="3.0.1" />
    <PackageVersion Include="coverlet.collector" Version="6.0.2" />
    <PackageVersion Include="FluentAssertions" Version="7.0.0" />
    <PackageVersion Include="NSubstitute" Version="5.3.0" />
    <PackageVersion Include="Testcontainers" Version="4.1.0" />
    <PackageVersion Include="Testcontainers.PostgreSql" Version="4.1.0" />
    <PackageVersion Include="Testcontainers.Redis" Version="4.1.0" />
    <PackageVersion Include="Testcontainers.RabbitMq" Version="4.1.0" />
    <PackageVersion Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.0" />
    <PackageVersion Include="bunit" Version="1.38.5" />
  </ItemGroup>
</Project>
```

> FluentAssertions fixado em 7.x (última versão Apache 2.0; a 8.x mudou de licença). Caso o restore falhe para `Microsoft.Extensions.AI` preview, use a versão estável mais recente listada no NuGet — apenas atualize este arquivo, nunca um `.csproj`.

### 5. Referências entre projetos e pacotes por projeto

| Projeto | `ProjectReference` | `PackageReference` (sem versão — vem do CPM) |
|---|---|---|
| `ChinaMarket.Core` | — | Microsoft.EntityFrameworkCore, Npgsql.EntityFrameworkCore.PostgreSQL, Pgvector.EntityFrameworkCore, EFCore.NamingConventions, Microsoft.AspNetCore.Identity.EntityFrameworkCore, MassTransit.RabbitMQ, StackExchange.Redis, Microsoft.Extensions.Hosting, Polly, Microsoft.Extensions.Http |
| `ChinaMarket.Matching` | Core | Microsoft.Extensions.AI, Microsoft.Extensions.AI.OpenAI, Microsoft.Extensions.Caching.StackExchangeRedis |
| `ChinaMarket.Scraping.Core` | Core | Microsoft.Playwright, Polly, StackExchange.Redis |
| `ChinaMarket.Web` | Core, Matching | MudBlazor, Blazor-ApexCharts, FluentValidation.DependencyInjectionExtensions, Hangfire.AspNetCore, Hangfire.PostgreSql, Serilog.AspNetCore, Serilog.Sinks.Seq, OpenTelemetry.* (Hosting, OTLP, AspNetCore, Http, Runtime), Npgsql.OpenTelemetry, AspNetCore.HealthChecks.* , Microsoft.EntityFrameworkCore.Design |
| `ChinaMarket.Worker.Supplier` | Scraping.Core, Matching | Serilog.Extensions.Hosting, Serilog.Sinks.Seq, Serilog.Sinks.Console, OpenTelemetry.Extensions.Hosting, OpenTelemetry.Exporter.OpenTelemetryProtocol |
| `ChinaMarket.Worker.Marketplace` | Scraping.Core | idem Supplier |
| `ChinaMarket.Worker.Purchase` | Scraping.Core | idem Supplier |
| `ChinaMarket.UnitTests` | Core, Matching, Web | xunit, xunit.runner.visualstudio, Microsoft.NET.Test.Sdk, FluentAssertions, NSubstitute, Testcontainers.PostgreSql, bunit, coverlet.collector |
| `ChinaMarket.ScraperTests` | Scraping.Core, Worker.Supplier, Worker.Marketplace | xunit, xunit.runner.visualstudio, Microsoft.NET.Test.Sdk, FluentAssertions, Microsoft.Playwright, coverlet.collector |

Exemplo de `.csproj` resultante — `src/ChinaMarket.Core/ChinaMarket.Core.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <RootNamespace>ChinaMarket.Core</RootNamespace>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.EntityFrameworkCore" />
    <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" />
    <PackageReference Include="Pgvector.EntityFrameworkCore" />
    <PackageReference Include="EFCore.NamingConventions" />
    <PackageReference Include="Microsoft.AspNetCore.Identity.EntityFrameworkCore" />
    <PackageReference Include="MassTransit.RabbitMQ" />
    <PackageReference Include="StackExchange.Redis" />
    <PackageReference Include="Microsoft.Extensions.Hosting" />
    <PackageReference Include="Microsoft.Extensions.Http" />
    <PackageReference Include="Polly" />
  </ItemGroup>
</Project>
```

Comandos de referência:
```bash
dotnet add src/ChinaMarket.Matching reference src/ChinaMarket.Core
dotnet add src/ChinaMarket.Scraping.Core reference src/ChinaMarket.Core
dotnet add src/ChinaMarket.Web reference src/ChinaMarket.Core src/ChinaMarket.Matching
for w in Supplier Marketplace Purchase; do dotnet add src/ChinaMarket.Worker.$w reference src/ChinaMarket.Scraping.Core; done
dotnet add src/ChinaMarket.Worker.Supplier reference src/ChinaMarket.Matching
dotnet add tests/ChinaMarket.UnitTests reference src/ChinaMarket.Core src/ChinaMarket.Matching src/ChinaMarket.Web
dotnet add tests/ChinaMarket.ScraperTests reference src/ChinaMarket.Scraping.Core src/ChinaMarket.Worker.Supplier src/ChinaMarket.Worker.Marketplace
```

Para os projetos Worker, o `.csproj` deve ter `<OutputType>Exe</OutputType>` e `<UserSecretsId>` (gerado com `dotnet user-secrets init`).

### 6. `.editorconfig` (raiz)

```ini
root = true

[*]
charset = utf-8
end_of_line = lf
insert_final_newline = true
indent_style = space
indent_size = 4
trim_trailing_whitespace = true

[*.{json,yml,yaml,props,targets,csproj,razor,md}]
indent_size = 2

[*.cs]
dotnet_sort_system_directives_first = true
csharp_style_namespace_declarations = file_scoped:error
csharp_prefer_braces = when_multiline:suggestion
csharp_style_var_for_built_in_types = true:suggestion
csharp_style_var_when_type_is_apparent = true:suggestion
csharp_style_prefer_primary_constructors = true:suggestion
dotnet_style_require_accessibility_modifiers = always:error
dotnet_diagnostic.CA1848.severity = none   # LoggerMessage delegates — não exigido
dotnet_diagnostic.CA1031.severity = none   # catch genérico permitido em workers
dotnet_diagnostic.CA2007.severity = none   # ConfigureAwait não necessário em ASP.NET/Worker
dotnet_diagnostic.CA1062.severity = none
dotnet_diagnostic.IDE0290.severity = suggestion
```

### 7. `.gitignore`

Usar `dotnet new gitignore` e acrescentar:
```
.env
*.db
app.db*
/playwright-report/
/test-results/
**/storage-state/
**/traces/*.zip
**/screenshots/
.idea/
```

### 8. README raiz (mínimo)

`/README.md` com: nome do projeto, link para `docs/arquitetura.md`, pré-requisitos (SDK 10.0.1xx, Docker), `docker compose --profile infra up -d`, `dotnet build`, `dotnet test`. Nota: Blazor Server em produção exige 1 réplica ou sticky session (§7).

## Critérios de aceite (Given/When/Then)

1. **Given** clone limpo, **When** `dotnet restore && dotnet build -c Release`, **Then** exit code 0 e zero warnings.
2. **Given** qualquer `.csproj`, **When** inspecionado, **Then** nenhum `PackageReference` possui atributo `Version` (tudo no CPM).
3. **Given** `dotnet sln ChinaMarket.slnx list`, **When** executado, **Then** lista exatamente 9 projetos nos caminhos de §1.2.
4. **Given** `ChinaMarket.Core`, **When** verificado o grafo, **Then** não referencia nenhum outro projeto da solução.
5. **Given** um arquivo C# com `namespace X { }` (bloco), **When** `dotnet build`, **Then** falha por `csharp_style_namespace_declarations = file_scoped:error`.
6. **Given** `dotnet test`, **When** executado nos 2 projetos de teste vazios, **Then** passa (0 testes, sem erro).

## Testes

- Nenhum teste de código neste spec. Validação é `dotnet build -warnaserror` e `dotnet test`.
- Adicionar em `tests/ChinaMarket.UnitTests/Architecture/ProjectGraphTests.cs` um teste de guarda (executado nas fases seguintes):

```csharp
using System.Reflection;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.UnitTests.Architecture;

public sealed class ProjectGraphTests
{
    [Fact]
    public void Core_nao_deve_referenciar_Web_nem_Workers()
    {
        var core = typeof(ChinaMarket.Core.AssemblyMarker).Assembly;
        core.GetReferencedAssemblies().Select(a => a.Name)
            .Should().NotContain(n => n!.StartsWith("ChinaMarket.Web") || n.StartsWith("ChinaMarket.Worker"));
    }
}
```
(`AssemblyMarker` é uma classe `public static class AssemblyMarker;` vazia em `src/ChinaMarket.Core/AssemblyMarker.cs`.)

## Definition of Done (checklist)

- [ ] `ChinaMarket.slnx` com 9 projetos nos caminhos de §1.2
- [ ] `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `.editorconfig`, `.gitignore`, `README.md` na raiz
- [ ] Todas as versões de pacote listadas na tabela acima presentes no CPM
- [ ] Grafo de referências conforme tabela; `Core` sem dependência interna
- [ ] `dotnet build -c Release` sem warnings; `dotnet test` verde
- [ ] Artefatos do template (`Class1.cs`, `ApplicationDbContext`, `app.db`, migrations SQLite) removidos
- [ ] `ProjectGraphTests` criado e passando

## Riscos e observações

- **Versões preview** (`Microsoft.Extensions.AI`): podem exigir `<NoWarn>NU5104</NoWarn>`; se instável, fixar a última GA. Só o CPM muda.
- **`TreatWarningsAsErrors` + analisadores**: templates geram código com warnings (ex.: `CA1812`). Corrigir o código, não desligar o analisador, exceto os já listados no `.editorconfig`.
- **Playwright**: o pacote adiciona target de build que copia `.playwright/`; não executar `playwright install` neste spec (fica para 00-02 via imagem Docker).
- **MudBlazor 8 vs 7**: API de `MudDataGrid` mudou; todas as fases usam 8.x, não copiar exemplos antigos.
