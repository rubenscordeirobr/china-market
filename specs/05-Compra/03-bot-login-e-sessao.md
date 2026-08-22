# 03 — Bot: login, reuso de sessão, 2FA TOTP e CAPTCHA humano

| Campo | Valor |
|---|---|
| Fase | 05 — Compra |
| Agente | purchase-bot |
| Depende de | 05-01, 05-02, 01-02 (SessionManager, `PlaywrightSessionFactory`, `BlockDetector`), 00-06 (segredos / Data Protection) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Implementar `EnsureLoggedInAsync` dos fluxos Rakumart e AliExpress: reaproveitar o `storageState` persistido, detectar sessão expirada, efetuar login com credenciais do cofre, resolver 2FA TOTP automaticamente (Otp.NET) quando a conta tiver `totp_secret_ref`, e — ao detectar CAPTCHA ou 2FA não automatizável — colocar o pedido em `AwaitingHuman` com screenshot e instruções, aguardando a resolução pelo dashboard (`ResolveCaptchaAsync`) para retomar o fluxo. Ao final, persistir o novo `storageState` criptografado.

## Contexto (arquitetura)

- §4.1 passos 15–22: `AcquireSession`, abre página inicial, `alt Sessão expirada → Login (KeyVault) → CAPTCHA/2FA? → AwaitingHuman (screenshot) → usuário resolve → persiste storageState → LoggedIn`.
- §4.2: `Running → AwaitingHuman → Running`.
- §4.3 **Segredos**: credenciais em Vault; `storage_state` criptografado com Data Protection API. §7: "2FA via TOTP armazenado no cofre para automação do login".
- §5.1 Camada 4: reuso de cookies válidos; login apenas quando expirar; detecção de bloqueio (403/429/captcha/redirect login). Camada 5: fila humana com screenshot.
- §5.2: AliExpress usa slider CAPTCHA; Rakumart é de baixa agressividade, IP fixo.
- §5.3: `PlaywrightSessionFactory.CreateContextAsync` já injeta `StorageState` desprotegido.

## Escopo

**Dentro**
- `LoginStep` genérico + `ILoginStrategy` por plataforma (`AliExpressLoginStrategy`, `RakumartLoginStrategy`).
- `ISecretProvider.GetAsync(secretRef)` (já existe de 00-06; aqui só consumido) e `TotpGenerator` (Otp.NET).
- `CaptchaGate`: transição para `AwaitingHuman`, espera por `CaptchaResolved` (Redis Pub/Sub `orders:human`), retomada.
- `SessionStateStore.SaveAsync` com `IDataProtector`.
- `selectors.aliexpress.json` / `selectors.rakumart.json` — seção `login`.

**Fora**
- Solver de CAPTCHA pago (2Captcha/CapSolver) — Fase 6.
- noVNC embutido — opcional futuro; aqui o humano resolve informando código ou confirmando que resolveu em um navegador "headed" compartilhado.

## Tarefas

### 1. Seletores externos — `src/ChinaMarket.Worker.Purchase/Selectors/selectors.aliexpress.json`

```json
{
  "login": {
    "loggedInIndicator": { "role": "link", "nameRegex": "Minha conta|My Account|Meus pedidos" },
    "loginEntry":        { "role": "link", "nameRegex": "Entrar|Sign in|Login" },
    "emailInput":        { "css": "input[name='fm-login-id'], input#fm-login-id" },
    "passwordInput":     { "css": "input[name='fm-login-password'], input#fm-login-password" },
    "submit":            { "role": "button", "nameRegex": "Entrar|Sign in|Login" },
    "slideCaptcha":      { "css": "#nc_1_n1z, .nc-container, iframe[src*='punish'], #baxia-dialog-content" },
    "otpInput":          { "css": "input[name='otp'], input[placeholder*='código'], input[placeholder*='code']" },
    "otpSubmit":         { "role": "button", "nameRegex": "Confirmar|Verify|Submit" }
  }
}
```

> **Hipótese a validar**: os ids `fm-login-id`/`fm-login-password` são do formulário unificado de login Alibaba/AliExpress observado até 2025; o `.nc-container`/`baxia` corresponde ao slider. Validar em sessão manual antes do primeiro uso e ajustar **apenas o JSON**.

