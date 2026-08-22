using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using StackExchange.Redis;

namespace ChinaMarket.Scraping.Core.Resilience;

/// <summary>
/// Pipelines Polly v8 <b>por domínio</b> (§5.3): retry 3x exponencial com jitter em falhas
/// transitórias (Playwright/Timeout/HttpRequest); circuit breaker em <see cref="BlockedException"/>
/// (5 bloqueios em 10 min → pausa 30 min, dobrando via <see cref="DomainCircuitState"/>); timeout 3 min.
/// <see cref="BlockedException"/> <b>não</b> entra no retry — seria insistir no bloqueio.
/// </summary>
/// <param name="redis">Espelho do estado do breaker (decisão pré-run e UI de Operações).</param>
/// <param name="log">Logger.</param>
/// <param name="retryBaseDelay">Hook de teste: base do backoff (default 2 s em produção).</param>
public sealed class ScrapeResiliencePipelines(
    IConnectionMultiplexer redis,
    ILogger<ScrapeResiliencePipelines> log,
    TimeSpan? retryBaseDelay = null)
{
    private readonly ConcurrentDictionary<string, ResiliencePipeline> _byDomain = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Pipeline do domínio (criado sob demanda e reutilizado).</summary>
    public ResiliencePipeline For(string domain) => _byDomain.GetOrAdd(domain, d => new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            ShouldHandle = new PredicateBuilder()
                .Handle<PlaywrightException>()
                .Handle<TimeoutException>()
                .Handle<HttpRequestException>(),
            MaxRetryAttempts = 3,
            BackoffType = DelayBackoffType.Exponential,
            Delay = retryBaseDelay ?? TimeSpan.FromSeconds(2),
            UseJitter = true,
            OnRetry = a =>
            {
                log.LogWarning(a.Outcome.Exception, "Retry {N} em {Domain}", a.AttemptNumber, d);
                return default;
            },
        })
        .AddCircuitBreaker(new CircuitBreakerStrategyOptions
        {
            ShouldHandle = new PredicateBuilder().Handle<BlockedException>(),
            FailureRatio = 1.0,
            MinimumThroughput = 5,
            SamplingDuration = TimeSpan.FromMinutes(10),   // 5 bloqueios em 10 min
            BreakDuration = TimeSpan.FromMinutes(30),      // pausa 30 min (dobra via DomainCircuitState)
            StateProvider = new CircuitBreakerStateProvider(),
            OnOpened = a => new ValueTask(DomainCircuitState.OpenAsync(redis, d, a.BreakDuration)),
            OnClosed = _ => new ValueTask(DomainCircuitState.CloseAsync(redis, d)),
        })
        .AddTimeout(TimeSpan.FromMinutes(3))
        .Build());
}
