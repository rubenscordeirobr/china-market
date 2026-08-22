# 04-06 — Página de Operações (`/operacoes`)

| Campo | Valor |
|---|---|
| Fase | 04 — Dashboard |
| Agente | blazor-mudblazor-ui |
| Depende de | 04-01 (tema), 04-05 (padrão de broadcaster/listener Redis), 01-* (`scrape_job`, `scrape_run`, `proxy`, heartbeat dos workers em Redis), 00-* (Hangfire embutido + `HangfireAuthorizationFilter`) |
| Estimativa | 2,5d |
| Status | todo |

## Objetivo

Painel operacional: saúde dos workers (heartbeat em Redis), últimas `scrape_run`, taxa de bloqueio por proxy, tabela de proxies com `health_score`, botão **Rodar agora** por `scrape_job` (enfileira via Hangfire `BackgroundJob.Enqueue`), link para `/hangfire`, e atualização em tempo real de execuções via `ScrapeRunUpdated` (mesmo padrão do 04-05, com `ScrapeProgressBroadcaster`).

## Contexto (trechos da arquitetura relevantes)

- §6 tela 5: "saúde dos scrapers, proxies, taxa de bloqueio, últimas execuções (Hangfire dashboard embutido)". §6.1 mapa: `MudSimpleTable` de `scrape_run`, `MudProgressCircular` por worker, `MudChipSet` de saúde de proxies, link `/hangfire`.
- §6.1 serviços: `ScrapeOpsService` com `RunJobNowAsync(jobId)`, `GetRecentRunsAsync()`, `GetProxyHealthAsync()`; `ScrapeHub`: `ScrapeRunUpdated(runId, itemsFound, blocks)` → aqui como evento em processo via Redis Pub/Sub (§1).
- §1.1: Hangfire "agenda varreduras (fornecedores a cada 6h, marketplaces a cada 12h, câmbio a cada 15 min)" e publica `ScrapeRequested` na fila.
- §2.2: `scrape_job(job_type, platform_id, category_id, cron, params, enabled)`, `scrape_run(status, items_found, items_failed, blocks_detected, started_at, finished_at, error)`, `proxy(host, port, type, country, health_score, last_used_at, banned_until)`.
- §5.3 métricas: `scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`.

## Escopo

**Dentro**
- `Services/ScrapeOpsService.cs` (`GetWorkerHealthAsync`, `GetJobsAsync`, `GetRecentRunsAsync`, `GetProxyHealthAsync`, `GetBlockRateByProxyAsync`, `RunJobNowAsync`).
- `Services/Realtime/ScrapeProgressBroadcaster.cs` + extensão do `RedisProgressListener` para o canal `chinamarket:scrape-progress`.
- `Components/Pages/Operations.razor`; componente `Components/Shared/WorkerHealthTile.razor`.
- Convenção de heartbeat: workers gravam `SET hb:{workerName} {json} EX 90` a cada 30 s (contrato documentado aqui; implementado pelo `playwright-scraper` na Fase 1 — se não existir, abrir tarefa).

**Fora**
- Edição de cron/`scrape_job` (Fase 6).
- Gráficos históricos de métricas (Grafana cobre).
- Quarentena manual de proxy (Fase 6).

## Tarefas

### 1. DTOs e serviço — `Services/ScrapeOpsService.cs`