`selectors.rakumart.json` — seção `login` (**hipótese a validar**, site em pt-BR):

```json
{
  "login": {
    "loggedInIndicator": { "role": "link", "nameRegex": "Minha conta|Meus pedidos|Sair" },
    "loginEntry":        { "role": "link", "nameRegex": "Entrar|Login" },
    "emailInput":        { "css": "input[type='email'], input[name='email'], input[placeholder*='e-mail' i]" },
    "passwordInput":     { "css": "input[type='password']" },
    "submit":            { "role": "button", "nameRegex": "Entrar|Login" },
    "captcha":           { "css": "iframe[src*='recaptcha'], .geetest_holder, img[alt*='captcha' i]" },
    "captchaInput":      { "css": "input[name*='captcha' i], input[placeholder*='código' i]" }
  }
}
```

Carregador `SelectorCatalog` (já existe em `Scraping.Core` desde 01-02; se não tiver suporte a `role`+`nameRegex`, estender): `ILocator Resolve(IPage page, SelectorSpec spec)` → `spec.Role is not null ? page.GetByRole(Enum.Parse<AriaRole>(spec.Role, true), new() { NameRegex = new Regex(spec.NameRegex, RegexOptions.IgnoreCase) }) : page.Locator(spec.Css)`.

### 2. TOTP — `src/ChinaMarket.Worker.Purchase/Login/TotpGenerator.cs`

```csharp
using OtpNet;
public static class TotpGenerator
{
    public static string Now(string base32Secret, int digits = 6, int step = 30)
        => new Totp(Base32Encoding.ToBytes(base32Secret.Replace(" ", "")), step, OtpHashMode.Sha1, digits).ComputeTotp(DateTime.UtcNow);
    /// Evita submeter um código a 2 s de expirar.
    public static async Task<string> NowWithSafeWindowAsync(string secret, CancellationToken ct)
    {
        var totp = new Totp(Base32Encoding.ToBytes(secret.Replace(" ", "")));
        if (totp.RemainingSeconds() < 3) await Task.Delay(TimeSpan.FromSeconds(totp.RemainingSeconds() + 1), ct);
        return totp.ComputeTotp();
    }
}
```

Pacote `Otp.NET` no `Worker.Purchase.csproj`. `platform_account` ganha coluna `totp_secret_ref VARCHAR(200) NULL` (migration `Phase5_PlatformAccountTotp`); o segredo base32 fica no cofre, só a referência no banco.

### 3. Estratégia de login — `src/ChinaMarket.Worker.Purchase/Login/ILoginStrategy.cs`

```csharp
public interface ILoginStrategy
{
    PlatformCode Platform { get; }
    string HomeUrl { get; }
    Task<bool> IsLoggedInAsync(IPage page, CancellationToken ct);
    Task SubmitCredentialsAsync(IPage page, string login, string password, CancellationToken ct);
    Task<CaptchaKind> DetectCaptchaAsync(IPage page, CancellationToken ct);  // None | Slider | Image | Recaptcha | OtpPrompt
    Task SubmitOtpAsync(IPage page, string code, CancellationToken ct);
}

public sealed class AliExpressLoginStrategy(SelectorCatalog sel, HumanLikeTyping typing) : ILoginStrategy
{
    public PlatformCode Platform => PlatformCode.AliExpress;
    public string HomeUrl => "https://pt.aliexpress.com/";
    private SelectorSection S => sel.For(Platform).Section("login");

    public async Task<bool> IsLoggedInAsync(IPage page, CancellationToken ct)
        => await sel.Resolve(page, S["loggedInIndicator"]).First.IsVisibleAsync(new() { Timeout = 8_000 });

    public async Task SubmitCredentialsAsync(IPage page, string login, string password, CancellationToken ct)
    {
        var entry = sel.Resolve(page, S["loginEntry"]).First;
        if (await entry.IsVisibleAsync()) await entry.ClickAsync();
        var email = sel.Resolve(page, S["emailInput"]).First;
        await email.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 15_000 });
        await typing.TypeAsync(email, login, ct);
        await typing.TypeAsync(sel.Resolve(page, S["passwordInput"]).First, password, ct);
        await sel.Resolve(page, S["submit"]).First.ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 20_000 });
    }

    public async Task<CaptchaKind> DetectCaptchaAsync(IPage page, CancellationToken ct)
    {
        if (await sel.Resolve(page, S["slideCaptcha"]).First.IsVisibleAsync(new() { Timeout = 2_000 })) return CaptchaKind.Slider;
        if (await sel.Resolve(page, S["otpInput"]).First.IsVisibleAsync(new() { Timeout = 1_000 })) return CaptchaKind.OtpPrompt;
        return CaptchaKind.None;
    }

    public async Task SubmitOtpAsync(IPage page, string code, CancellationToken ct)
    {
        await typing.TypeAsync(sel.Resolve(page, S["otpInput"]).First, code, ct);
        await sel.Resolve(page, S["otpSubmit"]).First.ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 20_000 });
    }
}
```

