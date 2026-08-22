using ApexCharts;
using Bunit;
using Bunit.TestDoubles;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Security;
using ChinaMarket.Web.Components.Shared;
using ChinaMarket.Web.Services.Catalog;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using Xunit;
using CatalogIndex = ChinaMarket.Web.Components.Pages.Catalog.Index;

namespace ChinaMarket.UnitTests.Web.Catalog;

/// <summary>Fake do catálogo para os testes bUnit — nenhum banco envolvido.</summary>
internal sealed class FakeCatalogService : ICatalogService
{
    public int SearchCalls;
    public IReadOnlyList<SupplierProductRow> Rows { get; init; } = [];
    public IReadOnlyList<PricePoint> Points { get; init; } = [];

    public Task<PagedResult<SupplierProductRow>> SearchAsync(CatalogFilter filter, int page, int pageSize, string? sortBy, bool descending, CancellationToken ct = default)
    {
        Interlocked.Increment(ref SearchCalls);
        return Task.FromResult(new PagedResult<SupplierProductRow>(Rows, Rows.Count));
    }

    public Task<SupplierProductDetail?> GetDetailAsync(long id, CancellationToken ct = default) =>
        Task.FromResult<SupplierProductDetail?>(null);

    public Task<IReadOnlyList<PricePoint>> GetPriceHistoryAsync(PriceEntityType type, long entityId, int days, CancellationToken ct = default) =>
        Task.FromResult(Points);

    public Task<IReadOnlyList<CategoryOption>> GetCategoriesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CategoryOption>>([new CategoryOption(1, "Fones", CategoryGroup.MobileAcc)]);

    public Task<LastScrapeSummary> GetLastScrapeSummaryAsync(CancellationToken ct = default) =>
        Task.FromResult(new LastScrapeSummary(0, null));
}

[Trait("Category", "Web")]
public sealed class CatalogPageTests : TestContext
{
    private static SupplierProductRow Row(long id, string title) => new(
        id, PlatformCode.Rakumart, "Fones", title, null, $"https://example.test/{id}",
        10m, Currency.CNY, 7.5m, 1, 0.2m, 2, "Loja Teste", 4.5m, ProductStatus.Active,
        DateTimeOffset.UtcNow, 20.0m);

    private FakeCatalogService Setup(FakeCatalogService? fake = null)
    {
        fake ??= new FakeCatalogService { Rows = [Row(1, "Fone TWS Alpha"), Row(2, "Fone TWS Beta")] };
        // bUnit não renderiza o MainLayout: desliga a checagem do MudPopoverProvider
        Services.AddMudServices(c => c.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddSingleton<ICatalogService>(fake);
        JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = this.AddTestAuthorization();
        auth.SetAuthorized("operador@test.local");
        auth.SetRoles(Roles.Operador);
        auth.SetPolicies(Policies.CanReviewMatch);
        return fake;
    }

    [Fact]
    public void Grid_renderiza_linhas_do_servico()
    {
        var fake = Setup();
        var cut = RenderComponent<CatalogIndex>();

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("Fone TWS Alpha").And.Contain("Fone TWS Beta");
        });
        fake.SearchCalls.Should().BeGreaterThan(0);
    }

    [Fact]
    public void Filtro_de_texto_dispara_ReloadServerData()
    {
        var fake = Setup();
        var cut = RenderComponent<CatalogIndex>();
        cut.WaitForAssertion(() => fake.SearchCalls.Should().BeGreaterThan(0));
        var before = fake.SearchCalls;

        cut.FindAll("input")[0].Input("tws");   // Immediate + DebounceInterval=400

        cut.WaitForAssertion(() => fake.SearchCalls.Should().BeGreaterThan(before), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void Clique_na_linha_navega_para_o_detalhe()
    {
        Setup();
        var cut = RenderComponent<CatalogIndex>();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Fone TWS Alpha"));

        cut.WaitForAssertion(() =>
        {
            var rows = cut.FindAll("tbody tr");
            rows.Should().NotBeEmpty();
            rows[0].Click();
        });

        var nav = Services.GetRequiredService<FakeNavigationManager>();
        cut.WaitForAssertion(() => nav.Uri.Should().EndWith("/catalogo/1"));
    }

    [Fact]
    public void Grid_vazio_mostra_NoRecordsContent_com_link_para_operacoes()
    {
        Setup(new FakeCatalogService());   // sem linhas — cenário 10 do spec 01-06
        var cut = RenderComponent<CatalogIndex>();

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("Nenhum produto coletado");
            cut.FindAll("a").Should().Contain(a => a.GetAttribute("href") == "operacoes");
        });
    }

    [Fact]
    public void PriceHistoryChart_mostra_alerta_quando_vazio()
    {
        Setup(new FakeCatalogService());
        var cut = RenderComponent<PriceHistoryChart>(p => p
            .Add(c => c.EntityType, PriceEntityType.SupplierProduct)
            .Add(c => c.EntityId, 1L)
            .Add(c => c.Currency, Currency.CNY));

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Sem histórico no período."));
        cut.FindComponents<ApexPointSeries<PricePoint>>().Should().BeEmpty();
    }

    [Fact]
    public void PriceHistoryChart_renderiza_2_series_para_CNY_e_1_para_BRL()
    {
        var points = new List<PricePoint>
        {
            new(DateTimeOffset.UtcNow.AddHours(-12), 9m, 10m, 11m, 7.5m, 3),
            new(DateTimeOffset.UtcNow.AddHours(-6), 10m, 11m, 12m, 8.2m, 2),
        };
        Setup(new FakeCatalogService { Points = points });

        var cny = RenderComponent<PriceHistoryChart>(p => p
            .Add(c => c.EntityType, PriceEntityType.SupplierProduct)
            .Add(c => c.EntityId, 1L)
            .Add(c => c.Currency, Currency.CNY));
        cny.WaitForAssertion(() => cny.FindComponents<ApexPointSeries<PricePoint>>().Should().HaveCount(2));

        var brl = RenderComponent<PriceHistoryChart>(p => p
            .Add(c => c.EntityType, PriceEntityType.SupplierProduct)
            .Add(c => c.EntityId, 2L)
            .Add(c => c.Currency, Currency.BRL));
        brl.WaitForAssertion(() => brl.FindComponents<ApexPointSeries<PricePoint>>().Should().HaveCount(1));
    }
}