```csharp
public sealed record WorkerHealth(string Name, bool Alive, DateTimeOffset? LastBeat, string? Host, int? ActiveSessions, string? CurrentJob);
public sealed record ScrapeJobRow(int Id, string JobType, string Platform, string? Category, string Cron, bool Enabled, DateTimeOffset? LastStartedAt, string? LastStatus);
public sealed record ScrapeRunRow(long Id, int JobId, string JobType, string Platform, string Status, int ItemsFound, int ItemsFailed, int BlocksDetected,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string? Error);
public sealed record ProxyRow(int Id, string Host, int Port, string Type, string Country, int HealthScore, DateTimeOffset? LastUsedAt, DateTimeOffset? BannedUntil);
public sealed record ProxyBlockRate(int ProxyId, string Host, int Requests, int Blocks, decimal BlockRatePct);

public sealed class ScrapeOpsService(IDbContextFactory<AppDbContext> factory, IConnectionMultiplexer redis, IBackgroundJobClient jobs, ILogger<ScrapeOpsService> log)
{
    private static readonly string[] KnownWorkers = ["supplier-rakumart", "supplier-aliexpress", "marketplace-ml", "marketplace-shopee", "purchase"];

    public async Task<IReadOnlyList<WorkerHealth>> GetWorkerHealthAsync(CancellationToken ct)
    {
        var db = redis.GetDatabase();
        var keys = KnownWorkers.Select(w => (RedisKey)$"hb:{w}").ToArray();
        var values = await db.StringGetAsync(keys);                          // 1 round-trip (MGET)
        var list = new List<WorkerHealth>(KnownWorkers.Length);
        for (var i = 0; i < KnownWorkers.Length; i++)
        {
            if (values[i].IsNullOrEmpty) { list.Add(new(KnownWorkers[i], false, null, null, null, null)); continue; }
            var hb = JsonSerializer.Deserialize<HeartbeatPayload>(values[i]!, JsonDefaults.Web)!;
            list.Add(new(KnownWorkers[i], DateTimeOffset.UtcNow - hb.At < TimeSpan.FromSeconds(90), hb.At, hb.Host, hb.ActiveSessions, hb.CurrentJob));
        }
        return list;
    }
    private sealed record HeartbeatPayload(DateTimeOffset At, string Host, int ActiveSessions, string? CurrentJob);

    public async Task<IReadOnlyList<ScrapeJobRow>> GetJobsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ScrapeJobs.AsNoTracking().OrderBy(j => j.Platform.Code).ThenBy(j => j.JobType)
            .Select(j => new ScrapeJobRow(j.Id, j.JobType, j.Platform.Code, j.Category != null ? j.Category.Name : null, j.Cron, j.Enabled,
                j.Runs.OrderByDescending(r => r.StartedAt).Select(r => (DateTimeOffset?)r.StartedAt).FirstOrDefault(),
                j.Runs.OrderByDescending(r => r.StartedAt).Select(r => r.Status).FirstOrDefault()))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ScrapeRunRow>> GetRecentRunsAsync(int take, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ScrapeRuns.AsNoTracking().OrderByDescending(r => r.StartedAt).Take(take)
            .Select(r => new ScrapeRunRow(r.Id, r.ScrapeJobId, r.Job.JobType, r.Job.Platform.Code, r.Status, r.ItemsFound, r.ItemsFailed, r.BlocksDetected,
                r.StartedAt, r.FinishedAt, r.Error)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ProxyRow>> GetProxyHealthAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Proxies.AsNoTracking().OrderBy(p => p.HealthScore).ThenBy(p => p.Host)
            .Select(p => new ProxyRow(p.Id, p.Host, p.Port, p.Type, p.Country, p.HealthScore, p.LastUsedAt, p.BannedUntil)).ToListAsync(ct);
    }

    // Taxa de bloqueio nas últimas 24h: contadores mantidos pelos workers em Redis (HINCRBY proxy:stats:{id} requests|blocks, EX 24h)
    public async Task<IReadOnlyList<ProxyBlockRate>> GetBlockRateByProxyAsync(IReadOnlyList<ProxyRow> proxies, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        var batch = db.CreateBatch();
        var tasks = proxies.Select(p => (p, t: batch.HashGetAllAsync($"proxy:stats:{p.Id}"))).ToList();
        batch.Execute();
        var result = new List<ProxyBlockRate>(proxies.Count);
        foreach (var (p, t) in tasks)
        {
            var h = (await t).ToDictionary(e => (string)e.Name!, e => (int)e.Value);
            var req = h.GetValueOrDefault("requests"); var blk = h.GetValueOrDefault("blocks");
            result.Add(new(p.Id, p.Host, req, blk, req == 0 ? 0 : Math.Round(100m * blk / req, 1)));
        }
        return result.OrderByDescending(r => r.BlockRatePct).ToList();
    }

    public async Task<string> RunJobNowAsync(int jobId, Guid userId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var exists = await db.ScrapeJobs.AsNoTracking().AnyAsync(j => j.Id == jobId && j.Enabled, ct);
        if (!exists) throw new DomainException("Job inexistente ou desabilitado.");
        // Mesmo método que o Hangfire recorrente usa (Fase 0/1): ScrapeScheduler.DispatchAsync publica ScrapeRequested na fila
        var hangfireId = jobs.Enqueue<ScrapeScheduler>(s => s.DispatchAsync(jobId, $"manual:{userId:N}", CancellationToken.None));
        log.LogInformation("Job {JobId} enfileirado manualmente por {User} (hangfire {HangfireId})", jobId, userId, hangfireId);
        return hangfireId;
    }
}
```

