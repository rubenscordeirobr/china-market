# 06 — Segurança, segredos, auditoria e LGPD

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | devops-infra |
| Depende de | 00-02 (Compose/.env), 00-05 (Identity), 01-02 (storageState com `IDataProtector`), 05-03 (aprovação de checkout), 06-02/06-03/06-04 (segredos de proxy, webhooks e solver) |
| Estimativa | 2,5d |
| Status | todo |

## Objetivo

Tirar os segredos de `.env`/variáveis soltas e colocá-los num cofre com rotação; garantir que a criptografia de `bot_session.storage_state_encrypted` sobreviva a reinício/redeploy (chaves do Data Protection **persistidas no Postgres** e protegidas por certificado); registrar em `audit_log` toda ação sensível (quem aprovou checkout, cancelou pedido, reabriu circuito, resolveu task humana, confirmou match); e aplicar a política LGPD de §5.4: **não coletar dados pessoais** dos sites, retenção de screenshots/traces por 30 dias e *scrubbing* de logs.

## Contexto (trechos da arquitetura relevantes)

- §4.3 Segredos: "Credenciais em Azure Key Vault / HashiCorp Vault; `storage_state` criptografado com Data Protection API".
- §7: "Segredos: Key Vault/Vault; nunca em `appsettings`. Senhas dos sites criptografadas; 2FA via TOTP armazenado no cofre".
- §2.1 `PLATFORM_ACCOUNT { login_encrypted, secret_ref "KeyVault ref", status }`, `BOT_SESSION.storage_state_encrypted`.
- §5.4 Conformidade: "não coletar dados pessoais (LGPD); volume respeitoso; contas de bot dedicadas".
- §4.3 Evidências: screenshots + trace Playwright no Object Storage vinculados em `purchase_event`.
- Agente `devops-infra`: ".env local (gitignored) + user-secrets em dev; em produção, variáveis de ambiente ou Vault. Gere `.env.example`". Agente `qa-reviewer`: `grep -ri "password\|apikey" appsettings*.json` deve ser vazio.

## Escopo — dentro / fora

**Dentro**
- Decisão: **SOPS + age** para arquivos de segredo versionados (VPS única, sem Azure) com `ISecretStore` abstraindo; implementação alternativa `VaultSecretStore` (HashiCorp KV v2) documentada e com stub testável; `AzureKeyVaultSecretStore` fica como extensão futura.
- Data Protection: `PersistKeysToDbContext<AppDbContext>()` + `ProtectKeysWithCertificate` (cert em SOPS), `SetApplicationName("ChinaMarket")`, anel de chaves compartilhado entre Web e Workers.
- Rotação: job `CredentialRotationJob` (lembrete/forçado) + comando `tools rotate-secret`, re-criptografia de `storage_state` quando o certificado mudar.
- `audit_log` + `IAuditLogger` + middleware/injeção nos serviços sensíveis + página `/auditoria`.
- LGPD: `PiiScrubber` para parsers (remove nome de vendedor pessoa física? — não: nome de loja é dado público; remove telefone/e-mail/CPF se aparecerem), Serilog destructuring policy, `ScreenshotRetentionJob` (30 dias), política escrita em `docs/politica-dados.md`.
- Hardening de acesso: Identity com senha forte, lockout, 2FA TOTP para usuários internos, `HangfireAuthorizationFilter` por role `Admin`.

**Fora**
- WAF/DDoS (app interna atrás de Caddy com allowlist — 06-09); SIEM; pentest formal.

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. `ISecretStore` e implementação SOPS

`src/ChinaMarket.Core/Security/ISecretStore.cs`
```csharp
public interface ISecretStore
{
    Task<string> GetAsync(string key, CancellationToken ct);            // ex.: "platform/aliexpress/password"
    Task<string?> TryGetAsync(string key, CancellationToken ct);
    Task SetAsync(string key, string value, CancellationToken ct);      // usado pela rotação
    Task<IReadOnlyList<SecretMeta>> ListAsync(string prefix, CancellationToken ct);
}
public sealed record SecretMeta(string Key, DateTimeOffset UpdatedAt, int Version);
```
`SopsFileSecretStore`: lê `secrets/prod.enc.yaml` descriptografado **em memória** no startup via `sops -d` (binário na imagem) com chave age em `SOPS_AGE_KEY_FILE` (montada como Docker secret em `/run/secrets/age.key`); expõe também como `IConfigurationSource` (`builder.Configuration.AddSopsFile("secrets/prod.enc.yaml")`) para que `IOptions` existentes (`ProxyProviderOptions.Password`, `NotificationOptions`, `Captcha:ApiKey`, `ConnectionStrings`) continuem funcionando sem alteração. `SetAsync` re-criptografa o arquivo (`sops --set`) e grava `updated_at` no metadado `# rotated: …`.

