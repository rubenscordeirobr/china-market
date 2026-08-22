using System.Diagnostics.CodeAnalysis;
using ChinaMarket.ScraperTests.Core;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Infra completa dos testes de integração (spec 01-07): Postgres/Timescale migrado + RabbitMQ +
/// Redis (reusa o <see cref="RedisFixture"/> de 01-01 — consolidado, sem duplicar container).
/// </summary>
[CollectionDefinition(Name)]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Convenção do xUnit para collection definitions.")]
public sealed class InfraCollection :
    ICollectionFixture<PostgresTimescaleFixture>,
    ICollectionFixture<RabbitMqFixture>,
    ICollectionFixture<RedisFixture>
{
    /// <summary>Nome da collection.</summary>
    public const string Name = "scraper-infra";
}

/// <summary>Browser Chromium compartilhado para replay de HAR/rotas programadas (sem internet).</summary>
[CollectionDefinition(Name)]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Convenção do xUnit para collection definitions.")]
public sealed class BrowserCollection : ICollectionFixture<HarReplayFixture>
{
    /// <summary>Nome da collection.</summary>
    public const string Name = "scraper-browser";
}