### 2. Broadcaster de scrape e canal Redis

```csharp
// ChinaMarket.Core/Messaging/ScrapeRunUpdated.cs (Fase 0/1; referência)
public sealed record ScrapeRunUpdated(long RunId, int JobId, string Status, int ItemsFound, int ItemsFailed, int BlocksDetected, DateTimeOffset At);

// Services/Realtime/ScrapeProgressBroadcaster.cs — mesma forma do OrderProgressBroadcaster (evento Func<ScrapeRunUpdated, Task>, snapshot, engole ObjectDisposedException)
```

Generalizar: extrair `ProgressBroadcaster<T>` genérico em `Services/Realtime/ProgressBroadcaster.cs` e registrar `AddSingleton<ProgressBroadcaster<OrderStepChanged>>()` e `AddSingleton<ProgressBroadcaster<ScrapeRunUpdated>>()`; `OrderProgressBroadcaster` vira alias (`sealed class OrderProgressBroadcaster : ProgressBroadcaster<OrderStepChanged>`) para manter o nome citado na arquitetura. `RedisProgressListener` assina os dois canais (`chinamarket:order-progress`, `chinamarket:scrape-progress`).

### 3. `Components/Shared/WorkerHealthTile.razor`

```razor
<MudPaper Elevation="1" Class="pa-3" Style="min-width:180px">
    <MudStack Row="true" AlignItems="AlignItems.Center" Spacing="2">
        <MudProgressCircular Color="@(Health.Alive ? Color.Success : Color.Error)" Indeterminate="@Health.Alive" Value="100" Size="Size.Small" aria-label="@(Health.Alive ? "ativo" : "inativo")" />
        <div>
            <MudText Typo="Typo.subtitle2">@Health.Name</MudText>
            <MudText Typo="Typo.caption" Class="mud-text-secondary">
                @if (Health.Alive) { <text>@Health.Host · @Health.ActiveSessions sessão(ões)</text> }
                else if (Health.LastBeat is { } b) { <text>sem sinal desde @b.ToLocalTime().ToString("HH:mm")</text> }
                else { <text>nunca visto</text> }
            </MudText>
            @if (Health.CurrentJob is not null) { <MudText Typo="Typo.caption">▶ @Health.CurrentJob</MudText> }
        </div>
    </MudStack>
</MudPaper>
@code { [Parameter, EditorRequired] public WorkerHealth Health { get; set; } = default!; }
```

### 4. `Components/Pages/Operations.razor`