`secrets/prod.enc.yaml` (estrutura; valores cifrados pelo SOPS):
```yaml
ConnectionStrings: { Default: ENC[...], Redis: ENC[...], RabbitMq: ENC[...] }
Platforms:
  rakumart:   { login: ENC[...], password: ENC[...], totp_seed: ENC[...] }
  aliexpress: { login: ENC[...], password: ENC[...], totp_seed: ENC[...] }
  shopee:     { login: ENC[...], password: ENC[...] }
  mercadolivre: { client_id: ENC[...], client_secret: ENC[...], refresh_token: ENC[...] }
Proxies: { Generic: { Password: ENC[...] } }
Captcha: { ApiKey: ENC[...] }
Notifications: { Telegram: { BotToken: ENC[...] }, Slack: { WebhookUrl: ENC[...] } }
Llm: { OpenAiKey: ENC[...] }
DataProtection: { CertificatePfxBase64: ENC[...], CertificatePassword: ENC[...] }
Grafana: { AdminPassword: ENC[...] }
```
`.sops.yaml` na raiz: `creation_rules: - path_regex: secrets/.*\.enc\.yaml$ age: age1...` (chaves públicas dos 2 sócios + 1 chave do servidor). `platform_account.secret_ref` guarda o caminho (`Platforms:aliexpress`), nunca o valor. `.gitignore`: `secrets/*.dec.yaml`, `*.key`.

`VaultSecretStore` (HashiCorp KV v2 via `VaultSharp`, adicionar ao CPM) implementa a mesma interface; escolhido por `Secrets:Provider=Vault` com `VAULT_ADDR`/`VAULT_TOKEN` (AppRole). Não é instalado em produção nesta fase — apenas compila e tem teste com Testcontainers `hashicorp/vault`.

### 2. Data Protection persistido e protegido

Migration `Hardening_DataProtectionKeys` cria `data_protection_keys (id serial, friendly_name text, xml text)` via `AppDbContext : IDataProtectionKeyContext` (`DbSet<DataProtectionKey> DataProtectionKeys`).

`src/ChinaMarket.Core/Security/DataProtectionExtensions.cs`
```csharp
public static IServiceCollection AddChinaMarketDataProtection(this IServiceCollection s, IConfiguration cfg)
{
    var pfx = Convert.FromBase64String(cfg["DataProtection:CertificatePfxBase64"]!);
    var cert = new X509Certificate2(pfx, cfg["DataProtection:CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet);
    s.AddDataProtection()
     .SetApplicationName("ChinaMarket")                                   // mesmo nome em Web e Workers → mesmo anel
     .PersistKeysToDbContext<AppDbContext>()
     .ProtectKeysWithCertificate(cert)
     .UnprotectKeysWithAnyCertificate(LoadPreviousCerts(cfg))         // rotação do cert sem perder chaves antigas
     .SetDefaultKeyLifetime(TimeSpan.FromDays(90));
    return s;
}
```
`SessionStateStore` usa `provider.CreateProtector("ChinaMarket.BotSession.StorageState.v1")` (já existente em 01-02) — verificar que Web (para tela de Operações) e os 3 Workers chamam `AddChinaMarketDataProtection`. Teste de integração: cifra no processo A (Web host de teste), decifra no processo B (Worker host de teste) com o mesmo Postgres.

### 3. Rotação de credenciais

