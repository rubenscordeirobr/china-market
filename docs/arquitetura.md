# Plataforma de Arbitragem China → Brasil
## Planejamento Arquitetural e Técnico — C# (.NET 10) + Playwright

**Versão:** 1.2 (.NET 10 · PostgreSQL 17 · ChinaMarket) · **Data:** 20/08/2026 · **Autor:** Arquitetura de Software (RPA & Web)

> **Revisão 1.2:** projeto renomeado para **ChinaMarket**; alvo **.NET 10 LTS** (C# 14), solução no formato **`.slnx`**; banco **PostgreSQL 17** (imagem `timescale/timescaledb-ha:pg17`); **SQLite é proibido** em qualquer contexto, inclusive testes — testes de dados usam Testcontainers com PostgreSQL 17.

> **Revisão 1.1:** por se tratar de uma aplicação interna, a camada de API REST foi removida. O dashboard é **Blazor Web App com render mode Interactive Server**, cujos componentes consomem **serviços de aplicação** que usam o **`DbContext` do EF Core diretamente** (sem padrão Repository). Os Workers Playwright continuam como processos independentes e compartilham o mesmo banco e a mesma fila. SignalR permanece para status em tempo real.

---

## 0. Resumo Executivo

O sistema ("**ChinaMarket**", nome de trabalho) é uma plataforma web que:

1. **Coleta** (scraping) produtos de fornecedores chineses — Rakumart (`rakumart.com.br`) e AliExpress — nos grupos *Acessórios Mobile* e *Eletrônicos em Alta*.
2. **Cruza** cada produto com anúncios equivalentes no Mercado Livre e na Shopee, usando um **Motor de Match com IA** (embeddings + LLM como juiz).
3. **Calcula margens** em tempo real (câmbio USD/CNY → BRL, frete, impostos da Remessa Conforme, taxas do marketplace).
4. **Exibe oportunidades** em um dashboard, com campo "Quantidade Desejada" e botão "Comprar".
5. **Executa a compra** via robô Playwright, autenticando no fornecedor e adicionando os itens ao carrinho (com aprovação humana antes do checkout).

Princípios de projeto: **simplicidade primeiro (app interna)**, **workers desacoplados por fila**, **banco como fonte de verdade compartilhada**, **scraping observável e resiliente**, **human-in-the-loop** em qualquer ação que envolva dinheiro.

---

## 1. Diagrama Lógico da Arquitetura

```mermaid
flowchart TB
    subgraph Web["ChinaMarket.Web — Blazor Web App (Interactive Server)"]
        UI[Componentes Razor<br/>Oportunidades · Pedidos · Revisão · Ops]
        SVC[Serviços de Aplicação<br/>OpportunityService · OrderService · MatchReviewService]
        MARGIN[MarginCalculator<br/>câmbio · frete · impostos · taxas]
        MATCH[Motor de Match IA<br/>embeddings + LLM juiz]
        SCHED[Hangfire Server + Dashboard<br/>agendamento de scrapes]
        HUB[SignalR Hub<br/>OrderHub · ScrapeHub]
        AUTH[ASP.NET Identity<br/>cookie auth]
        CTX[(AppDbContext<br/>via IDbContextFactory)]
    end

    subgraph Infra["Infraestrutura de Dados"]
        PG[(PostgreSQL 17<br/>+ pgvector + TimescaleDB)]
        REDIS[(Redis<br/>cache · câmbio · locks · rate-limit)]
        MQ[[RabbitMQ<br/>filas: scrape.supplier · scrape.marketplace · match · purchase]]
        BLOB[(Object Storage<br/>screenshots · HTML snapshots · imagens)]
    end

    subgraph Workers["Workers RPA — .NET Worker Service + Playwright"]
        W1[Supplier Scraper<br/>Rakumart · AliExpress]
        W2[Marketplace Scraper<br/>Mercado Livre · Shopee]
        W3[Purchase Bot<br/>login · carrinho · checkout assistido]
        SESS[Session Manager<br/>cookies · fingerprint · proxy pool]
    end

    subgraph Ext["Serviços Externos"]
        FX[API de Câmbio<br/>AwesomeAPI / Open Exchange Rates]
        LLM[LLM API<br/>OpenAI / Azure OpenAI / Claude]
        PROXY[Provedor de Proxies Residenciais]
        CAPTCHA[Solver de CAPTCHA<br/>2Captcha / CapSolver]
        SITES[Rakumart · AliExpress · Mercado Livre · Shopee]
    end

    UI --> SVC
    UI --> AUTH
    UI <-->|circuito Blazor| HUB
    SVC --> CTX --> PG
    SVC --> MARGIN --> FX
    SVC --> MATCH --> LLM
    MARGIN --> REDIS
    SVC -->|publica PurchaseRequested| MQ
    SCHED -->|publica ScrapeRequested| MQ
    MQ --> W1 & W2 & W3
    W1 & W2 & W3 --> SESS
    SESS --> PROXY
    SESS --> CAPTCHA
    W1 & W2 & W3 --> SITES
    W1 & W2 & W3 -->|mesmo AppDbContext| PG
    W1 & W2 & W3 --> BLOB
    W3 -->|eventos de progresso<br/>Redis backplane| HUB
```

**Como os Workers falam com o SignalR sem API:** o Hub vive no processo Blazor. Os workers publicam eventos de progresso (`OrderStepChanged`, `ScrapeRunUpdated`) em um canal Redis Pub/Sub (ou na própria fila RabbitMQ) e um `BackgroundService` dentro do app Blazor consome e repassa via `IHubContext<OrderHub>`. Alternativa ainda mais simples: usar o **SignalR Redis backplane** (`AddStackExchangeRedis`) e um `HubConnection` cliente no worker. Escolha inicial: Redis Pub/Sub + `BackgroundService`, ~40 linhas.

### 1.1 Responsabilidades por componente

| Componente | Tecnologia | Responsabilidade |
|---|---|---|
| **Web (Blazor Server)** | Blazor Web App .NET 10, Interactive Server, MudBlazor, EF Core, Identity | Dashboard, serviços de aplicação injetados nos componentes, cálculo de margem, criação de pedidos, hospeda SignalR Hub e Hangfire |
| **Serviços de Aplicação** | Classes C# simples (`Scoped`/`Transient`) usando `IDbContextFactory<AppDbContext>` | Toda regra de negócio; sem Repository, sem MediatR — queries LINQ diretas no `DbContext` |
| **Scheduler** | Hangfire (servidor e dashboard dentro do app Blazor) | Agenda varreduras (ex.: fornecedores a cada 6h, marketplaces a cada 12h, câmbio a cada 15 min) |
| **Fila** | RabbitMQ (MassTransit) | Desacopla o app Web dos workers; permite retry, DLQ, priorização (`purchase` tem prioridade máxima) |
| **Supplier Scraper** | Worker Service + Microsoft.Playwright | Extrai catálogo, preço, MOQ, variações, frete estimado, avaliação do vendedor |
| **Marketplace Scraper** | Worker Service + Playwright | Busca por palavras-chave, extrai top anúncios, preço, vendidos, reputação, frete grátis |
| **Purchase Bot** | Worker Service + Playwright (headed opcional) | Login, busca SKU, seleciona variação, ajusta quantidade, adiciona ao carrinho, captura evidências |
| **Session Manager** | Biblioteca interna | Gerencia `storageState`, proxies, fingerprints, cooldowns por domínio |
| **Banco** | PostgreSQL + pgvector + TimescaleDB | Dados relacionais, embeddings de títulos, séries temporais de preço |

### 1.2 Estrutura da Solução (.NET) — simplificada

```
ChinaMarket.slnx
├── src/
│   ├── ChinaMarket.Core/              # Entidades EF, AppDbContext, Migrations, enums, MarginCalculator,
│   │                              # contratos de mensagens (PurchaseRequested, OrderStepChanged...)
│   ├── ChinaMarket.Web/               # Blazor Web App (Interactive Server): Components/, Services/, Hubs/, Hangfire
│   ├── ChinaMarket.Matching/          # Motor de Match (normalização, embeddings, LLM) — usado pela Web e pelo Worker
│   ├── ChinaMarket.Scraping.Core/     # Abstrações Playwright, SessionManager, AntiBot, Parsers, BlockDetector
│   ├── ChinaMarket.Worker.Supplier/   # Rakumart + AliExpress
│   ├── ChinaMarket.Worker.Marketplace/# Mercado Livre + Shopee
│   └── ChinaMarket.Worker.Purchase/   # Bot de compra
├── tests/
│   ├── ChinaMarket.UnitTests/         # MarginCalculator, normalizador, regras de match
│   └── ChinaMarket.ScraperTests/      # Fixtures HTML gravadas (Playwright tracing/HAR replay)
└── docker-compose.yml             # postgres, redis, rabbitmq, web, workers, seq
```

Quatro projetos foram eliminados em relação à v1.0 (`Domain`, `Application`, `Infrastructure`, `Api`). `ChinaMarket.Core` é a única dependência compartilhada entre Web e Workers: contém as entidades, o `AppDbContext` e as mensagens da fila.

### 1.3 Padrão de acesso a dados no Blazor Server

Em Blazor Server o circuito dura enquanto a aba estiver aberta, então **um `DbContext` Scoped viveria por horas** e acumularia entidades rastreadas. A regra é usar `IDbContextFactory<AppDbContext>` e criar um contexto curto por operação:

```csharp
// Program.cs
builder.Services.AddDbContextFactory<AppDbContext>(o =>
    o.UseNpgsql(cs, npg => npg.UseVector()).UseSnakeCaseNamingConvention());
builder.Services.AddScoped<OpportunityService>();
builder.Services.AddScoped<OrderService>();
builder.Services.AddSignalR();
builder.Services.AddHangfire(c => c.UsePostgreSqlStorage(cs)).AddHangfireServer();
builder.Services.AddMassTransit(x => x.UsingRabbitMq(/* ... */));

// Services/OpportunityService.cs — sem repository, DbContext direto
public sealed class OpportunityService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<PagedResult<OpportunityRow>> SearchAsync(OpportunityFilter f, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.Opportunities.AsNoTracking()
            .Include(o => o.Match).ThenInclude(m => m.SupplierProduct)
            .Include(o => o.Match).ThenInclude(m => m.MarketplaceListing)
            .Where(o => o.MarginPct >= f.MinMargin);
        if (f.Group is not null) q = q.Where(o => o.Match.SupplierProduct.Category.Group == f.Group);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(o => o.OpportunityScore)
            .Skip(f.Page * f.Size).Take(f.Size)
            .Select(o => new OpportunityRow(o.Id, o.Match.SupplierProduct.TitleRaw, /* ... */ o.MarginPct))
            .ToListAsync(ct);
        return new(rows, total);
    }
}

// Services/OrderService.cs — cria pedido e publica na fila
public sealed class OrderService(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus,
                                 MarginCalculator margin, IFxRateProvider fx)
{
    public async Task<Guid> CreateAsync(long opportunityId, int qty, Guid userId, string idemKey, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.PurchaseOrders.AnyAsync(p => p.IdempotencyKey == idemKey, ct))
            return await db.PurchaseOrders.Where(p => p.IdempotencyKey == idemKey).Select(p => p.Id).FirstAsync(ct);

        var opp = await db.Opportunities.Include(o => o.Match.SupplierProduct).FirstAsync(o => o.Id == opportunityId, ct);
        if (qty < opp.Match.SupplierProduct.Moq) throw new DomainException($"Quantidade mínima: {opp.Match.SupplierProduct.Moq}");

        var rate = await fx.GetAsync(opp.Match.SupplierProduct.Currency, ct);
        var order = PurchaseOrder.Create(userId, opp, qty, rate, idemKey, margin);
        db.PurchaseOrders.Add(order);
        await db.SaveChangesAsync(ct);
        await bus.Publish(new PurchaseRequested(order.Id), ct);
        return order.Id;
    }
}
```

```razor
@* Components/Pages/Opportunities.razor *@
@page "/oportunidades"
@inject OpportunityService Opportunities
@inject OrderService Orders
@rendermode InteractiveServer

<MudDataGrid T="OpportunityRow" ServerData="LoadAsync">
    ...
    <TemplateColumn Title="Qtd desejada">
        <CellTemplate><MudNumericField @bind-Value="_qty[context.Item.Id]" Min="1" /></CellTemplate>
    </TemplateColumn>
    <TemplateColumn>
        <CellTemplate><MudButton OnClick="() => BuyAsync(context.Item)">Comprar</MudButton></CellTemplate>
    </TemplateColumn>
</MudDataGrid>

@code {
    private async Task BuyAsync(OpportunityRow row)
    {
        var id = await Orders.CreateAsync(row.Id, _qty[row.Id], UserId, Guid.NewGuid().ToString("N"), default);
        Nav.NavigateTo($"/pedidos/{id}");   // página assina o OrderHub e mostra a timeline
    }
}
```

Regras: `AsNoTracking` em toda leitura; um `DbContext` por método de serviço; nunca guardar entidades em campos do componente; componentes recebem DTOs/records, não entidades.

---

## 2. Modelagem Inicial do Banco de Dados

### 2.1 Diagrama ER

```mermaid
erDiagram
    PLATFORM ||--o{ SELLER : hosts
    PLATFORM ||--o{ SUPPLIER_PRODUCT : lists
    PLATFORM ||--o{ MARKETPLACE_LISTING : lists
    CATEGORY ||--o{ SUPPLIER_PRODUCT : classifies
    SELLER ||--o{ SUPPLIER_PRODUCT : sells
    SELLER ||--o{ MARKETPLACE_LISTING : sells
    SUPPLIER_PRODUCT ||--o{ PRODUCT_VARIANT : has
    SUPPLIER_PRODUCT ||--o{ PRICE_HISTORY : tracks
    MARKETPLACE_LISTING ||--o{ PRICE_HISTORY : tracks
    SUPPLIER_PRODUCT ||--o{ PRODUCT_MATCH : source
    MARKETPLACE_LISTING ||--o{ PRODUCT_MATCH : target
    PRODUCT_MATCH ||--o| OPPORTUNITY : generates
    OPPORTUNITY ||--o{ PURCHASE_ORDER : triggers
    PURCHASE_ORDER ||--o{ PURCHASE_ORDER_ITEM : contains
    PURCHASE_ORDER ||--o{ PURCHASE_EVENT : logs
    APP_USER ||--o{ PURCHASE_ORDER : places
    PLATFORM ||--o{ PLATFORM_ACCOUNT : credentials
    PLATFORM_ACCOUNT ||--o{ BOT_SESSION : uses
    PROXY ||--o{ BOT_SESSION : routes
    SCRAPE_JOB ||--o{ SCRAPE_RUN : executes

    PLATFORM { int id PK  string code  string base_url  string role "supplier|marketplace" }
    CATEGORY { int id PK  string name  string group "mobile_acc|hot_electronics"  jsonb keywords }
    SELLER { bigint id PK  int platform_id FK  string external_id  string name  decimal rating  int reviews_count  int sales_count  decimal score  timestamptz updated_at }
    SUPPLIER_PRODUCT { bigint id PK  int platform_id FK  int category_id FK  bigint seller_id FK  string external_id  string url  string title_raw  string title_normalized  vector title_embedding  jsonb attributes  int moq  decimal current_price_orig  string currency  decimal shipping_estimate_brl  decimal weight_kg  string image_url  string status  timestamptz last_scraped_at }
    PRODUCT_VARIANT { bigint id PK  bigint supplier_product_id FK  string sku  jsonb options  decimal price_orig  int stock  string selector_hint }
    MARKETPLACE_LISTING { bigint id PK  int platform_id FK  bigint seller_id FK  string external_id  string url  string title_raw  string title_normalized  vector title_embedding  jsonb attributes  decimal current_price_brl  int sold_count  decimal rating  bool free_shipping  string listing_type  string image_url  timestamptz last_scraped_at }
    PRICE_HISTORY { bigint id PK  string entity_type  bigint entity_id  decimal price  string currency  decimal price_brl  decimal fx_rate  int sold_count  timestamptz captured_at }
    PRODUCT_MATCH { bigint id PK  bigint supplier_product_id FK  bigint marketplace_listing_id FK  decimal similarity_score  decimal llm_confidence  string status "auto|confirmed|rejected|review"  string method  jsonb llm_rationale  uuid reviewed_by  timestamptz created_at }
    OPPORTUNITY { bigint id PK  bigint product_match_id FK  decimal cost_unit_brl  decimal landed_cost_brl  decimal sell_price_brl  decimal marketplace_fee_brl  decimal net_margin_brl  decimal margin_pct  decimal demand_score  decimal opportunity_score  timestamptz computed_at }
    PURCHASE_ORDER { uuid id PK  uuid user_id FK  bigint opportunity_id FK  int platform_id FK  string status  int requested_qty  decimal est_total_brl  decimal fx_rate_locked  string idempotency_key  timestamptz created_at  timestamptz updated_at }
    PURCHASE_ORDER_ITEM { bigint id PK  uuid purchase_order_id FK  bigint product_variant_id FK  int qty  decimal unit_price_orig  decimal unit_price_brl }
    PURCHASE_EVENT { bigint id PK  uuid purchase_order_id FK  string step  string status  string message  string screenshot_url  jsonb payload  timestamptz occurred_at }
    APP_USER { uuid id PK  string email  string password_hash  string role  timestamptz created_at }
    PLATFORM_ACCOUNT { int id PK  int platform_id FK  string login_encrypted  string secret_ref "KeyVault ref"  string status  timestamptz last_login_ok }
    PROXY { int id PK  string host  int port  string type "residential|datacenter"  string country  int health_score  timestamptz last_used_at  timestamptz banned_until }
    BOT_SESSION { uuid id PK  int platform_account_id FK  int proxy_id FK  jsonb storage_state_encrypted  jsonb fingerprint  string status  int requests_count  timestamptz expires_at }
    SCRAPE_JOB { int id PK  string job_type  int platform_id FK  int category_id FK  string cron  jsonb params  bool enabled }
    SCRAPE_RUN { bigint id PK  int scrape_job_id FK  string status  int items_found  int items_failed  int blocks_detected  timestamptz started_at  timestamptz finished_at  text error }
    FX_RATE { bigint id PK  string pair "USDBRL|CNYBRL"  decimal rate  string source  timestamptz captured_at }
```

### 2.2 DDL das tabelas principais (PostgreSQL)

```sql
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS timescaledb;

CREATE TABLE platform (
    id          SMALLSERIAL PRIMARY KEY,
    code        VARCHAR(20) UNIQUE NOT NULL,      -- RAKUMART, ALIEXPRESS, MERCADOLIVRE, SHOPEE
    base_url    TEXT NOT NULL,
    role        VARCHAR(12) NOT NULL CHECK (role IN ('supplier','marketplace'))
);

CREATE TABLE seller (
    id             BIGSERIAL PRIMARY KEY,
    platform_id    SMALLINT NOT NULL REFERENCES platform(id),
    external_id    VARCHAR(100) NOT NULL,
    name           TEXT,
    rating         NUMERIC(3,2),
    reviews_count  INT DEFAULT 0,
    sales_count    INT DEFAULT 0,
    score          NUMERIC(5,2),                   -- score composto calculado
    updated_at     TIMESTAMPTZ DEFAULT now(),
    UNIQUE (platform_id, external_id)
);

CREATE TABLE supplier_product (
    id                   BIGSERIAL PRIMARY KEY,
    platform_id          SMALLINT NOT NULL REFERENCES platform(id),
    category_id          INT REFERENCES category(id),
    seller_id            BIGINT REFERENCES seller(id),
    external_id          VARCHAR(100) NOT NULL,
    url                  TEXT NOT NULL,
    title_raw            TEXT NOT NULL,
    title_normalized     TEXT NOT NULL,
    title_embedding      VECTOR(1536),
    attributes           JSONB DEFAULT '{}',       -- {brand, model, capacity, color, compat:[...]}
    moq                  INT DEFAULT 1,
    current_price_orig   NUMERIC(12,4) NOT NULL,
    currency             CHAR(3) NOT NULL,         -- USD, CNY, BRL
    shipping_estimate_brl NUMERIC(12,2),
    weight_kg            NUMERIC(8,3),
    image_url            TEXT,
    status               VARCHAR(20) DEFAULT 'active',
    last_scraped_at      TIMESTAMPTZ,
    UNIQUE (platform_id, external_id)
);
CREATE INDEX ix_supplier_product_embedding
    ON supplier_product USING hnsw (title_embedding vector_cosine_ops);

CREATE TABLE marketplace_listing (
    id                 BIGSERIAL PRIMARY KEY,
    platform_id        SMALLINT NOT NULL REFERENCES platform(id),
    seller_id          BIGINT REFERENCES seller(id),
    external_id        VARCHAR(100) NOT NULL,
    url                TEXT NOT NULL,
    title_raw          TEXT NOT NULL,
    title_normalized   TEXT NOT NULL,
    title_embedding    VECTOR(1536),
    attributes         JSONB DEFAULT '{}',
    current_price_brl  NUMERIC(12,2) NOT NULL,
    sold_count         INT,
    rating             NUMERIC(3,2),
    free_shipping      BOOLEAN DEFAULT FALSE,
    listing_type       VARCHAR(20),               -- classico|premium|full
    image_url          TEXT,
    last_scraped_at    TIMESTAMPTZ,
    UNIQUE (platform_id, external_id)
);
CREATE INDEX ix_listing_embedding
    ON marketplace_listing USING hnsw (title_embedding vector_cosine_ops);

-- Série temporal (hypertable) para histórico de preços
CREATE TABLE price_history (
    entity_type   VARCHAR(20) NOT NULL,           -- supplier_product | marketplace_listing
    entity_id     BIGINT NOT NULL,
    price         NUMERIC(12,4) NOT NULL,
    currency      CHAR(3) NOT NULL,
    price_brl     NUMERIC(12,2) NOT NULL,
    fx_rate       NUMERIC(12,6),
    sold_count    INT,
    captured_at   TIMESTAMPTZ NOT NULL DEFAULT now()
);
SELECT create_hypertable('price_history', 'captured_at');
CREATE INDEX ix_price_history_entity ON price_history (entity_type, entity_id, captured_at DESC);

CREATE TABLE product_match (
    id                      BIGSERIAL PRIMARY KEY,
    supplier_product_id     BIGINT NOT NULL REFERENCES supplier_product(id),
    marketplace_listing_id  BIGINT NOT NULL REFERENCES marketplace_listing(id),
    similarity_score        NUMERIC(5,4) NOT NULL, -- cosseno do embedding
    llm_confidence          NUMERIC(5,4),
    status                  VARCHAR(12) NOT NULL DEFAULT 'review'
                            CHECK (status IN ('auto','confirmed','rejected','review')),
    method                  VARCHAR(30),           -- embedding|embedding+llm|manual
    llm_rationale           JSONB,
    reviewed_by             UUID,
    created_at              TIMESTAMPTZ DEFAULT now(),
    UNIQUE (supplier_product_id, marketplace_listing_id)
);

CREATE TABLE opportunity (
    id                   BIGSERIAL PRIMARY KEY,
    product_match_id     BIGINT NOT NULL REFERENCES product_match(id),
    cost_unit_brl        NUMERIC(12,2) NOT NULL,
    landed_cost_brl      NUMERIC(12,2) NOT NULL,   -- custo + frete + impostos
    sell_price_brl       NUMERIC(12,2) NOT NULL,
    marketplace_fee_brl  NUMERIC(12,2) NOT NULL,
    net_margin_brl       NUMERIC(12,2) NOT NULL,
    margin_pct           NUMERIC(6,2) NOT NULL,
    demand_score         NUMERIC(5,2),
    opportunity_score    NUMERIC(5,2),
    computed_at          TIMESTAMPTZ DEFAULT now()
);

CREATE TABLE purchase_order (
    id               UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    user_id          UUID NOT NULL REFERENCES app_user(id),
    opportunity_id   BIGINT NOT NULL REFERENCES opportunity(id),
    platform_id      SMALLINT NOT NULL REFERENCES platform(id),
    status           VARCHAR(30) NOT NULL DEFAULT 'Created',
    requested_qty    INT NOT NULL CHECK (requested_qty > 0),
    est_total_brl    NUMERIC(12,2) NOT NULL,
    fx_rate_locked   NUMERIC(12,6) NOT NULL,
    idempotency_key  VARCHAR(64) UNIQUE NOT NULL,
    created_at       TIMESTAMPTZ DEFAULT now(),
    updated_at       TIMESTAMPTZ DEFAULT now()
);

CREATE TABLE purchase_event (
    id                 BIGSERIAL PRIMARY KEY,
    purchase_order_id  UUID NOT NULL REFERENCES purchase_order(id),
    step               VARCHAR(40) NOT NULL,       -- Queued, SessionAcquired, LoggedIn, ProductOpened, VariantSelected, QtySet, AddedToCart, CartVerified, AwaitingApproval, CheckoutDone, Failed
    status             VARCHAR(12) NOT NULL,       -- ok|warn|error
    message            TEXT,
    screenshot_url     TEXT,
    payload            JSONB,
    occurred_at        TIMESTAMPTZ DEFAULT now()
);
```

### 2.3 Fórmula de margem (serviço `MarginCalculator`)

```
custo_unit_brl     = preço_orig × fx_rate(moeda→BRL)  [Redis, TTL 15 min]
frete_unit_brl     = frete_estimado / qty  (Rakumart: consolidado por kg; AliExpress: por item)
imposto_brl        = (custo + frete) × 0.60 (II Remessa Conforme, faixa > US$50)
                   + ICMS 17% "por dentro"   → parametrizável por UF na tabela tax_rule
landed_cost_brl    = custo_unit + frete_unit + imposto
taxa_marketplace   = sell_price × comissão (ML clássico ≈ 12–14%, premium ≈ 17%; Shopee ≈ 20% + R$4 fixo)
                   + custo fixo ML para itens < R$79
net_margin_brl     = sell_price − landed_cost − taxa_marketplace − frete_saída
margin_pct         = net_margin_brl / landed_cost_brl
opportunity_score  = 0.45·norm(margin_pct) + 0.35·norm(sold_count_30d) + 0.20·seller_score
```

> Todas as alíquotas/comissões ficam em tabela `tax_rule` / `fee_rule` versionada por data, nunca hard-coded.

### 2.4 Score do vendedor

```
seller_score = 0.5·rating_norm + 0.3·log10(sales_count+1)/log10(max_sales) + 0.2·min(reviews_count/500, 1)
```

---

## 3. Motor de Match com IA (título AliExpress ↔ título Mercado Livre)

### 3.1 O problema

Títulos de fornecedores são longos, em inglês/chinês traduzido, repletos de keywords ("*Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter Toys Gift*"). Títulos do ML são curtos, em português e variáveis ("*Drone E88 Pro Câmera Dupla 4k Com 2 Baterias Dobrável*"). Um match por string é inviável. A solução é um **funil em 4 estágios**, barato nos primeiros e caro (LLM) apenas nos candidatos finais.

### 3.2 Pipeline

```mermaid
flowchart LR
    A[Produto do fornecedor] --> B[1. Normalização<br/>+ extração de atributos]
    B --> C[2. Geração de queries<br/>em PT-BR]
    C --> D[Marketplace Scraper<br/>busca top-N anúncios]
    D --> E[3. Recuperação vetorial<br/>pgvector cosine ≥ 0.80]
    E --> F{4. Filtro determinístico<br/>atributos críticos batem?}
    F -- não --> X[Rejeitado]
    F -- sim --> G[5. LLM Juiz<br/>JSON: is_same, confidence, rationale]
    G --> H{confidence}
    H -- "≥ 0.90" --> I[status = auto]
    H -- "0.70–0.89" --> J[status = review<br/>fila humana no dashboard]
    H -- "< 0.70" --> X
    I & J --> K[(product_match)]
```

**Estágio 1 — Normalização e extração de atributos (C# puro, custo zero)**
- Lowercase, remoção de acentos/emoji, remoção de *stopwords de marketing* ("frete grátis", "promoção", "original", "hot sale", "2024").
- Extração por regex de atributos estruturados: modelo (`E88`, `E99`, `K3`), capacidade (`10000mAh`), compatibilidade (`iPhone 15 Pro Max`, `Galaxy A54`), quantidade (`kit 3`, `2 baterias`), tecnologia (`4K`, `TWS`, `Bluetooth 5.3`, `Type-C`).
- Resultado vai para `attributes JSONB` e alimenta o filtro do estágio 4.
- Dicionário de sinônimos PT/EN/ZH mantido em tabela (`capinha ↔ case ↔ 手机壳`, `película ↔ screen protector ↔ tempered glass`).

**Estágio 2 — Geração de queries**
- Template: `{tipo_produto} {modelo} {atributo_chave}` → ex.: `"drone e88 pro câmera dupla"`, `"fone tws bluetooth 5.3"`.
- Opcional: LLM barato gera 3 variações de busca em português (cacheadas por produto).

**Estágio 3 — Recuperação vetorial**
- Embeddings com `text-embedding-3-small` (OpenAI/Azure) ou modelo local `bge-m3` via **ONNX Runtime** em C# (multilíngue, roda sem custo por chamada).
- Consulta pgvector: `ORDER BY title_embedding <=> @query LIMIT 20 WHERE 1 - (title_embedding <=> @query) >= 0.80`.

**Estágio 4 — Filtro determinístico (guarda-corpo contra alucinação)**
- Regras rígidas: modelo extraído deve coincidir se ambos tiverem; capacidade/compatibilidade não podem conflitar; faixa de preço plausível (`preço_ml > landed_cost × 0.6`).
- Elimina ~70% dos falsos positivos antes de gastar tokens.

**Estágio 5 — LLM como juiz**
- Prompt com *structured output* (JSON Schema) usando `Microsoft.Extensions.AI` (`IChatClient`) — abstração que permite trocar OpenAI ↔ Azure OpenAI ↔ Anthropic ↔ Ollama local sem alterar código.
- Entrada: título + atributos + imagem principal (modelo multimodal, opcional mas eleva muito a precisão em capinhas/películas).
- Saída: `{ "is_same_product": bool, "confidence": 0.0–1.0, "differences": [...], "rationale": "..." }`.
- *Few-shot* com 8–10 exemplos reais de cada grupo; cache da resposta por hash (título_fornecedor + título_ml) no Redis por 30 dias.

**Estágio 6 — Aprendizado contínuo**
- Cada confirmação/rejeição humana no dashboard vira exemplo rotulado.
- Semanalmente: recalcula thresholds e, com > 2.000 rótulos, treina um classificador leve com **ML.NET** (features: cosseno, nº de atributos coincidentes, razão de preço, diff de tokens) que substitui o LLM nos casos fáceis.

### 3.3 Esqueleto C#

```csharp
public sealed record MatchVerdict(bool IsSameProduct, double Confidence,
                                  string[] Differences, string Rationale);

public sealed class ProductMatchingEngine(
    ITitleNormalizer normalizer,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IListingVectorRepository vectorRepo,
    IAttributeRuleFilter ruleFilter,
    IChatClient llm,
    IDistributedCache cache)
{
    public async Task<IReadOnlyList<ProductMatch>> MatchAsync(SupplierProduct sp, CancellationToken ct)
    {
        var norm = normalizer.Normalize(sp.TitleRaw);                       // estágio 1
        var emb  = await embedder.GenerateEmbeddingVectorAsync(norm.Text, ct);
        var candidates = await vectorRepo.NearestAsync(emb, top: 20, minCos: 0.80, ct); // estágio 3

        var results = new List<ProductMatch>();
        foreach (var c in candidates.Where(c => ruleFilter.Passes(norm.Attributes, c.Attributes))) // estágio 4
        {
            var verdict = await JudgeAsync(sp, c, ct);                        // estágio 5
            if (verdict.Confidence < 0.70) continue;

            results.Add(new ProductMatch(sp.Id, c.Id, c.Similarity, verdict.Confidence,
                status: verdict.Confidence >= 0.90 ? MatchStatus.Auto : MatchStatus.Review,
                rationale: verdict));
        }
        return results;
    }

    private async Task<MatchVerdict> JudgeAsync(SupplierProduct sp, ListingCandidate c, CancellationToken ct)
    {
        var key = $"match:{Hash(sp.TitleRaw)}:{Hash(c.TitleRaw)}";
        if (await cache.GetAsync<MatchVerdict>(key, ct) is { } cached) return cached;

        var prompt = $$"""
            Você é um especialista em catálogo de e-commerce. Decida se os dois anúncios são o MESMO produto
            (mesmo modelo, mesma variação/compatibilidade, mesmo conteúdo do kit). Ignore marketing.
            Produto A (fornecedor): {{sp.TitleRaw}} | atributos: {{sp.AttributesJson}}
            Produto B (marketplace): {{c.TitleRaw}} | atributos: {{c.AttributesJson}}
            Responda apenas no JSON do schema.
            """;

        var verdict = await llm.GetResponseAsync<MatchVerdict>(prompt, cancellationToken: ct); // structured output
        await cache.SetAsync(key, verdict.Result, TimeSpan.FromDays(30), ct);
        return verdict.Result;
    }
}
```

---

## 4. Pipeline de Compra — do clique "Comprar" ao carrinho

### 4.1 Fluxograma ponta a ponta

```mermaid
sequenceDiagram
    autonumber
    actor U as Usuário (Dashboard)
    participant FE as Componente Blazor (Server)
    participant OS as OrderService
    participant DB as PostgreSQL
    participant MQ as RabbitMQ (purchase)
    participant W as Purchase Worker
    participant SM as Session Manager
    participant S as Rakumart / AliExpress
    participant HUB as SignalR OrderHub

    U->>FE: Define "Quantidade Desejada" e clica Comprar
    FE->>OS: CreateAsync(opportunityId, qty, userId, idempotencyKey)
    OS->>OS: Valida qty ≥ MOQ, estoque, usuário autorizado
    OS->>OS: Recalcula margem com câmbio atual (trava fx_rate_locked)
    OS->>DB: INSERT purchase_order (status=Created)
    OS->>MQ: Publica PurchaseRequested
    OS-->>FE: orderId
    FE->>FE: Navega para /pedidos/{orderId}
    FE->>HUB: Assina grupo order:{orderId}

    MQ->>W: Consome PurchaseRequested
    W->>DB: status=Queued → Running (lock otimista)
    W->>SM: AcquireSession(platform)
    SM->>SM: Escolhe conta + proxy saudável + fingerprint<br/>Carrega storageState (cookies)
    SM-->>W: BrowserContext pronto
    W->>S: Abre página inicial
    alt Sessão expirada
        W->>S: Login (usuário/senha do KeyVault)
        S-->>W: CAPTCHA / 2FA?
        W->>HUB: Evento AwaitingHuman (screenshot)
        U->>FE: Resolve CAPTCHA/2FA via VNC ou informa código
        W->>SM: Persiste novo storageState
    end
    W->>HUB: LoggedIn
    W->>S: Navega até URL do produto
    W->>S: Seleciona variação (SKU via selector_hint)
    W->>S: Define quantidade
    W->>S: Clica "Adicionar ao carrinho"
    W->>S: Abre carrinho e valida item/qty/preço
    W->>W: Compara preço atual × preço esperado (tolerância 5%)
    alt Preço divergente
        W->>DB: status=PriceChanged
        W->>HUB: Solicita reaprovação
    else OK
        W->>DB: status=AddedToCart + purchase_event + screenshot
        W->>HUB: AddedToCart (total, screenshot)
    end
    U->>FE: Revisa carrinho e clica "Aprovar checkout"
    FE->>OS: ApproveCheckoutAsync(orderId)
    OS->>DB: status=CheckoutApproved
    OS->>MQ: CheckoutApproved
    MQ->>W: Worker retoma sessão
    W->>S: Avança para checkout (endereço/frete) — PARA antes do pagamento
    W->>HUB: AwaitingPayment (link + screenshot)
    U->>S: Conclui pagamento manualmente (PIX/cartão)
    W->>DB: status=Completed
```

### 4.2 Máquina de estados do pedido

```mermaid
stateDiagram-v2
    [*] --> Created
    Created --> Queued: publicado na fila
    Queued --> Running: worker assumiu
    Running --> AwaitingHuman: CAPTCHA / 2FA
    AwaitingHuman --> Running: resolvido
    Running --> PriceChanged: preço fora da tolerância
    PriceChanged --> Running: usuário reaprovou
    PriceChanged --> Cancelled
    Running --> AddedToCart
    AddedToCart --> CheckoutApproved: usuário aprovou
    CheckoutApproved --> AwaitingPayment: bot parou antes do pagamento
    AwaitingPayment --> Completed: pagamento confirmado
    Running --> Failed: erro após 3 tentativas
    Running --> CheckoutApproved: cotação Rakumart retornou
    AwaitingHuman --> Failed: timeout sem intervenção
    AwaitingHuman --> Cancelled
    Failed --> Queued: retry manual
    AddedToCart --> Cancelled
    AwaitingPayment --> Cancelled
    Completed --> [*]
    Cancelled --> [*]
```

### 4.3 Regras de segurança do pipeline

| Regra | Implementação |
|---|---|
| **Idempotência** | `idempotency_key` único por (usuário, oportunidade, minuto); `OrderService` devolve o mesmo `orderId` em duplo clique e o botão fica desabilitado durante o `await` |
| **Human-in-the-loop** | O bot **nunca** conclui pagamento. Dois pontos de aprovação: após carrinho e antes do pagamento |
| **Trava de câmbio** | `fx_rate_locked` registrado no pedido; reaprovação obrigatória se preço no site variar > 5% |
| **Concorrência** | 1 pedido por conta/plataforma por vez (lock Redis `lock:purchase:{platform}:{account}`), evita conflito de carrinho |
| **Evidências** | Screenshot + trace Playwright em cada passo salvo no Object Storage e vinculado em `purchase_event` |
| **Retry** | Polly: 3 tentativas com backoff exponencial; falha de seletor → DLQ + alerta; falha de rede → nova sessão/proxy |
| **Segredos** | Credenciais em Azure Key Vault / HashiCorp Vault; `storage_state` criptografado com Data Protection API |
| **Timeout** | Job de compra expira em 15 min; estado volta para `Failed` com motivo |

### 4.4 Especificidades por fornecedor

- **Rakumart**: sistema de *agente de compras* — o carrinho gera uma **cotação** que a equipe Rakumart confirma (preço final, frete internacional, taxa de serviço). O bot deve parar em "Enviar pedido para cotação" e um job de polling (`RakumartQuoteWatcher`) acompanha o status da cotação e notifica quando o pagamento é liberado.
- **AliExpress**: checkout direto. Atenção a *pop-ups de cupom*, seleção de "enviar de: China" vs "Brasil", e à aba de variações que muda DOM por país. Usar seletores por `data-*`/texto e `getByRole`, nunca XPath absoluto.

---

## 5. Estratégia Anti-Bot

### 5.1 Camadas de defesa

```mermaid
flowchart TB
    subgraph L1["Camada 1 — Identidade do navegador"]
        A1[Playwright + Chromium persistente por conta]
        A2[Fingerprint coerente: UA · viewport · timezone America/Sao_Paulo · locale pt-BR · WebGL · fontes]
        A3[Plugin stealth: patch navigator.webdriver, chrome.runtime, permissions]
    end
    subgraph L2["Camada 2 — Rede"]
        B1[Pool de proxies residenciais BR para ML/Shopee]
        B2[Proxies residenciais BR/US para AliExpress; Rakumart = IP fixo confiável]
        B3[Sticky session: mesmo IP por sessão por ≥ 30 min]
        B4[Health score por proxy; quarentena ao detectar bloqueio]
    end
    subgraph L3["Camada 3 — Comportamento"]
        C1[Rate limit por domínio: token bucket no Redis]
        C2[Jitter humano: delays 1,5–6 s, scroll, mouse move, digitação com ritmo]
        C3[Horários plausíveis, volume diário limitado por conta]
        C4[Navegação orgânica: home → busca → produto, não URL direta sempre]
    end
    subgraph L4["Camada 4 — Sessões"]
        D1[storageState por conta/plataforma, criptografado no DB]
        D2[Reuso de cookies válidos; login apenas quando expirar]
        D3[Rotação de conta quando requests_count > limite]
        D4[Detecção de bloqueio: 403 · 429 · captcha · redirect login · DOM vazio]
    end
    subgraph L5["Camada 5 — Fallback"]
        E1[Solver de CAPTCHA via API]
        E2[Fila humana: screenshot + VNC no dashboard]
        E3[Circuit breaker por domínio: pausa 30–120 min após N bloqueios]
        E4[Fontes alternativas: API oficial ML quando possível]
    end
    L1 --> L2 --> L3 --> L4 --> L5
```

### 5.2 Política por site

| Site | Agressividade | Estratégia recomendada |
|---|---|---|
| **Mercado Livre** | Alta (Akamai/Cloudflare-like, bloqueia datacenter) | **Preferir a API oficial** (`/sites/MLB/search`, `/items/{id}`) com OAuth — é legítima, gratuita e retorna `sold_quantity` e reputação. Scraping Playwright só como fallback com proxies residenciais BR, ≤ 1 req/3 s |
| **Shopee** | Muito alta (anti-bot proprietário, JS challenge, exige login para muitos dados) | Playwright headed-like (`--headless=new`), proxy residencial BR, sessões logadas persistentes, volume baixo (≤ 300 páginas/dia/conta). Interceptar respostas XHR (`/api/v4/search/search_items`) em vez de parsear DOM |
| **AliExpress** | Alta (slider CAPTCHA, geolocalização de preço) | Fixar `aep_usuc_f` (país/moeda BRL) no cookie, proxy residencial, interceptar JSON embutido `window._d_c_.DCData` / `runParams`; solver para slider |
| **Rakumart** | Baixa (site de agente, poucos bots) | Sessão única com IP fixo, comportamento respeitoso; considerar contato comercial para **API/planilha de catálogo** — elimina scraping |

### 5.3 Componentes .NET

```csharp
public interface ISessionManager
{
    Task<BotSession> AcquireAsync(PlatformCode platform, SessionPurpose purpose, CancellationToken ct);
    Task ReleaseAsync(BotSession session, SessionOutcome outcome, CancellationToken ct);
}

public sealed class PlaywrightSessionFactory(IProxyPool proxies, IFingerprintStore fingerprints,
                                             ISessionStateStore states, IDataProtector protector)
{
    public async Task<IBrowserContext> CreateContextAsync(IBrowser browser, BotSession s, CancellationToken ct)
    {
        var fp = s.Fingerprint;
        var ctx = await browser.NewContextAsync(new()
        {
            UserAgent = fp.UserAgent,
            ViewportSize = new() { Width = fp.Width, Height = fp.Height },
            Locale = "pt-BR",
            TimezoneId = "America/Sao_Paulo",
            Geolocation = new() { Latitude = -27.10, Longitude = -52.61 },
            Permissions = ["geolocation"],
            Proxy = new() { Server = s.Proxy.Url, Username = s.Proxy.User, Password = s.Proxy.Pass },
            StorageState = s.StorageStateJson is null ? null : protector.Unprotect(s.StorageStateJson),
            ExtraHTTPHeaders = new Dictionary<string,string> { ["Accept-Language"] = "pt-BR,pt;q=0.9,en;q=0.8" }
        });
        await ctx.AddInitScriptAsync(StealthScripts.Default); // remove navigator.webdriver etc.
        return ctx;
    }
}

// Rate limit por domínio (token bucket em Redis) — usado por todos os workers
public sealed class DomainThrottle(IConnectionMultiplexer redis)
{
    public async Task WaitAsync(string domain, CancellationToken ct)
    {
        while (!await TryTakeTokenAsync(domain)) await Task.Delay(Random.Shared.Next(800, 2500), ct);
    }
}

// Detecção de bloqueio → alimenta circuit breaker e health do proxy
public sealed class BlockDetector
{
    public BlockSignal Inspect(IResponse? resp, string html) => resp?.Status switch
    {
        403 or 429 => BlockSignal.HardBlock,
        _ when html.Contains("captcha", StringComparison.OrdinalIgnoreCase) => BlockSignal.Captcha,
        _ when html.Length < 2_000 => BlockSignal.SuspiciousEmpty,
        _ => BlockSignal.None
    };
}
```

**Regras operacionais**
- Uma **identidade = (conta, fingerprint, proxy sticky, storageState)**; nunca misturar cookies de uma identidade com IP de outra.
- Proxies: mínimo 20 IPs residenciais BR rotativos para marketplaces; custo estimado R$ 150–400/mês (5–10 GB).
- Circuit breaker (Polly) por domínio: 5 bloqueios em 10 min → pausa 30 min → dobra a cada reincidência.
- Todos os seletores ficam em arquivos `selectors.{site}.json` versionados; teste *smoke* diário (Hangfire) abre 1 página por site e alerta no Slack/Telegram quando o DOM muda.
- Observabilidade: OpenTelemetry → Grafana/Seq; métricas `scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`, `avg_page_time`.

### 5.4 Conformidade

Scraping de dados públicos para comparação de preços é prática de mercado, mas os Termos de Uso de ML/Shopee/AliExpress restringem automação. Recomendações: usar a **API oficial do Mercado Livre** sempre que possível; não coletar dados pessoais (LGPD); volume respeitoso; contas de bot dedicadas (não a conta pessoal dos sócios) para isolar risco de banimento; avaliar com Rakumart uma integração oficial.

---

## 6. Frontend — Dashboard

**Telas principais**

1. **Oportunidades** — tabela com filtros (grupo, plataforma, margem mínima, score, vendidos/30d), colunas: imagem, título fornecedor, título ML/Shopee, custo landed, preço venda, margem R$/%, score, confiança do match, **Qtd desejada** (input numérico com validação de MOQ) e botão **Comprar** (abre modal de confirmação com total estimado e câmbio travado).
2. **Detalhe do produto** — gráfico de histórico de preço (fornecedor × marketplace), distribuição de vendedores, link para todos os anúncios correlatos, botão "Confirmar/Rejeitar match".
3. **Fila de revisão de match** — lado a lado com imagens; ações rápidas (teclado) alimentam o aprendizado.
4. **Pedidos** — timeline com eventos e screenshots em tempo real (SignalR); botões "Aprovar checkout", "Cancelar", "Resolver CAPTCHA" (iframe noVNC opcional).
5. **Operações** — saúde dos scrapers, proxies, taxa de bloqueio, últimas execuções (Hangfire dashboard embutido).

Stack: **Blazor Web App (.NET 10, Interactive Server) + MudBlazor**. Gráficos: ApexCharts (Blazor-ApexCharts). Autenticação: ASP.NET Identity com cookie (usuários internos cadastrados via seed).

### 6.1 Biblioteca de UI — MudBlazor

MudBlazor é a biblioteca de componentes oficial do projeto: Material Design, 100% C# (sem dependência de JS próprio), `MudDataGrid` com paginação server-side, tema claro/escuro e excelente integração com `EditForm`/FluentValidation.

**Pacotes NuGet (ChinaMarket.Web)**

```
MudBlazor                 8.x
Blazor-ApexCharts         3.x   (gráficos de histórico de preço)
FluentValidation          11.x  (validação de formulários via MudForm)
```

**Bootstrap (`Program.cs` / `App.razor`)**

```csharp
builder.Services.AddMudServices(cfg =>
{
    cfg.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomRight;
    cfg.SnackbarConfiguration.VisibleStateDuration = 4000;
});
```

```razor
@* App.razor *@
<link href="_content/MudBlazor/MudBlazor.min.css" rel="stylesheet" />
<script src="_content/MudBlazor/MudBlazor.min.js"></script>

@* MainLayout.razor *@
<MudThemeProvider Theme="ChinaMarketTheme.Default" @bind-IsDarkMode="_dark" />
<MudPopoverProvider /> <MudDialogProvider /> <MudSnackbarProvider />
<MudLayout>
    <MudAppBar Elevation="1">ChinaMarket <MudSpacer/> <MudIconButton Icon="@Icons.Material.Filled.DarkMode" OnClick="() => _dark = !_dark"/></MudAppBar>
    <MudDrawer @bind-Open="_drawer" ClipMode="DrawerClipMode.Always"><NavMenu/></MudDrawer>
    <MudMainContent><MudContainer MaxWidth="MaxWidth.ExtraExtraLarge" Class="pa-4">@Body</MudContainer></MudMainContent>
</MudLayout>
```

**Mapa tela → componentes MudBlazor**

| Tela | Componentes |
|---|---|
| Oportunidades | `MudDataGrid` (ServerData, virtualização, filtros por coluna), `MudChip` para grupo/plataforma, `MudProgressLinear` para margem %, `MudNumericField` (Qtd desejada, Min=MOQ), `MudButton` Comprar → `MudDialog` de confirmação, `MudBadge` de confiança do match |
| Detalhe do produto | `MudGrid`/`MudPaper`, `ApexChart` (linha dupla fornecedor × marketplace), `MudTable` de anúncios correlatos, `MudRating` (vendedor), `MudTabs` (Variações, Histórico, Matches) |
| Revisão de match | `MudCarousel`/`MudImage` lado a lado, `MudButtonGroup` Confirmar/Rejeitar, `MudExpansionPanels` com `llm_rationale`, atalhos de teclado via `@onkeydown` |
| Pedidos | `MudTimeline` (eventos do `OrderHub`), `MudImage` com screenshot em `MudDialog` (lightbox), `MudStepper` para o estado do pedido, `MudAlert` para `PriceChanged`/`AwaitingHuman` |
| Operações | `MudSimpleTable` de `scrape_run`, `MudProgressCircular` por worker, `MudChipSet` de saúde de proxies, link para `/hangfire` |
| Global | `MudSnackbar` para feedback de ações, `MudOverlay` durante chamadas longas, `MudThemeProvider` com paleta própria (`ChinaMarketTheme`) |

**Convenções**

- Páginas usam `@rendermode InteractiveServer`; componentes de grid recebem `Func<GridState<T>, Task<GridData<T>>>` que chama o serviço de aplicação — nunca o `DbContext` direto no `.razor`.
- Diálogos são componentes separados em `Components/Dialogs/` e retornam `DialogResult`.
- Toda ação de escrita mostra `Snackbar` de sucesso/erro e desabilita o botão enquanto `_busy == true`.
- Tema centralizado em `Theme/ChinaMarketTheme.cs` (`PaletteLight`/`PaletteDark`, tipografia Inter).

**Serviços de aplicação (substituem os endpoints REST)**

| Serviço | Métodos principais | Usado em |
|---|---|---|
| `OpportunityService` | `SearchAsync(filter)`, `GetDetailAsync(id)`, `GetPriceHistoryAsync(productId, days)` | Oportunidades, Detalhe |
| `MatchReviewService` | `GetPendingAsync()`, `ConfirmAsync(id, userId)`, `RejectAsync(id, userId)` | Fila de revisão |
| `OrderService` | `CreateAsync(...)`, `ApproveCheckoutAsync(id)`, `CancelAsync(id)`, `ResolveCaptchaAsync(id, code)`, `GetTimelineAsync(id)` | Oportunidades, Pedidos |
| `ScrapeOpsService` | `RunJobNowAsync(jobId)`, `GetRecentRunsAsync()`, `GetProxyHealthAsync()` | Operações |
| `OrderHub` (SignalR) | grupo `order:{id}` → `OrderStepChanged(step, status, screenshotUrl)` | Página de pedido |
| `ScrapeHub` (SignalR) | `ScrapeRunUpdated(runId, itemsFound, blocks)` | Operações |

Como o componente Blazor já roda no servidor, a página de pedido pode simplesmente injetar `IHubContext` **ou**, mais simples ainda, assinar o evento do `BackgroundService` que consome o Redis Pub/Sub e chamar `InvokeAsync(StateHasChanged)`. Um `HubConnection` cliente só é necessário se no futuro houver um frontend fora do processo.

> Se um dia for preciso expor uma API (app mobile, integração externa), os mesmos serviços são reaproveitados por Minimal APIs em um projeto `ChinaMarket.Api` — a decisão de não ter API agora não fecha essa porta.

---

## 7. Infra, Deploy e Segurança

- **Containers**: Docker Compose para dev; produção em VPS (Hetzner/Contabo, 4 vCPU/8 GB); Blazor Server exige **sticky session** se houver mais de uma réplica (inicialmente 1 réplica basta). Workers Playwright em imagem `mcr.microsoft.com/playwright/dotnet:v1.4x-jammy`.
- **Escala**: cada worker consome 1 fila; escalar horizontalmente por réplica. Purchase Worker com `prefetch=1`.
- **Segredos**: Key Vault/Vault; nunca em `appsettings`. Senhas dos sites criptografadas; 2FA via TOTP armazenado no cofre para automação do login.
- **Backups**: pg_dump diário + retenção de 30 dias de `price_history` comprimido (TimescaleDB compression).
- **Logs/Trace**: Serilog → Seq; Playwright Tracing ligado em falhas.
- **CI/CD**: GitHub Actions — build, testes unitários, testes de scraper contra fixtures HAR, publish de imagens.

---

## 8. Roadmap de Implementação

| Fase | Duração | Entregas |
|---|---|---|
| **0 — Fundação** | 1 sem | Solução .NET (Core + Web + Workers), Docker Compose, Postgres+pgvector, RabbitMQ, Hangfire, Identity, CI |
| **1 — Sourcing** | 2 sem | Scraper Rakumart + AliExpress (Grupo 1), SessionManager, proxies, histórico de preços |
| **2 — Benchmark** | 2 sem | API ML oficial + scraper Shopee, seller score, câmbio em tempo real, MarginCalculator |
| **3 — Match IA** | 2 sem | Normalizador, embeddings, pgvector, LLM juiz, fila de revisão |
| **4 — Dashboard** | 2 sem | Telas de oportunidades, detalhe, revisão, gráficos |
| **5 — Compra** | 3 sem | Purchase Worker, máquina de estados, SignalR, aprovação humana, evidências |
| **6 — Hardening** | 2 sem | Anti-bot avançado, circuit breakers, alertas de DOM, observabilidade, Grupo 2 (drones) |

**Total estimado: ~14 semanas** para 1–2 desenvolvedores.

---

## 9. Riscos e Mitigações

| Risco | Impacto | Mitigação |
|---|---|---|
| Mudança de DOM nos sites | Scrapers quebram | Seletores externos versionados, smoke test diário, interceptação de XHR/JSON em vez de DOM |
| Banimento de contas/IPs | Para a operação | Contas dedicadas, proxies residenciais, circuit breaker, API oficial ML |
| Falso positivo no match | Compra errada | Filtro determinístico + LLM + threshold de revisão humana; compra sempre aprovada por humano |
| Variação cambial/impostos | Margem irreal | Câmbio travado por pedido, tabela de regras fiscais versionada, tolerância de 5% |
| Custo de LLM | Opex alto | Funil (só ~5% dos pares chegam ao LLM), cache 30 dias, migração para ML.NET |
| Questões legais (ToS) | Jurídico | Dados públicos, volume respeitoso, API oficial, sem dados pessoais |

---

## 10. Decisões Arquiteturais (ADR resumido)

| # | Decisão | Alternativas | Motivo |
|---|---|---|---|
| 1 | PostgreSQL + pgvector + Timescale | SQL Server + serviço vetorial externo | Um único banco para relacional, vetores e séries temporais; open source |
| 2 | RabbitMQ + MassTransit | Azure Service Bus, Hangfire puro | Prioridade de filas, DLQ, fácil local; MassTransit abstrai transporte |
| 3 | `Microsoft.Extensions.AI` | SDK OpenAI direto | Troca de provedor sem refatorar; suporte a structured output e embeddings |
| 4 | Human-in-the-loop no pagamento | Checkout 100% automático | Risco financeiro e de ToS; fornecedores exigem 2FA/CAPTCHA no pagamento |
| 5 | API oficial do ML | Só scraping | Estabilidade, legalidade, dados de vendas confiáveis |
| 6 | Blazor Interactive Server | Blazor WASM, React | App interna, poucos usuários; acesso direto ao banco sem API, sem serialização, SignalR nativo no circuito |
| 7 | Sem API REST (v1.1) | Minimal APIs + client HTTP | Elimina um projeto, DTOs duplicados e autenticação JWT; serviços podem ser expostos depois se necessário |
| 8 | Serviços com `DbContext` direto, sem Repository | Repository/UoW, MediatR | EF Core já é Unit of Work + Repository; menos abstração para 1–2 devs; `IDbContextFactory` resolve o ciclo de vida no Blazor Server |
| 10 | .NET 10 LTS + `.slnx` | .NET 8/9, `.sln` clássico | LTS mais recente (suporte até 2028), formato de solução XML legível e sem GUIDs, melhor para merge |
| 11 | PostgreSQL 17 em todos os ambientes, sem SQLite | SQLite in-memory nos testes | Paridade dev/teste/prod: pgvector, Timescale, `xmin`, `time_bucket` e JSONB não existem no SQLite; Testcontainers elimina a necessidade |
| 9 | `ChinaMarket.Core` único compartilhado | Domain/Application/Infrastructure separados | Web e Workers compartilham entidades, `DbContext` e mensagens — um projeto basta |