```razor
@page "/operacoes"
@rendermode InteractiveServer
@attribute [Authorize(Roles = "admin,ops")]
@inject ScrapeOpsService Ops
@inject ProgressBroadcaster<ScrapeRunUpdated> Progress
@inject ISnackbar Snackbar
@inject AuthenticationStateProvider Auth
@implements IAsyncDisposable

<PageTitle>Operações — ChinaMarket</PageTitle>
<PageHeader Title="Operações" Subtitle="Saúde dos workers, execuções de scraping e proxies">
    <Actions>
        <MudButton Href="/hangfire" Target="_blank" Variant="Variant.Outlined" EndIcon="@Icons.Material.Filled.OpenInNew">Hangfire</MudButton>
        <MudButton Variant="Variant.Outlined" StartIcon="@Icons.Material.Filled.Refresh" OnClick="RefreshAsync" Disabled="_loading">Atualizar</MudButton>
    </Actions>
</PageHeader>

<MudText Typo="Typo.h6" Class="mb-2">Workers</MudText>
<MudStack Row="true" Wrap="Wrap.Wrap" Spacing="2" Class="mb-4">
    @foreach (var w in _workers) { <WorkerHealthTile Health="w" /> }
</MudStack>

<MudGrid>
    <MudItem xs="12" lg="7">
        <MudPaper Elevation="1" Class="pa-3 mb-3">
            <MudText Typo="Typo.h6" Class="mb-2">Jobs agendados</MudText>
            <MudSimpleTable Dense="true" Hover="true" Elevation="0">
                <thead><tr><th>Job</th><th>Plataforma</th><th>Categoria</th><th>Cron</th><th>Última execução</th><th></th></tr></thead>
                <tbody>
                @foreach (var j in _jobs)
                {
                    <tr>
                        <td>@j.JobType @if (!j.Enabled) { <MudChip T="string" Size="Size.Small" Color="Color.Default">desabilitado</MudChip> }</td>
                        <td><PlatformIcon Code="@j.Platform" /></td>
                        <td>@(j.Category ?? "—")</td>
                        <td><code>@j.Cron</code></td>
                        <td>@if (j.LastStartedAt is { } s) { <span>@s.ToLocalTime().ToString("dd/MM HH:mm") · @RunStatusChip(j.LastStatus)</span> } else { <span>—</span> }</td>
                        <td class="text-right">
                            <MudButton Size="Size.Small" Variant="Variant.Filled" Color="Color.Primary" StartIcon="@Icons.Material.Filled.PlayArrow"
                                       Disabled="@(!j.Enabled || _runningJob == j.Id)" OnClick="() => RunNowAsync(j)">Rodar agora</MudButton>
                        </td>
                    </tr>
                }
                </tbody>
            </MudSimpleTable>
        </MudPaper>

        <MudPaper Elevation="1" Class="pa-3">
            <MudText Typo="Typo.h6" Class="mb-2">Últimas execuções
                <MudChip T="string" Size="Size.Small" Variant="Variant.Text" Color="Color.Success" Icon="@Icons.Material.Filled.Circle">ao vivo</MudChip>
            </MudText>
            <MudSimpleTable Dense="true" Hover="true" Elevation="0" FixedHeader="true" Style="max-height:420px">
                <thead><tr><th>Início</th><th>Job</th><th>Plataforma</th><th>Status</th><th class="text-right">Itens</th><th class="text-right">Falhas</th><th class="text-right">Bloqueios</th><th>Duração</th></tr></thead>
                <tbody>
                @foreach (var r in _runs)
                {
                    <tr class="@(r.BlocksDetected > 0 ? "mud-warning-text" : null)">
                        <td>@r.StartedAt.ToLocalTime().ToString("dd/MM HH:mm")</td>
                        <td>@r.JobType</td>
                        <td><PlatformIcon Code="@r.Platform" /></td>
                        <td>@RunStatusChip(r.Status) @if (r.Error is not null) { <MudTooltip Text="@r.Error"><MudIcon Icon="@Icons.Material.Filled.ErrorOutline" Size="Size.Small" Color="Color.Error" /></MudTooltip> }</td>
                        <td class="text-right">@r.ItemsFound</td><td class="text-right">@r.ItemsFailed</td><td class="text-right">@r.BlocksDetected</td>
                        <td>@Duration(r)</td>
                    </tr>
                }
                </tbody>
            </MudSimpleTable>
        </MudPaper>
    </MudItem>

    <MudItem xs="12" lg="5">
        <MudPaper Elevation="1" Class="pa-3 mb-3">
            <MudText Typo="Typo.h6" Class="mb-2">Taxa de bloqueio por proxy (24h)</MudText>
            @foreach (var b in _blockRates.Take(10))
            {
                <MudStack Row="true" AlignItems="AlignItems.Center" Spacing="2" Class="mb-1">
                    <MudText Typo="Typo.body2" Style="width:160px" Class="text-truncate">@b.Host</MudText>
                    <MudProgressLinear Value="@((double)b.BlockRatePct)" Max="100" Color="@(b.BlockRatePct > 20 ? Color.Error : b.BlockRatePct > 5 ? Color.Warning : Color.Success)" Rounded="true" Size="Size.Medium" Class="flex-grow-1" />
                    <MudText Typo="Typo.caption" Style="width:90px" Class="text-right">@b.BlockRatePct% (@b.Blocks/@b.Requests)</MudText>
                </MudStack>
            }
        </MudPaper>

        <MudPaper Elevation="1" Class="pa-3">
            <MudText Typo="Typo.h6" Class="mb-2">Proxies (@_proxies.Count)</MudText>
            <MudChipSet T="int" ReadOnly="true" Class="mb-2">
                <MudChip T="int" Color="Color.Success" Size="Size.Small">saudáveis: @_proxies.Count(p => p.HealthScore >= 70 && p.BannedUntil is null)</MudChip>
                <MudChip T="int" Color="Color.Warning" Size="Size.Small">degradados: @_proxies.Count(p => p.HealthScore is >= 40 and < 70)</MudChip>
                <MudChip T="int" Color="Color.Error" Size="Size.Small">banidos/ruins: @_proxies.Count(p => p.HealthScore < 40 || p.BannedUntil > DateTimeOffset.UtcNow)</MudChip>
            </MudChipSet>
            <MudTable Items="_proxies" Dense="true" Hover="true" Elevation="0" FixedHeader="true" Height="360px" RowsPerPage="50">
                <HeaderContent><MudTh>Host</MudTh><MudTh>Tipo</MudTh><MudTh>País</MudTh><MudTh>Saúde</MudTh><MudTh>Último uso</MudTh><MudTh>Banido até</MudTh></HeaderContent>
                <RowTemplate>
                    <MudTd>@context.Host:@context.Port</MudTd>
                    <MudTd>@context.Type</MudTd>
                    <MudTd>@context.Country</MudTd>
                    <MudTd><MudProgressLinear Value="@context.HealthScore" Max="100" Color="@(context.HealthScore >= 70 ? Color.Success : context.HealthScore >= 40 ? Color.Warning : Color.Error)" Rounded="true" Style="width:70px"><MudText Typo="Typo.caption">@context.HealthScore</MudText></MudProgressLinear></MudTd>
                    <MudTd>@(context.LastUsedAt?.ToLocalTime().ToString("dd/MM HH:mm") ?? "—")</MudTd>
                    <MudTd>@(context.BannedUntil > DateTimeOffset.UtcNow ? context.BannedUntil.Value.ToLocalTime().ToString("dd/MM HH:mm") : "—")</MudTd>
                </RowTemplate>
            </MudTable>
        </MudPaper>
    </MudItem>
</MudGrid>

@code {
    private IReadOnlyList<WorkerHealth> _workers = []; private IReadOnlyList<ScrapeJobRow> _jobs = [];
    private List<ScrapeRunRow> _runs = []; private IReadOnlyList<ProxyRow> _proxies = []; private IReadOnlyList<ProxyBlockRate> _blockRates = [];
    private bool _loading; private int? _runningJob; private Func<ScrapeRunUpdated, Task>? _handler; private PeriodicTimer? _timer; private CancellationTokenSource _cts = new();

    protected override async Task OnInitializedAsync()
    {
        await RefreshAsync();
        _handler = OnRunUpdatedAsync; Progress.Changed += _handler;
        _timer = new PeriodicTimer(TimeSpan.FromSeconds(30));          // heartbeat dos workers não vem por evento: polling leve
        _ = PollWorkersAsync(_cts.Token);
    }

    private async Task RefreshAsync()
    {
        _loading = true;
        try
        {
            var tW = Ops.GetWorkerHealthAsync(_cts.Token); var tJ = Ops.GetJobsAsync(_cts.Token); var tR = Ops.GetRecentRunsAsync(50, _cts.Token); var tP = Ops.GetProxyHealthAsync(_cts.Token);
            await Task.WhenAll(tW, tJ, tR, tP);
            (_workers, _jobs, _runs, _proxies) = (tW.Result, tJ.Result, [.. tR.Result], tP.Result);
            _blockRates = await Ops.GetBlockRateByProxyAsync(_proxies, _cts.Token);
        }
        finally { _loading = false; }
    }

    private async Task PollWorkersAsync(CancellationToken ct)
    {
        try
        {
            while (await _timer!.WaitForNextTickAsync(ct))
            {
                var w = await Ops.GetWorkerHealthAsync(ct);
                await InvokeAsync(() => { _workers = w; StateHasChanged(); });   // fora do sync context: timer thread
            }
        }
        catch (OperationCanceledException) { }
    }

    private Task OnRunUpdatedAsync(ScrapeRunUpdated e) => InvokeAsync(() =>
    {
        var i = _runs.FindIndex(r => r.Id == e.RunId);
        if (i >= 0) _runs[i] = _runs[i] with { Status = e.Status, ItemsFound = e.ItemsFound, ItemsFailed = e.ItemsFailed, BlocksDetected = e.BlocksDetected, FinishedAt = e.Status is "completed" or "failed" ? e.At : null };
        else
        {
            var job = _jobs.FirstOrDefault(j => j.Id == e.JobId);
            _runs.Insert(0, new ScrapeRunRow(e.RunId, e.JobId, job?.JobType ?? "?", job?.Platform ?? "?", e.Status, e.ItemsFound, e.ItemsFailed, e.BlocksDetected, e.At, null, null));
            if (_runs.Count > 50) _runs.RemoveAt(_runs.Count - 1);
        }
        if (e.BlocksDetected > 0 && e.Status == "running") Snackbar.Add($"Bloqueios detectados no run {e.RunId}", Severity.Warning);
        StateHasChanged();
    });

    private async Task RunNowAsync(ScrapeJobRow j)
    {
        _runningJob = j.Id;
        try
        {
            var user = Guid.Parse((await Auth.GetAuthenticationStateAsync()).User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var hf = await Ops.RunJobNowAsync(j.Id, user, CancellationToken.None);
            Snackbar.Add($"Job {j.JobType}/{j.Platform} enfileirado (Hangfire #{hf}).", Severity.Success);
        }
        catch (DomainException ex) { Snackbar.Add(ex.Message, Severity.Warning); }
        catch (Exception) { Snackbar.Add("Falha ao enfileirar o job.", Severity.Error); throw; }
        finally { _runningJob = null; }
    }

    private static RenderFragment RunStatusChip(string? s) => __builder =>
    {
        var (color, label) = s switch { "completed" => (Color.Success, "ok"), "running" => (Color.Info, "rodando"), "failed" => (Color.Error, "falhou"), "blocked" => (Color.Warning, "bloqueado"), _ => (Color.Default, s ?? "—") };
        <MudChip T="string" Size="Size.Small" Color="color" Variant="Variant.Text">@label</MudChip>
    };
    private static string Duration(ScrapeRunRow r) => r.FinishedAt is { } f ? (f - r.StartedAt).ToString(@"mm\:ss") : "…";

    public ValueTask DisposeAsync()
    {
        if (_handler is not null) Progress.Changed -= _handler;
        _cts.Cancel(); _cts.Dispose(); _timer?.Dispose();
        return ValueTask.CompletedTask;
    }
}
```