`tools/ChinaMarket.Tools` (console, já previsto em 06-03) — comandos:
- `rotate-secret --key Platforms:aliexpress:password --value-from-stdin` → `ISecretStore.SetAsync` + marca `platform_account.status='credentials_rotated'` (Purchase Worker força novo login na próxima sessão e invalida `bot_session` ativas da conta).
- `rotate-dp-cert --pfx new.pfx` → adiciona novo cert em `DataProtection:Certificates[]`, move o anterior para `PreviousCertificates`, reinicia apps; job `ReencryptStorageStatesJob` re-protege todos `storage_state_encrypted` com a chave corrente (`protector.Unprotect` + `Protect`), em lotes de 100.
- `rotate-proxy-password`, `rotate-webhooks` (mesmo mecanismo).

`CredentialRotationJob` (Hangfire, segunda-feira 09:00): lista `ISecretStore.ListAsync("Platforms")` e notifica via `INotifier` as credenciais com `UpdatedAt > 90 dias` ("rotação recomendada"). Política em `docs/politica-dados.md`: senhas de sites 90 dias, tokens de API 180, cert DP 1 ano, chave age 2 anos.

### 4. Auditoria

Migration `Hardening_AuditLog`:
```sql
CREATE TABLE audit_log (
    id           BIGSERIAL PRIMARY KEY,
    occurred_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    user_id      UUID REFERENCES app_user(id),         -- NULL para ações de sistema/jobs
    actor        VARCHAR(100) NOT NULL,                 -- email ou "system:SelectorSmokeJob"
    action       VARCHAR(60) NOT NULL,                  -- order.approve_checkout | order.cancel | order.reapprove_price | match.confirm | match.reject | circuit.reopen | human_task.resolve | secret.rotate | user.login | user.login_failed | snapshot.approve
    entity_type  VARCHAR(40), entity_id VARCHAR(64),
    before       JSONB, after JSONB,
    ip           INET, user_agent TEXT, trace_id VARCHAR(32),
    outcome      VARCHAR(10) NOT NULL DEFAULT 'ok'      -- ok | denied | error
);
CREATE INDEX ix_audit_entity ON audit_log (entity_type, entity_id, occurred_at DESC);
CREATE INDEX ix_audit_user_time ON audit_log (user_id, occurred_at DESC);
-- append-only: REVOKE UPDATE, DELETE ON audit_log FROM chinamarket_app;
```

`src/ChinaMarket.Core/Security/IAuditLogger.cs` + `AuditLogger(IDbContextFactory<AppDbContext>, ICurrentActor)`:
```csharp
public Task LogAsync(string action, string? entityType, string? entityId, object? before, object? after, CancellationToken ct, string outcome = "ok");
```
`ICurrentActor` no Web lê `AuthenticationStateProvider` + `IHttpContextAccessor` (IP/UA do circuito); nos Workers devolve `system:{JobName}`. Inserção sempre em **contexto próprio** (`await using var db`), nunca no mesmo `SaveChanges` da operação — falha de auditoria não pode abortar a operação, mas é logada como `Error` e alerta (`AuditWriteFailed`).

Pontos de chamada obrigatórios: `OrderService.ApproveCheckoutAsync` (before `{status:AddedToCart, total}` / after `{status:CheckoutApproved}`), `CancelAsync`, `ReapprovePriceAsync`, `MatchReviewService.ConfirmAsync/RejectAsync`, `ScrapeOpsService.ReopenCircuitAsync`, `HumanTaskService.ResolveAsync`, `SnapshotService.ApproveAsync`, `ISecretStore.SetAsync` (decorator `AuditedSecretStore`, valor **nunca** gravado), eventos de login do Identity (`SignInManager` → `user.login`/`user.login_failed`).

Página `Components/Pages/Audit.razor` (`/auditoria`, role `Admin`): `MudDataGrid` ServerData com filtros por ação, usuário, período, entidade; diff `before/after` em `MudExpansionPanel` (JSON formatado); exportar CSV do filtro atual.

### 5. LGPD e retenção

