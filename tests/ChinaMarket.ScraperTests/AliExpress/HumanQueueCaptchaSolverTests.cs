using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Scraping.Core.AntiBot.Captcha;
using ChinaMarket.ScraperTests.Rakumart;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using NSubstitute;
using Xunit;

namespace ChinaMarket.ScraperTests.AliExpress;

/// <summary>
/// Fila humana com Postgres real (Testcontainers, mesma collection do upsert): cria
/// <c>captcha_request</c>, publica <c>captcha:requested</c> e expira/resolve conforme a página.
/// O <c>IPage</c> é substituído — o polling só pergunta "o desafio ainda está visível?".
/// </summary>
[Trait("Category", "Data")]
[Collection(SupplierUpsertCollection.Name)]
public sealed class HumanQueueCaptchaSolverTests(SupplierUpsertFixture fx)
{
    private static readonly CaptchaOptions FastOptions = new()
    {
        HumanTimeout = TimeSpan.FromMilliseconds(400),
        PollInterval = TimeSpan.FromMilliseconds(50),
    };

    private static IPage PageWithChallengeVisible(params bool[] visibility)
    {
        var page = Substitute.For<IPage>();
        var locator = Substitute.For<ILocator>();
        page.Locator(Arg.Any<string>(), Arg.Any<PageLocatorOptions>()).Returns(locator);
        locator.First.Returns(locator);
        locator.IsVisibleAsync(Arg.Any<LocatorIsVisibleOptions>())
            .Returns(visibility[0], visibility.Skip(1).ToArray());
        return page;
    }

    private static CaptchaChallenge Challenge() => new(
        Guid.NewGuid(), PlatformCode.AliExpress, "slider",
        "https://pt.aliexpress.com/item/1005006123456789.html",
        "/tmp/captcha-1.png", Guid.Empty, ScrapeRunId: 41);

    private HumanQueueCaptchaSolver CreateSolver(IProgressPublisher publisher, CaptchaOptions? opt = null) =>
        new(fx.DbFactory, publisher, Options.Create(opt ?? FastOptions), TimeProvider.System);

    [Fact]
    public async Task Timeout_grava_Pending_publica_evento_e_expira()
    {
        // Critério de aceite 6 (metade com banco): request Pending + evento; ninguém resolve → Expired
        var publisher = Substitute.For<IProgressPublisher>();
        var challenge = Challenge();
        var solver = CreateSolver(publisher);

        var result = await solver.SolveAsync(challenge, PageWithChallengeVisible(true), CancellationToken.None);

        result.Solved.Should().BeFalse();
        result.Solver.Should().Be("human");
        await publisher.Received(1).PublishAsync(
            HumanQueueCaptchaSolver.Channel, challenge, Arg.Any<CancellationToken>());

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var row = await db.CaptchaRequests.AsNoTracking().SingleAsync(x => x.Id == challenge.Id);
        row.Status.Should().Be(CaptchaStatus.Expired, "timeout da fila humana");
        row.Platform.Should().Be(PlatformCode.AliExpress);
        row.Kind.Should().Be("slider");
        row.PageUrl.Should().Contain("/item/");
        row.ScreenshotPath.Should().Be("/tmp/captcha-1.png");
        row.ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task Desafio_que_some_marca_Solved_com_ResolvedAt()
    {
        var publisher = Substitute.For<IProgressPublisher>();
        var challenge = Challenge();
        var solver = CreateSolver(publisher);

        // 1º poll ainda visível; 2º poll o humano já resolveu
        var result = await solver.SolveAsync(challenge, PageWithChallengeVisible(true, false), CancellationToken.None);

        result.Solved.Should().BeTrue();

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var row = await db.CaptchaRequests.AsNoTracking().SingleAsync(x => x.Id == challenge.Id);
        row.Status.Should().Be(CaptchaStatus.Solved);
        row.ResolvedAt.Should().NotBeNull();
    }
}