Registrar `AddScoped<ScrapeOpsService>()`. `IBackgroundJobClient` já é registrado pelo `AddHangfire`. Item de menu "Operações" (`Icons.Material.Filled.MonitorHeart`) visível só para roles `admin,ops` (`AuthorizeView`).

## Critérios de aceite (Given/When/Then)

- **Given** `hb:supplier-rakumart` existe no Redis com `at` < 90 s, **Then** o tile aparece verde com host e sessões; worker sem chave aparece vermelho "nunca visto"; chave expirada (> 90 s) vermelho "sem sinal desde HH:mm".
- **Given** 5 jobs em `scrape_job`, **Then** a tabela mostra cron, última execução e status; jobs desabilitados têm "Rodar agora" desabilitado.
- **Given** clico "Rodar agora", **Then** `BackgroundJob.Enqueue` é chamado uma vez, aparece Snackbar com o id do Hangfire e o job está visível em `/hangfire` → Enqueued/Processing.
- **Given** `redis-cli PUBLISH chinamarket:scrape-progress '{"runId":999,"jobId":1,"status":"running","itemsFound":12,"itemsFailed":0,"blocksDetected":0,"at":"..."}'`, **Then** a linha 999 aparece no topo em < 1 s; segundo evento com `status:"completed"` atualiza a mesma linha e preenche duração.
- **Given** proxy com 100 requests e 25 blocks em `proxy:stats:{id}`, **Then** barra vermelha com `25,0% (25/100)`.
- **Given** usuário sem role `ops`/`admin`, **Then** `/operacoes` redireciona para acesso negado e o menu não exibe o item.
- **Given** fecho a aba, **Then** timer e assinatura são descartados (nenhum log de `ObjectDisposedException`).