`HumanLikeTyping.TypeAsync` (Scraping.Core, §5.1 C2): `locator.PressSequentiallyAsync(text, new() { Delay = Random.Shared.Next(60, 140) })` com pausa aleatória 300–900 ms antes. `RakumartLoginStrategy` é análoga, com `HomeUrl = "https://www.rakumart.com.br/"` e `DetectCaptchaAsync` retornando `Recaptcha`/`Image` pelos seletores acima.

### 4. Portão humano — `src/ChinaMarket.Worker.Purchase/Login/CaptchaGate.cs`

```csharp
public sealed record CaptchaResolved(Guid OrderId, string? Code, bool ConfirmedManually, Guid ResolvedBy);

public sealed class CaptchaGate(IOrderTransitioner tx, IConnectionMultiplexer redis, EvidenceCapture evidence,
                                IOptions<PurchaseOptions> opt, ILogger<CaptchaGate> log)
{
    public async Task<CaptchaResolved> WaitForHumanAsync(Guid orderId, IPage page, CaptchaKind kind, CancellationToken ct)
    {
        var shot = await evidence.ScreenshotAsync(page, orderId, OrderSteps.CaptchaDetected, ct);
        var instructions = kind switch
        {
            CaptchaKind.Slider    => "Slider CAPTCHA do AliExpress. Resolva no navegador do worker (modo headed/VNC) e clique em 'Já resolvi'.",
            CaptchaKind.OtpPrompt => "O site pediu um código de verificação (e-mail/SMS). Informe o código recebido.",
            CaptchaKind.Recaptcha => "reCAPTCHA detectado. Resolva no navegador do worker e clique em 'Já resolvi'.",
            _                     => "Resolva o desafio no navegador e confirme."
        };
        await tx.TransitionAsync(orderId, OrderStatus.AwaitingHuman, OrderSteps.CaptchaDetected, instructions, shot,
                                 new { kind = kind.ToString(), needsCode = kind == CaptchaKind.OtpPrompt }, EventLevel.Warn, ct);

        var sub = redis.GetSubscriber();
        var tcs = new TaskCompletionSource<CaptchaResolved>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = RedisChannel.Literal($"orders:human:{orderId:N}");
        await sub.SubscribeAsync(channel, (_, v) => tcs.TrySetResult(JsonSerializer.Deserialize<CaptchaResolved>(v!)!));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(opt.Value.HumanWaitTimeout);
            await using var _ = timeout.Token.Register(() => tcs.TrySetCanceled());
            var result = await tcs.Task;
            await tx.TransitionAsync(orderId, OrderStatus.Running, OrderSteps.CaptchaResolved, "Intervenção humana recebida", ct: ct);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HumanRequiredException($"Sem resposta humana em {opt.Value.HumanWaitTimeout.TotalMinutes:F0} min", shot);
        }
        finally { await sub.UnsubscribeAsync(channel); }
    }
}
```

Lado Web (`OrderService.ResolveCaptchaAsync(orderId, code, userId)` — detalhado em 05-07): valida que o pedido está em `AwaitingHuman`, grava `AppendEventAsync(step=CaptchaResolved, message="Código informado pelo usuário" / "Confirmado manualmente")` e publica `CaptchaResolved` em `orders:human:{id}`. A transição para `Running` é feita pelo worker (acima) para garantir que o fluxo realmente retomou.