- `docs/politica-dados.md`: o sistema coleta apenas dados públicos de **produtos e lojas** (título, preço, vendidos, avaliação da loja, nome fantasia). Não coleta: nome de comprador, avaliações com nomes, telefones, e-mails, endereços, CPF/CNPJ de pessoa física. Base legal: interesse legítimo para comparação de preços; dados de funcionários internos (Identity) limitados a e-mail.
- `src/ChinaMarket.Scraping.Core/Privacy/PiiScrubber.cs`: regexes (CPF `\d{3}\.?\d{3}\.?\d{3}-?\d{2}`, telefone BR, e-mail) aplicadas em `title_raw`, `attributes`, `seller.name` e `llm_rationale` antes do upsert; substitui por `[redigido]` e incrementa `chinamarket_pii_scrubbed_total`. Parsers **não** extraem seção de comentários/avaliações textuais (apenas contagem e nota).
- Serilog: `Destructure.ByTransforming<PurchaseOrder>` e `Enrich.With<PiiMaskingEnricher>()` mascarando e-mail do usuário (`r***@dominio`), cookies e `Authorization`. `storage_state` nunca é logado (já garantido; adicionar teste de guarda que procura `StorageStateJson` em `LogXxx` via Roslyn analyzer simples ou regex no CI).
- `ScreenshotRetentionJob` (Hangfire diário 03:00): apaga do blob objetos em `screenshots/`, `traces/`, `selector-smoke/` com `LastModified < now − 30d` e seta `purchase_event.screenshot_url = NULL` + `human_task.screenshot_url = NULL` correspondentes; `audit_log` de execução com contagem. Exceção: pedidos com `status in (AwaitingPayment, Completed)` mantêm **apenas** o screenshot de `CartVerified` por 180 dias (evidência comercial) — flag `retain_until` em `purchase_event`.
- Direito de exclusão de usuário interno: `tools purge-user --email` anonimiza `app_user` e mantém `audit_log.actor` como `user:{id}` (obrigação de guarda de log).

### 6. Hardening do acesso

- Identity: `Password.RequiredLength=12`, lockout 5 tentativas/15 min, `RequireConfirmedAccount=false` (seed interno), 2FA TOTP obrigatório para role `Admin` (`MudBlazor` página `/conta/2fa` com QR via `QRCoder`, adicionar ao CPM).
- Cookies: `SameSite=Strict`, `Secure`, `HttpOnly`, expiração deslizante 8h; `HangfireAuthorizationFilter` exige `Admin`.
- Headers via Caddy (06-09): HSTS, `X-Frame-Options: SAMEORIGIN` (iframe noVNC é mesma origem via `/vnc/`), CSP básica compatível com Blazor Server/MudBlazor (`script-src 'self' 'unsafe-inline'` é necessário para o Blazor; documentar).
- Contas dos sites: **dedicadas ao bot**, nunca as pessoais dos sócios (§5.4); `platform_account` registra `owner_note`.
- CI: job `gitleaks` (`gitleaks/gitleaks-action@v2`) e `dotnet list package --vulnerable` falhando o PR em vulnerabilidade alta.

## Critérios de aceite (Given/When/Then)

1. **Given** `secrets/prod.enc.yaml` cifrado e `SOPS_AGE_KEY_FILE` válido, **When** o Web sobe, **Then** `IConfiguration["Captcha:ApiKey"]` está preenchido e `grep -r "ENC\[" /proc/<pid>/environ` é vazio (segredos não vão para env).
2. **Given** chave age ausente, **When** o Web sobe, **Then** falha rápido com mensagem clara (`SecretStoreUnavailableException`), sem stack trace de segredo.
3. **Given** `storage_state` cifrado pelo Worker Supplier, **When** o Web lê a sessão em Operações após `docker compose restart` de ambos, **Then** decifra corretamente (anel no Postgres, mesmo `ApplicationName`).
4. **Given** rotação de certificado DP, **When** `ReencryptStorageStatesJob` termina, **Then** 100% das `bot_session` decifram com o cert novo e o antigo pode ser removido de `PreviousCertificates`.
5. **Given** usuário A aprova checkout do pedido X, **When** consultado `audit_log`, **Then** existe linha `action='order.approve_checkout'`, `user_id=A`, `entity_id=X`, `before.status='AddedToCart'`, `after.status='CheckoutApproved'`, `ip` e `trace_id` preenchidos.
6. **Given** tentativa de `UPDATE audit_log`, **When** executada pelo usuário da aplicação, **Then** erro de permissão.
7. **Given** título de anúncio contendo "contato 11 98765-4321", **When** parseado, **Then** persiste "contato [redigido]" e métrica `chinamarket_pii_scrubbed_total` incrementa.
8. **Given** screenshot com 31 dias em pedido `Cancelled`, **When** `ScreenshotRetentionJob` roda, **Then** o objeto é removido e `screenshot_url` fica nulo; em pedido `Completed`, o screenshot de `CartVerified` permanece.
9. **Given** PR com string parecida com chave OpenAI, **When** CI roda, **Then** `gitleaks` falha.