## Testes

- `ScrapeOpsServiceTests` (Testcontainers Postgres + Redis): `GetWorkerHealthAsync` classifica vivo/morto/nunca visto; `GetJobsAsync` traz último run via subquery; `GetBlockRateByProxyAsync` calcula e ordena; `RunJobNowAsync` com `IBackgroundJobClient` falso (NSubstitute) recebe `Enqueue` 1x e lança para job desabilitado.
- `ProgressBroadcasterTests<T>`: genérico; reaproveita os testes do 04-05.
- bUnit `WorkerHealthTileTests`: 3 estados. `OperationsPageTests`: evento de `ScrapeRunUpdated` inserido no topo; update in-place; "Rodar agora" desabilitado durante o await.

## Definition of Done

- [ ] `ScrapeOpsService` completo, registrado; `RunJobNowAsync` via `IBackgroundJobClient.Enqueue<ScrapeScheduler>`.
- [ ] `ProgressBroadcaster<T>` genérico; `RedisProgressListener` assina os dois canais.
- [ ] `Operations.razor` com workers, jobs, runs ao vivo, bloqueio por proxy, tabela de proxies, link Hangfire; `IAsyncDisposable` cancela timer e handler.
- [ ] Contrato de heartbeat (`hb:{worker}`, TTL 90 s, payload `{at,host,activeSessions,currentJob}`) e de contadores (`proxy:stats:{id}`) documentados em `docs/` e implementados pelos workers (ou tarefa aberta para `playwright-scraper`).
- [ ] Autorização por role na página e no menu.
- [ ] Testes verdes; build `-warnaserror`; smoke com `redis-cli`.