### 5. Passo de login — `src/ChinaMarket.Worker.Purchase/Login/LoginStep.cs`

```csharp
public sealed class LoginStep(ISecretProvider secrets, ISessionStateStore states, CaptchaGate gate, IOrderTransitioner tx,
                              EvidenceCapture evidence, BlockDetector blocks, ILogger<LoginStep> log)
{
    public async Task ExecuteAsync(PurchaseContext c, ILoginStrategy strategy)
    {
        var resp = await c.Page.GotoAsync(strategy.HomeUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
        if (blocks.Inspect(resp, await c.Page.ContentAsync()) == BlockSignal.HardBlock) throw new TransientPurchaseException("Bloqueio 403/429 na home — trocar proxy/sessão");

        if (await strategy.IsLoggedInAsync(c.Page, c.Ct))
        {
            await tx.AppendEventAsync(c.Order.Id, OrderSteps.LoggedIn, "Sessão reaproveitada (storageState válido)", ct: c.Ct);
            return;
        }

        var account = c.Session.PlatformAccount;
        var login = await secrets.GetAsync(account.LoginSecretRef, c.Ct);
        var password = await secrets.GetAsync(account.SecretRef, c.Ct);
        await strategy.SubmitCredentialsAsync(c.Page, login, password, c.Ct);

        for (var round = 0; round < 3; round++)                       // no máximo 3 desafios encadeados
        {
            var kind = await strategy.DetectCaptchaAsync(c.Page, c.Ct);
            if (kind == CaptchaKind.None) break;

            if (kind == CaptchaKind.OtpPrompt && account.TotpSecretRef is not null)
            {
                var code = await TotpGenerator.NowWithSafeWindowAsync(await secrets.GetAsync(account.TotpSecretRef, c.Ct), c.Ct);
                await strategy.SubmitOtpAsync(c.Page, code, c.Ct);
                await tx.AppendEventAsync(c.Order.Id, OrderSteps.LoggedIn, "2FA TOTP enviado automaticamente", ct: c.Ct);
                continue;
            }

            var human = await gate.WaitForHumanAsync(c.Order.Id, c.Page, kind, c.Ct);
            if (human.Code is { Length: > 0 }) await strategy.SubmitOtpAsync(c.Page, human.Code, c.Ct);
            // ConfirmedManually: humano interagiu no navegador headed; só re-checa abaixo
        }

        if (!await strategy.IsLoggedInAsync(c.Page, c.Ct))
        {
            var shot = await evidence.ScreenshotAsync(c.Page, c.Order.Id, OrderSteps.Failed, c.Ct);
            throw new TransientPurchaseException($"Login não confirmado após desafios (screenshot {shot})");
        }

        var state = await c.Browser.StorageStateAsync();
        await states.SaveAsync(c.Session.Id, state, c.Ct);          // criptografa com IDataProtector("BotSession.StorageState")
        await tx.AppendEventAsync(c.Order.Id, OrderSteps.LoggedIn, "Login efetuado e storageState persistido", ct: c.Ct);
    }
}
```

`ISessionStateStore.SaveAsync` (Scraping.Core): `bot_session.storage_state_encrypted = protector.Protect(json)`, `expires_at = now + 7d`, `platform_account.last_login_ok = now`. Os fluxos (`AliExpressPurchaseFlow.EnsureLoggedInAsync`) apenas delegam: `loginStep.ExecuteAsync(ctx, strategy)`.

### 6. Modo headed para resolução humana (opcional, recomendado em dev)

`Purchase:Headless=false` + `docker-compose.override.yml` com `DISPLAY` e `xvfb`/noVNC (`theasp/novnc`). A instrução do `CaptchaGate` já menciona VNC; a URL do noVNC é configurável em `Purchase:VncUrl` e incluída no `payload` do evento para a UI (05-07) mostrar o link.

## Critérios de aceite