## Testes

- `tests/ChinaMarket.UnitTests/Security/SopsFileSecretStoreTests.cs`: fixture cifrada com chave age de teste (commitada **apenas** a chave de teste), leitura, `SetAsync`, erro sem chave.
- `tests/ChinaMarket.UnitTests/Security/VaultSecretStoreTests.cs` (Testcontainers `hashicorp/vault:1.17`, `Category=Integration`).
- `tests/ChinaMarket.UnitTests/Security/DataProtectionSharingTests.cs`: dois `ServiceProvider` distintos, mesmo Postgres (Testcontainers), protect/unprotect cruzado; rotação com `UnprotectKeysWithAnyCertificate`.
- `tests/ChinaMarket.UnitTests/Security/AuditLoggerTests.cs`: campos, falha de escrita não propaga, decorator `AuditedSecretStore` não grava valor.
- `tests/ChinaMarket.UnitTests/Web/OrderServiceAuditTests.cs`: `ApproveCheckoutAsync` gera 1 linha de auditoria.
- `tests/ChinaMarket.UnitTests/Privacy/PiiScrubberTests.cs`: CPF/telefone/e-mail, falsos positivos (códigos de modelo tipo `E88-2024` não são CPF).
- `tests/ChinaMarket.UnitTests/Jobs/ScreenshotRetentionJobTests.cs`: blob fake, regras de 30/180 dias.
- CI: `gitleaks`, `dotnet list package --vulnerable --include-transitive`, teste de guarda `grep -rn "StorageStateJson" src | grep -i "Log"` vazio.

## Definition of Done (checklist)

- [ ] `ISecretStore` + `SopsFileSecretStore` (+ `AddSopsFile` config source) em produção; `VaultSecretStore` compilando e testado
- [ ] `secrets/prod.enc.yaml`, `.sops.yaml`, chave do servidor como Docker secret; `.env` contém apenas itens não sensíveis; `.env.example` atualizado
- [ ] Data Protection persistido no Postgres, protegido por certificado, compartilhado entre os 4 processos; migration aplicada
- [ ] `tools rotate-secret`, `rotate-dp-cert`, `ReencryptStorageStatesJob`, `CredentialRotationJob` (lembrete 90 dias)
- [ ] `audit_log` append-only, `IAuditLogger` nos 9 pontos listados, página `/auditoria` com export CSV
- [ ] `PiiScrubber` em todos os parsers, `PiiMaskingEnricher` no Serilog, `ScreenshotRetentionJob` (30/180 dias)
- [ ] Identity endurecido (12 chars, lockout, 2FA Admin), cookies `Strict/Secure`, Hangfire só `Admin`
- [ ] `docs/politica-dados.md` publicado; CI com gitleaks e scan de vulnerabilidades
- [ ] Testes listados verdes; `grep -ri "password\|apikey\|secret" src/**/appsettings*.json` vazio

## Riscos e observações

- **Perda da chave age = perda de todos os segredos**: guardar as chaves privadas dos sócios em gerenciador de senhas pessoal + cópia offline; a chave do servidor fica só no VPS (`/etc/chinamarket/age.key`, `chmod 400`). Documentar recuperação no runbook (06-09).
- **Perda do anel Data Protection** (drop da tabela) = `storage_state` ilegível → só força novo login em todas as contas; não é catastrófico, mas `pg_dump` (06-09) deve incluir `data_protection_keys`.
- **SOPS em memória**: o arquivo decifrado nunca toca o disco; porém `IConfiguration` mantém os valores em memória do processo — aceitável para app interna; não expor `/config` debug endpoints.
- **`audit_log` append-only via REVOKE** exige usuário de aplicação distinto do dono do schema (migrations rodam com `chinamarket_migrator`); ajustar `ConnectionStrings:Migrator` no 06-09.
- **CSP com `unsafe-inline`** é limitação conhecida do Blazor Server; compensar com `frame-ancestors 'self'` e allowlist de IP no Caddy.