## Riscos e observações

- **`StateHasChanged` fora do sync context**: dois produtores externos (timer e Redis); ambos passam por `InvokeAsync`. Nunca alterar `_workers`/`_runs` fora dele.
- **Ciclo de vida do circuito**: `PeriodicTimer` + `_ = PollWorkersAsync(...)` é um *fire-and-forget* amarrado ao CTS do componente; `DisposeAsync` cancela. Sem isso o loop sobrevive ao circuito.
- **DbContext longo**: nenhum; `RefreshAsync` abre 4 contextos curtos em paralelo via factory.
- **Hangfire `Enqueue` dentro de serviço Scoped**: `IBackgroundJobClient` é thread-safe e singleton; OK. O método enfileirado (`ScrapeScheduler.DispatchAsync`) deve ser idempotente — dois cliques geram dois `ScrapeRequested`; aceitável, pois o worker usa lock por (job) no Redis.
- **Redis indisponível**: `GetWorkerHealthAsync` deve capturar `RedisConnectionException` e devolver todos como `Alive=false` com mensagem, sem derrubar a página (adicionar try/catch e `MudAlert`).
- **Muitos proxies**: `CreateBatch` faz N `HGETALL` em um pipeline; para > 500 proxies, migrar para um hash único `proxy:stats` com campos `{id}:requests`.