- **Given** `bot_session` com `storageState` válido, **When** `EnsureLoggedInAsync`, **Then** não há submissão de credenciais, evento `LoggedIn "Sessão reaproveitada"` e nenhuma leitura do cofre de senha.
- **Given** storageState expirado, **When** login, **Then** credenciais lidas do cofre, digitadas com delay humano, evento `LoggedIn`, novo `storage_state_encrypted` gravado e desprotegível com o mesmo `IDataProtector`.
- **Given** conta com `totp_secret_ref` e site pede OTP, **When** login, **Then** código TOTP válido (janela ≥ 3 s) é submetido sem intervenção humana.
- **Given** slider CAPTCHA detectado, **When** login, **Then** pedido → `AwaitingHuman` com screenshot e instruções; `OrderStepChanged(level=Warn)` publicado; worker aguarda em `orders:human:{id}`.
- **Given** `AwaitingHuman`, **When** dashboard publica `CaptchaResolved(Code="123456")`, **Then** código é submetido, pedido volta a `Running`, fluxo continua.
- **Given** `AwaitingHuman` sem resposta em `HumanWaitTimeout`, **When** expira, **Then** `HumanRequiredException` → orquestrador grava `Failed` e libera sessão com `Blocked`.
- **Given** resposta 403 na home, **When** login, **Then** `TransientPurchaseException` (retry com nova sessão/proxy).

## Testes

- `TotpGeneratorTests`: vetor RFC 6238 (`GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ`, T=59 → `287082` para SHA1/8 dígitos; adaptar para 6).
- `LoginStepTests` (Playwright contra fixtures HTML servidas por Kestrel de teste — infra em 05-08): páginas `aliexpress-home-logged.html`, `aliexpress-login.html` (form), `aliexpress-slider.html` (div `.nc-container`), `aliexpress-otp.html`; `ISecretProvider` fake; `CaptchaGate` com Redis Testcontainers onde o teste publica `CaptchaResolved` após 1 s.
- `CaptchaGateTests`: timeout curto (`HumanWaitTimeout=2s`) lança `HumanRequiredException`; mensagem publicada antes de subscrever **não** é perdida (ordem: subscribe → transition; ajustar se o teste falhar).
- `SessionStateStoreTests`: round-trip `Protect/Unprotect`; valor no banco não contém `"cookies"` em claro.

## Definition of Done

- [ ] `selectors.aliexpress.json` e `selectors.rakumart.json` com seção `login`; nenhum seletor em C#.
- [ ] `ILoginStrategy` para AliExpress e Rakumart; `LoginStep` genérico.
- [ ] `TotpGenerator` com Otp.NET; coluna `totp_secret_ref`; segredos só via `ISecretProvider`.
- [ ] `CaptchaGate` com `AwaitingHuman`, screenshot, instruções, espera Pub/Sub e timeout.
- [ ] Novo `storageState` persistido criptografado; `last_login_ok` atualizado.
- [ ] Testes acima verdes; fixtures HTML commitadas em `tests/ChinaMarket.ScraperTests/Fixtures/purchase/`.
- [ ] Nenhuma credencial em `appsettings*.json` (`grep -ri "password" src/ChinaMarket.Worker.Purchase/appsettings*.json` vazio).

## Riscos e observações

- **Seletores de login são hipóteses**: o smoke test diário (§5.3) deve incluir a página de login de cada fornecedor e alertar no Telegram quando `emailInput` sumir.
- **AliExpress pode exigir login por telefone/Google**: contas de bot devem ser criadas com e-mail + senha + TOTP habilitado; documentar no runbook `docs/runbooks/contas-bot.md`.
- **TOTP dessincronizado**: relógio do container deve usar NTP; adicionar health check que compara `DateTime.UtcNow` com header `Date` de uma resposta HTTP.
- **Reuso de Pub/Sub**: `orders:human:{id}` é fire-and-forget; se o worker reiniciar durante `AwaitingHuman`, o pedido fica órfão. Mitigação: `OrphanAwaitingHumanJob` (Hangfire, 5 min) move para `Failed` pedidos em `AwaitingHuman` há mais de `HumanWaitTimeout + 5 min` sem lock ativo no Redis.
- **Headed em produção**: só quando houver VNC protegido por senha e rede interna; padrão headless.
